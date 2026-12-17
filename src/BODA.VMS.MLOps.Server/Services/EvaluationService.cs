using System.Text.Json;
using System.Threading.Channels;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Evaluation;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Server.Auth;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Server.Storage;
using Microsoft.EntityFrameworkCore;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 돌릴 평가의 대기열. 서버 프로세스 안의 것이다 — 서버가 다시 뜨면 <see cref="EvaluationWorker"/> 가 DB 에서 다시 채운다.
/// </summary>
public sealed class EvaluationQueue
{
    private readonly Channel<Guid> _channel = Channel.CreateUnbounded<Guid>();
    public void Enqueue(Guid runId) => _channel.Writer.TryWrite(runId);
    public IAsyncEnumerable<Guid> ReadAllAsync(CancellationToken ct) => _channel.Reader.ReadAllAsync(ct);
}

/// <summary>
/// 대기열의 평가를 <b>한 번에 하나씩</b> 돌린다. 추론은 서버 CPU 로 돌므로, 여럿을 함께 돌리면 라벨링 화면이 느려진다.
/// 서버가 꺼질 때 돌던 것은 "Running" 으로 남는다 — 다시 뜰 때 처음부터 다시 돌린다 (판이 불변이라 같은 답이 나온다).
/// </summary>
public sealed class EvaluationWorker(IServiceScopeFactory scopes, EvaluationQueue queue, ILogger<EvaluationWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        try
        {
            using (var scope = scopes.CreateScope())
            {
                var db = scope.ServiceProvider.GetRequiredService<MlopsDbContext>();
                var pending = await db.EvaluationRuns.AsNoTracking()
                    .Where(r => r.State == EvaluationState.Queued || r.State == EvaluationState.Running)
                    .OrderBy(r => r.CreatedAt).Select(r => r.Id).ToListAsync(stoppingToken);
                foreach (var id in pending) queue.Enqueue(id);
                if (pending.Count > 0) logger.LogInformation("끝내지 못한 평가 {Count}건을 다시 대기열에 올렸습니다", pending.Count);
            }

            await foreach (var runId in queue.ReadAllAsync(stoppingToken))
            {
                using var scope = scopes.CreateScope();
                try
                {
                    await scope.ServiceProvider.GetRequiredService<EvaluationService>().RunAsync(runId, stoppingToken);
                }
                catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested) { throw; }
                catch (Exception ex)
                {
                    // RunAsync 가 실패를 스스로 적지만, 그것마저 못 했을 때 대기열이 멈추면 안 된다
                    logger.LogError(ex, "평가 {Run} 을 돌리다 예기치 못한 오류", runId);
                }
            }
        }
        catch (OperationCanceledException) { }
    }
}

/// <summary>
/// 평가 — 모델 버전을 굳은 판의 사진에 돌려 정답 라벨과 견준다.
///
/// <para><b>왜 서버가 돌리나.</b> 추론은 돌려 보기와 같은 코드(<see cref="TaskInference"/>)다. 전처리·후처리가 라인 런타임(VMS)과
/// 같으므로 여기서 나온 숫자가 라인에서 나올 숫자다. 워커(파이썬)로 보내면 빠르지만 후처리가 라인과 다를 수 있어,
/// "평가에서는 98% 였는데 라인에서는 아니다" 가 생긴다.</para>
///
/// <para><b>무엇으로 채점하나.</b> 판의 매니페스트에 굳은 라벨이다. 데이터셋의 지금 라벨이 아니다 — 판을 뜬 뒤 라벨을 고쳤어도
/// 그 판의 정답은 그대로이고, 그래서 같은 (모델 버전 · 판 · 분할)은 언제 돌려도 같은 답이 나온다.</para>
///
/// <para><b>이 숫자로 무엇을 하지 않나.</b> 자동으로 승격하거나 막지 않는다. 라인에 나가는 결정은 사람이 한다.</para>
/// </summary>
public sealed class EvaluationService(
    MlopsDbContext db, IArtifactStorage storage, DatasetSnapshotService snapshots, DetectionInference inference, TaskInference tasks,
    EvaluationQueue queue, AuditService audit, TimeProvider clock, ILogger<EvaluationService> logger)
{
    /// <summary>한 번에 채점하는 사진 수 상한. 서버 CPU 로 도므로 판 하나가 대기열을 몇 시간씩 붙잡지 않게 한다.</summary>
    public const int MaxImages = 5000;

    private DateTime Now => clock.GetUtcNow().UtcDateTime;

    public async Task<EvaluationDto> CreateAsync(Guid modelVersionId, CreateEvaluationRequest req, CurrentUser user, CancellationToken ct)
    {
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model).FirstOrDefaultAsync(v => v.Id == modelVersionId, ct)
                      ?? throw ApiException.NotFound("모델 버전");
        var dataset = await db.DatasetVersions.AsNoTracking().FirstOrDefaultAsync(d => d.Id == req.DatasetVersionId, ct)
                      ?? throw ApiException.NotFound("데이터셋 버전");

        if (!EvaluationSupport.Supports(version.Model.TaskType, version.Format))
            throw ApiException.BadRequest(ErrorCodes.Validation,
                $"이 모델은 아직 평가할 수 없습니다 ({version.Model.TaskType} · {version.Format}). 지금은 검출(YOLO · D-FINE) · 인스턴스 분할(RF-DETR) · 분류 · 이상탐지 · OCR(PP-OCR 인식)을 지원합니다.");
        if (dataset.TaskType != version.Model.TaskType)
            throw ApiException.BadRequest(ErrorCodes.TaskTypeMismatch,
                $"데이터셋 버전은 {dataset.TaskType} 인데 모델은 {version.Model.TaskType} 입니다.");
        if (req.Split == DatasetSplit.Train)
            throw ApiException.BadRequest(ErrorCodes.Validation,
                "학습 사진으로는 채점하지 않습니다 — 모델이 외운 사진이라 점수가 뜻이 없습니다. 시험(또는 검증) 분할을 고르세요.");

        var items = await snapshots.ReadItemsAsync(dataset, ct)
                    ?? throw ApiException.BadRequest(ErrorCodes.Validation,
                        "밖에서 올린 데이터셋 버전은 평가할 수 없습니다 — 사진별 정답이 서버에 없습니다. 이 플랫폼의 데이터셋에서 뜬 버전을 고르세요.");
        int total = items.Count(i => i.Split == req.Split);
        if (total == 0)
            throw ApiException.BadRequest(ErrorCodes.Validation, req.Split == DatasetSplit.Test
                ? "이 버전에는 시험 사진이 없습니다. 데이터셋에 새 사진을 넣고 [자동 분할] 로 시험 몫을 만든 뒤 버전을 다시 뜨세요 " +
                  "(이미 학습에 쓴 사진은 시험이 될 수 없습니다)."
                : "이 버전에는 그 분할의 사진이 없습니다.");
        if (total > MaxImages)
            throw ApiException.BadRequest(ErrorCodes.Validation, $"한 번에 {MaxImages}장까지 채점합니다 (이 분할은 {total}장).");

        var run = new EvaluationRun
        {
            Id = Guid.NewGuid(), ModelVersionId = version.Id, DatasetVersionId = dataset.Id, Split = req.Split,
            State = EvaluationState.Queued, Total = total, CreatedBy = user.Name, CreatedAt = Now,
        };
        db.EvaluationRuns.Add(run);
        audit.Record(AuditService.Model, "EvaluationQueued", user.Name, run.Id.ToString(),
            new { modelVersionId, datasetVersionId = dataset.Id, split = req.Split, total });
        await db.SaveChangesAsync(ct);
        queue.Enqueue(run.Id);
        return ToDto(run, version.Number, dataset.Name, version.Model.TaskType);
    }

    public async Task<List<EvaluationDto>> ListAsync(Guid modelVersionId, CancellationToken ct)
    {
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model).FirstOrDefaultAsync(v => v.Id == modelVersionId, ct)
                      ?? throw ApiException.NotFound("모델 버전");
        var runs = await db.EvaluationRuns.AsNoTracking().Where(r => r.ModelVersionId == modelVersionId)
            .OrderByDescending(r => r.CreatedAt).ToListAsync(ct);
        var names = await DatasetNamesAsync(runs, ct);
        return runs.Select(r => ToDto(r, version.Number, names.GetValueOrDefault(r.DatasetVersionId, "(지워진 버전)"), version.Model.TaskType)).ToList();
    }

    public async Task<EvaluationDetailDto> GetAsync(Guid runId, CancellationToken ct)
    {
        var run = await db.EvaluationRuns.AsNoTracking().FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw ApiException.NotFound("평가");
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model).FirstAsync(v => v.Id == run.ModelVersionId, ct);
        var names = await DatasetNamesAsync([run], ct);
        EvaluationResultDto? result = null;
        if (run.ResultKey is { } key && storage.Exists(key))
        {
            using var reader = new StreamReader(storage.OpenRead(key));
            result = JsonSerializer.Deserialize<EvaluationResultDto>(await reader.ReadToEndAsync(ct), MlopsJson.Options);
        }
        return new EvaluationDetailDto(
            ToDto(run, version.Number, names.GetValueOrDefault(run.DatasetVersionId, "(지워진 버전)"), version.Model.TaskType), result);
    }

    /// <summary>운영은 맞혔는데 이 버전이 틀린 것을 몇 개까지 돌려주는가 — 화면이 사진으로 늘어놓을 만큼</summary>
    public const int MaxRegressedItems = 60;

    /// <summary>
    /// 이 평가를, 같은 계열의 운영 버전을 같은 판 · 같은 분할로 채점한 평가와 견준다.
    /// 운영 버전이 없으면(또는 이 버전이 곧 운영이면) 견줄 대상이 없다. 운영 버전은 있는데 그 판으로 평가한 적이 없으면
    /// 대상만 알려 준다 — 화면이 "운영 버전도 평가" 를 권한다. 여기서 알아서 돌리지 않는다: 서버 CPU 를 쓰는 일은 사람이 건다.
    /// </summary>
    public async Task<EvaluationComparisonDto> CompareAsync(Guid runId, CancellationToken ct)
    {
        var detail = await GetAsync(runId, ct);
        var version = await db.ModelVersions.AsNoTracking().FirstAsync(v => v.Id == detail.Run.ModelVersionId, ct);
        var production = await db.ModelVersions.AsNoTracking()
            .Where(v => v.ModelId == version.ModelId && v.Stage == ModelStage.Production && v.Id != version.Id)
            .OrderByDescending(v => v.Number).FirstOrDefaultAsync(ct);
        if (production is null) return new EvaluationComparisonDto(null, null, null, 0, 0, 0, 0, []);

        var baselineRun = await db.EvaluationRuns.AsNoTracking()
            .Where(r => r.ModelVersionId == production.Id && r.DatasetVersionId == detail.Run.DatasetVersionId
                        && r.Split == detail.Run.Split && r.State == EvaluationState.Succeeded)
            .OrderByDescending(r => r.CreatedAt).FirstOrDefaultAsync(ct);
        var baseline = baselineRun is null ? null : await GetAsync(baselineRun.Id, ct);
        if (baseline?.Result is null || detail.Result is null)
            return new EvaluationComparisonDto(production.Id, production.Number, null, 0, 0, 0, 0, []);

        var mine = EvaluationVerdicts.Of(detail.Result, detail.Run.TaskType);
        var theirs = EvaluationVerdicts.Of(baseline.Result, baseline.Run.TaskType);
        var compared = VersionComparison.Compare(mine.Select(v => (v.Key, v.Correct)), theirs.Select(v => (v.Key, v.Correct)));
        var mineByKey = mine.GroupBy(v => v.Key).ToDictionary(g => g.Key, g => g.First());
        var theirsByKey = theirs.GroupBy(v => v.Key).ToDictionary(g => g.Key, g => g.First());
        return new EvaluationComparisonDto(production.Id, production.Number, baseline.Run,
            compared.Compared, compared.Regressed.Count, compared.Fixed.Count, compared.BothWrong,
            compared.Regressed.Take(MaxRegressedItems)
                .Select(k => new EvaluationComparedItemDto(mineByKey[k].ImageId, mineByKey[k].Text, theirsByKey[k].Text)).ToList());
    }

    /// <summary>
    /// 승격 창에 보여 줄 한 줄 — 이 버전의 가장 최근 평가(시험 분할의 것을 먼저)와 운영과의 차이.
    /// 평가가 없으면 Latest 가 null 이다. 그것으로 승격을 막지 않는다 — 화면이 알려 주기만 한다.
    /// </summary>
    public async Task<EvaluationSummaryDto> SummaryAsync(Guid modelVersionId, CancellationToken ct)
    {
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model).FirstOrDefaultAsync(v => v.Id == modelVersionId, ct)
                      ?? throw ApiException.NotFound("모델 버전");
        var runs = await db.EvaluationRuns.AsNoTracking()
            .Where(r => r.ModelVersionId == modelVersionId && r.State == EvaluationState.Succeeded).ToListAsync(ct);
        var latest = runs.OrderByDescending(r => r.Split == DatasetSplit.Test).ThenByDescending(r => r.CreatedAt).FirstOrDefault();
        if (latest is null) return new EvaluationSummaryDto(null, null);

        var names = await DatasetNamesAsync([latest], ct);
        return new EvaluationSummaryDto(
            ToDto(latest, version.Number, names.GetValueOrDefault(latest.DatasetVersionId, "(지워진 버전)"), version.Model.TaskType),
            await CompareAsync(latest.Id, ct));
    }

    public async Task DeleteAsync(Guid runId, CurrentUser user, CancellationToken ct)
    {
        var run = await db.EvaluationRuns.FirstOrDefaultAsync(r => r.Id == runId, ct) ?? throw ApiException.NotFound("평가");
        if (run.State == EvaluationState.Running)
            throw ApiException.Conflict(ErrorCodes.Validation, "지금 돌고 있는 평가는 지울 수 없습니다. 끝난 뒤에 지우세요.");
        db.EvaluationRuns.Remove(run);
        audit.Record(AuditService.Model, "EvaluationDeleted", user.Name, runId.ToString(),
            new { run.ModelVersionId, run.DatasetVersionId, run.Split, run.Headline });
        await db.SaveChangesAsync(ct);
        if (run.ResultKey is { } key) await storage.DeleteAsync(key, ct);
    }

    private async Task<Dictionary<Guid, string>> DatasetNamesAsync(IReadOnlyCollection<EvaluationRun> runs, CancellationToken ct)
    {
        var ids = runs.Select(r => r.DatasetVersionId).Distinct().ToList();
        return await db.DatasetVersions.AsNoTracking().Where(d => ids.Contains(d.Id)).ToDictionaryAsync(d => d.Id, d => d.Name, ct);
    }

    private static EvaluationDto ToDto(EvaluationRun r, int versionNumber, string datasetName, TaskType taskType) => new(
        r.Id, r.ModelVersionId, versionNumber, r.DatasetVersionId, datasetName, r.Split, taskType, r.State, r.Done, r.Total,
        Mapping.Json(r.MetricsJson, new Dictionary<string, double>()), r.Headline, r.Error, r.CreatedBy, r.CreatedAt, r.FinishedAt);

    // ───────────── 실행 (EvaluationWorker 가 부른다) ─────────────

    public async Task RunAsync(Guid runId, CancellationToken ct)
    {
        var run = await db.EvaluationRuns.FirstOrDefaultAsync(r => r.Id == runId, ct);
        if (run is null || run.State is EvaluationState.Succeeded or EvaluationState.Failed) return;   // 그 사이 지워졌거나 이미 끝났다

        run.State = EvaluationState.Running;
        run.StartedAt = Now;
        run.Done = 0;
        run.Error = null;
        await db.SaveChangesAsync(ct);

        try
        {
            var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model).FirstOrDefaultAsync(v => v.Id == run.ModelVersionId, ct)
                          ?? throw new InvalidOperationException("모델 버전이 지워졌습니다.");
            var dataset = await db.DatasetVersions.AsNoTracking().FirstOrDefaultAsync(d => d.Id == run.DatasetVersionId, ct)
                          ?? throw new InvalidOperationException("데이터셋 버전이 지워졌습니다.");
            var items = (await snapshots.ReadItemsAsync(dataset, ct) ?? throw new InvalidOperationException("데이터셋 버전의 매니페스트가 없습니다."))
                .Where(i => i.Split == run.Split).ToList();
            var imageIds = items.Select(i => i.ImageId).ToList();
            var images = await db.Images.AsNoTracking().Where(i => imageIds.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);

            run.Total = items.Count;
            var (metrics, headline, result) = version.Format switch
            {
                ModelFormat.Classifier => await ClassifyAsync(run, version, items, images, ct),
                ModelFormat.PpOcr => await ReadAsync(run, version, items, images, ct),
                ModelFormat.Yolo or ModelFormat.DFine => await DetectAsync(run, version, items, images, ct),
                ModelFormat.Anomaly => await AnomalyAsync(run, version, items, images, ct),
                ModelFormat.RfdetrSeg => await SegmentAsync(run, version, items, images, ct),
                _ => throw new NotSupportedException($"{version.Format} 은(는) 아직 평가하지 않습니다."),
            };

            var key = StorageKeys.Evaluation(run.Id);
            await storage.DeleteAsync(key, ct);
            await storage.SaveAsync(key, new MemoryStream(JsonSerializer.SerializeToUtf8Bytes(result, MlopsJson.Options)), ct);
            run.ResultKey = key;
            run.MetricsJson = Mapping.ToJson(metrics);
            run.Headline = headline;
            run.Done = run.Total;
            run.State = EvaluationState.Succeeded;
            run.FinishedAt = Now;
            audit.Record(AuditService.Model, "EvaluationFinished", "system", run.Id.ToString(),
                new { run.ModelVersionId, run.DatasetVersionId, run.Split, headline, metrics });
            await db.SaveChangesAsync(CancellationToken.None);
            logger.LogInformation("평가 {Run} 끝 · 모델 v{Number} · {Dataset} {Split} · {Headline}",
                run.Id, version.Number, dataset.Name, run.Split, headline);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;   // 서버가 꺼진다 — Running 으로 남기고, 다시 뜰 때 처음부터 돌린다
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "평가 {Run} 실패", run.Id);
            run.State = EvaluationState.Failed;
            run.Error = ex is ApiException or NotSupportedException or InvalidOperationException ? ex.Message : $"채점하다 오류가 났습니다: {ex.Message}";
            run.FinishedAt = Now;
            await db.SaveChangesAsync(CancellationToken.None);
        }
    }

    /// <summary>진행 수를 가끔 적는다 — 사진마다 저장하면 채점보다 저장이 더 오래 걸린다</summary>
    private async Task ProgressAsync(EvaluationRun run, int done, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (done % 20 != 0) return;
        run.Done = done;
        await db.SaveChangesAsync(ct);
    }

    /// <summary>
    /// 분류 — 사진마다 1위 클래스를 정답과 견준다. 문턱은 걸지 않는다: 문턱과 양품 클래스는 라인의 검사 도구에서 정하는 것이고,
    /// 여기서 재는 것은 모델이 맞는 클래스를 고르는가이다. 사진별 확률을 함께 남겨 화면이 "확신하고 틀린 것" 부터 보여 준다.
    /// </summary>
    private async Task<(Dictionary<string, double>, string, EvaluationResultDto)> ClassifyAsync(
        EvaluationRun run, ModelVersion version, List<DatasetSnapshotService.SnapshotItem> items, Dictionary<Guid, Image> images, CancellationToken ct)
    {
        var classes = Mapping.Json(version.ClassesJson, Array.Empty<string>());
        var scored = new List<EvaluationItemDto>(items.Count);
        using var session = inference.Open(version);
        var size = TaskInference.InputSizeOf(session, version);

        int done = 0;
        foreach (var item in items)
        {
            await ProgressAsync(run, done++, ct);
            var expected = item.Labels.FirstOrDefault(l => l.Shape == AnnotationShape.Classification)?.ClassName;
            if (expected is null) continue;   // 판에 라벨 없이 담긴 사진 — 채점할 정답이 없다
            using var bitmap = await tasks.DecodeAsync(Required(images, item.ImageId), ct);
            var top = await Task.Run(() => tasks.Classify(session, bitmap, size), ct);
            var best = top[0];
            var predicted = best.ClassIndex >= 0 && best.ClassIndex < classes.Length ? classes[best.ClassIndex] : $"#{best.ClassIndex}";
            scored.Add(new EvaluationItemDto(item.ImageId, expected, predicted, Math.Round(best.Score, 4),
                string.Equals(expected, predicted, StringComparison.Ordinal)));
        }
        if (scored.Count == 0) throw new InvalidOperationException("이 분할에 분류 라벨이 붙은 사진이 없습니다.");

        var report = ClassificationMetrics.Build(classes, scored.Select(s => (s.Expected, s.Predicted)));
        var metrics = new Dictionary<string, double> { ["accuracy"] = report.Accuracy, ["images"] = report.Total, ["wrong"] = report.Total - report.Correct };
        foreach (var c in report.PerClass.Where(c => c.Recall is not null)) metrics[$"recall:{c.Name}"] = c.Recall!.Value;
        string headline = $"정확도 {report.Accuracy:P1} ({report.Correct}/{report.Total}장)";
        return (metrics, headline, new EvaluationResultDto(
            Order(scored),
            Classes: report.Classes.ToArray(), Confusion: report.Confusion,
            PerClass: report.PerClass.Select(c => new EvaluationClassStatDto(c.Name, c.Support, c.Predicted, c.Correct, c.Precision, c.Recall)).ToList()));
    }

    /// <summary>
    /// OCR — 판에 굳은 글자 상자마다 한 줄씩 읽어 라벨의 글자와 견준다. 읽는 길은 돌려 보기와 같다 (<see cref="TaskInference.RecognizeLine"/>).
    /// </summary>
    private async Task<(Dictionary<string, double>, string, EvaluationResultDto)> ReadAsync(
        EvaluationRun run, ModelVersion version, List<DatasetSnapshotService.SnapshotItem> items, Dictionary<Guid, Image> images, CancellationToken ct)
    {
        var scored = new List<EvaluationItemDto>();
        using var session = inference.Open(version);
        var characters = TaskInference.OcrCharactersOf(session);

        int done = 0;
        foreach (var item in items)
        {
            await ProgressAsync(run, done++, ct);
            var lines = item.Labels.Where(l => l is { Shape: AnnotationShape.Text, Box: not null } && !string.IsNullOrEmpty(l.Text)).ToList();
            if (lines.Count == 0) continue;
            using var bitmap = await tasks.DecodeAsync(Required(images, item.ImageId), ct);
            foreach (var label in lines)
            {
                var box = label.Box!.Value.Clamped();
                var read = await Task.Run(() => tasks.RecognizeLine(session, bitmap, box, characters), ct) ?? new OcrLine("", 0);
                scored.Add(new EvaluationItemDto(item.ImageId, label.Text!.Trim(), read.Text, Math.Round(read.Confidence, 4),
                    OcrRecognition.Matches(read.Text, label.Text), box.X, box.Y, box.Width, box.Height));
            }
        }
        if (scored.Count == 0) throw new InvalidOperationException("이 분할에 글자 라벨이 붙은 사진이 없습니다.");

        var report = OcrMetrics.Build(scored.Select(s => (s.Expected, s.Predicted)));
        var metrics = new Dictionary<string, double>
        {
            ["lineAccuracy"] = report.LineAccuracy, ["charErrorRate"] = report.CharErrorRate,
            ["lines"] = report.Lines, ["wrong"] = report.Lines - report.Correct, ["unread"] = report.Unread,
        };
        string headline = $"줄 정확도 {report.LineAccuracy:P1} ({report.Correct}/{report.Lines}줄) · 글자 오류율 {report.CharErrorRate:P2}";
        return (metrics, headline, new EvaluationResultDto(
            Order(scored), CharPairs: report.Confusions.Select(c => new EvaluationCharPairDto(c.Expected, c.Read, c.Count)).ToList()));
    }

    /// <summary>분할의 대표 숫자를 내는 신뢰도 문턱 — 라인 검사 도구(VMS RfdetrSegTool)의 기본값</summary>
    public const double SegmentationConfidence = 0.5;

    /// <summary>
    /// 인스턴스 분할 (RF-DETR) — 짝은 검출과 같이 상자로 짓고(윤곽을 감싼 상자 · 같은 클래스 · IoU 0.5),
    /// 짝이 된 인스턴스마다 마스크가 윤곽과 겹친 정도를 따로 낸다. 런타임처럼 겹친 상자를 거르지 않는다.
    /// </summary>
    private async Task<(Dictionary<string, double>, string, EvaluationResultDto)> SegmentAsync(
        EvaluationRun run, ModelVersion version, List<DatasetSnapshotService.SnapshotItem> items, Dictionary<Guid, Image> images, CancellationToken ct)
    {
        var classes = Mapping.Json(version.ClassesJson, Array.Empty<string>());
        using var session = inference.Open(version);
        var size = TaskInference.InputSizeOf(session, version);
        var scored = new List<EvalImage>(items.Count);
        var maskIou = new List<double?[]>(items.Count);

        int done = 0;
        foreach (var item in items)
        {
            await ProgressAsync(run, done++, ct);
            var outlines = item.Labels.Where(l => l.Polygon is { Count: >= 3 } && l.BoundingBox() is not null).ToList();
            var truth = outlines.Select(l => new EvalBox(l.ClassName, Rounded(l.BoundingBox()!.Value))).ToList();
            using var bitmap = await tasks.DecodeAsync(Required(images, item.ImageId), ct);
            var instances = await Task.Run(() => tasks.RfdetrSeg(session, bitmap, size, DetectionScoreFloor), ct);
            var found = instances.Select(s => new EvalBox(
                s.ClassIndex >= 0 && s.ClassIndex < classes.Length ? classes[s.ClassIndex] : $"#{s.ClassIndex}",
                Rounded(s.Box), Math.Round(s.Score, 4))).ToList();
            var image = new EvalImage(item.ImageId, truth, found);
            // 바닥 점수에서 지은 짝은 문턱을 올려도 바뀌지 않는다 (짝짓기가 점수 높은 순이라) — 마스크 겹침을 여기서 한 번만 잰다
            var overlaps = new double?[found.Count];
            foreach (var (t, f, _) in DetectionMetrics.Match(image, double.NegativeInfinity))
                overlaps[f] = Math.Round(SegMaskOverlap.Iou(instances[f], outlines[t].Polygon!), 4);
            scored.Add(image);
            maskIou.Add(overlaps);
        }

        var report = DetectionMetrics.Build(classes, scored, SegmentationConfidence);
        if (report.Truth == 0) throw new InvalidOperationException("이 분할에 윤곽(폴리곤) 라벨이 하나도 없습니다 — 놓친 것을 셀 정답이 없습니다.");
        var matchedOverlaps = report.Images.SelectMany((r, i) => r.FoundMatched.Select((m, f) => m == true ? maskIou[i][f] : null)).OfType<double>().ToList();

        var metrics = new Dictionary<string, double>
        {
            ["confidence"] = report.Confidence, ["images"] = scored.Count, ["objects"] = report.Truth,
            ["missed"] = report.Missed, ["false"] = report.False, ["recall"] = report.Recall ?? 0,
            ["imagesWithMiss"] = report.ImagesWithMiss, ["imagesWithFalse"] = report.ImagesWithFalse,
        };
        if (report.Precision is { } precision) metrics["precision"] = precision;
        if (report.MeanAveragePrecision is { } map) metrics["mAP50"] = map;
        if (report.MeanIou is { } iou) metrics["meanIou"] = iou;
        if (matchedOverlaps.Count > 0) metrics["meanMaskIou"] = matchedOverlaps.Average();
        foreach (var c in report.PerClass.Where(c => c.Recall is not null)) metrics[$"recall:{c.Name}"] = c.Recall!.Value;

        string headline = $"물체 {report.Truth}개 중 놓침 {report.Missed}개 · 헛검출 {report.False}개 (신뢰도 {report.Confidence:0.00})" +
                          (report.MeanAveragePrecision is { } m ? $" · mAP50 {m:0.000}" : "") +
                          (matchedOverlaps.Count > 0 ? $" · 마스크 겹침 {matchedOverlaps.Average():0.000}" : "");
        static NormBox Rounded(NormBox b) => new(Math.Round(b.X, 5), Math.Round(b.Y, 5), Math.Round(b.Width, 5), Math.Round(b.Height, 5));
        var order = report.Images.Select((r, i) => (r, i)).OrderByDescending(t => t.r.Missed).ThenByDescending(t => t.r.False).Select(t => t.i);
        return (metrics, headline, new EvaluationResultDto([], Classes: classes,
            Images: order.Select(i => new EvaluationImageDto(scored[i].ImageId,
                scored[i].Truth.Select(b => new EvaluationBoxDto(b.ClassName, b.Box.X, b.Box.Y, b.Box.Width, b.Box.Height)).ToList(),
                scored[i].Found.Select((b, f) => new EvaluationBoxDto(b.ClassName, b.Box.X, b.Box.Y, b.Box.Width, b.Box.Height, b.Score, maskIou[i][f])).ToList())).ToList(),
            Confidence: SegmentationConfidence, ScoreFloor: DetectionScoreFloor, NmsIou: null));
    }

    /// <summary>모델에 문턱이 새겨져 있지 않을 때 쓰는 이상 문턱 — train_anomaly.py 가 점수를 맞춰 내보내는 값이자 라인 도구의 기본값</summary>
    public const double DefaultAnomalyThreshold = 0.5;

    /// <summary>
    /// 이상탐지 — 사진마다 이상 점수를 내고, 판에 굳은 클래스(정상 클래스면 정상, 그 밖은 이상)와 견준다.
    /// 놓침 · 과검은 문턱에 따라 달라지므로 점수를 그대로 남겨 화면이 문턱을 움직여 다시 세게 한다 —
    /// 대표 숫자는 모델에 새긴 문턱에서 낸다. 라인에서 [Calibrate] 로 다른 문턱을 쓴다면 화면에서 그 값으로 봐야 한다.
    /// </summary>
    private async Task<(Dictionary<string, double>, string, EvaluationResultDto)> AnomalyAsync(
        EvaluationRun run, ModelVersion version, List<DatasetSnapshotService.SnapshotItem> items, Dictionary<Guid, Image> images, CancellationToken ct)
    {
        using var session = inference.Open(version);
        var size = TaskInference.InputSizeOf(session, version);
        double threshold = ModelTryService.AnomalyThresholdOf(session) ?? DefaultAnomalyThreshold;
        var scored = new List<EvaluationItemDto>(items.Count);

        int done = 0;
        foreach (var item in items)
        {
            await ProgressAsync(run, done++, ct);
            var expected = item.Labels.FirstOrDefault(l => l.Shape == AnnotationShape.Classification)?.ClassName;
            if (expected is null) continue;
            using var bitmap = await tasks.DecodeAsync(Required(images, item.ImageId), ct);
            double score = Math.Round((await Task.Run(() => tasks.Anomaly(session, bitmap, size), ct)).Score, 4);
            bool anomalous = AnomalyMetrics.IsAnomalous(score, threshold);
            scored.Add(new EvaluationItemDto(item.ImageId, expected, anomalous ? "anomaly" : "normal", score,
                anomalous != BODA.VMS.MLOps.Core.Export.DatasetExportWriter.IsNormalClass(expected)));
        }
        if (scored.Count == 0) throw new InvalidOperationException("이 분할에 정상 · 이상 라벨이 붙은 사진이 없습니다.");

        // 결과에 남기는 값(자릿수를 줄인 점수)으로 채점한다 — 화면이 이 결과로 다시 세면 같은 숫자가 나온다
        var report = AnomalyMetrics.Build(scored.Select(s => (s.Expected, s.Score)), threshold);
        var metrics = new Dictionary<string, double>
        {
            ["threshold"] = threshold, ["images"] = scored.Count, ["normals"] = report.Normals, ["anomalies"] = report.Anomalies,
            ["missed"] = report.Missed, ["overkill"] = report.Overkill,
        };
        if (report.Recall is { } recall) metrics["recall"] = recall;
        if (report.OverkillRate is { } overkill) metrics["overkillRate"] = overkill;
        if (report.Auroc is { } auroc) metrics["auroc"] = auroc;
        if (report.MaxNormalScore is { } maxNormal) metrics["maxNormalScore"] = maxNormal;
        if (report.MinAnomalyScore is { } minAnomaly) metrics["minAnomalyScore"] = minAnomaly;

        string headline = $"이상 {report.Anomalies}장 중 놓침 {report.Missed}장 · 정상 {report.Normals}장 중 과검 {report.Overkill}장 (문턱 {threshold:0.00})" +
                          (report.Auroc is { } a ? $" · AUROC {a:0.000}" : "");
        // 놓친 이상이 맨 앞 (점수가 낮은 순 — 문턱에서 먼 것부터), 그다음 과검 (점수가 높은 순), 맞은 것은 뒤
        var ordered = scored.OrderBy(s => s.Correct ? 2 : s.Predicted == "normal" ? 0 : 1)
            .ThenBy(s => s.Predicted == "normal" ? s.Score : -s.Score).ToList();
        return (metrics, headline, new EvaluationResultDto(ordered, Threshold: threshold));
    }

    /// <summary>검출의 대표 숫자를 내는 신뢰도 문턱 — 라인 검사 도구(VMS)의 기본값</summary>
    public const double DetectionConfidence = 0.25;

    /// <summary>모델 상자를 담는 바닥 점수. 이 아래는 AP 에도 화면의 문턱에도 쓰지 않는다 (돌려 보기와 같은 바닥).</summary>
    public const double DetectionScoreFloor = ModelTryService.ScoreFloor;

    /// <summary>
    /// 검출 — 사진마다 모델을 돌려 바닥 점수까지의 상자를 얻고(라인과 같은 NMS), 판에 굳은 상자와 짝을 짓는다.
    /// 정답이 없는 사진(배경 샘플)도 채점한다: 거기서 나온 상자는 전부 헛검출이다.
    /// 놓침 · 헛검출은 문턱에 따라 달라지므로 상자를 그대로 남겨 화면이 문턱을 움직여 다시 세게 한다 —
    /// 대표 숫자는 라인 검사 도구의 기본 문턱에서 낸다.
    /// </summary>
    private async Task<(Dictionary<string, double>, string, EvaluationResultDto)> DetectAsync(
        EvaluationRun run, ModelVersion version, List<DatasetSnapshotService.SnapshotItem> items, Dictionary<Guid, Image> images, CancellationToken ct)
    {
        var classes = Mapping.Json(version.ClassesJson, Array.Empty<string>());
        using var session = inference.Open(version);
        int inputSize = DetectionInference.InputSizeOf(version);
        var scored = new List<EvalImage>(items.Count);

        int done = 0;
        foreach (var item in items)
        {
            await ProgressAsync(run, done++, ct);
            var truth = item.Labels.Select(l => (l.ClassName, Box: l.BoundingBox())).Where(l => l.Box is not null)
                .Select(l => new EvalBox(l.ClassName, Rounded(l.Box!.Value))).ToList();
            var found = await inference.InferAsync(session, version.Format, Required(images, item.ImageId), inputSize,
                DetectionScoreFloor, DetectionPostProcess.DefaultIouThreshold, ct);
            scored.Add(new EvalImage(item.ImageId, truth, found.Select(d => new EvalBox(
                d.ClassIndex >= 0 && d.ClassIndex < classes.Length ? classes[d.ClassIndex] : $"#{d.ClassIndex}",
                Rounded(d.Box), Math.Round(d.Score, 4))).ToList()));
        }

        var report = DetectionMetrics.Build(classes, scored, DetectionConfidence);
        if (report.Truth == 0) throw new InvalidOperationException("이 분할에 상자 라벨이 하나도 없습니다 — 놓친 것을 셀 정답이 없습니다.");

        var metrics = new Dictionary<string, double>
        {
            ["confidence"] = report.Confidence, ["images"] = scored.Count, ["objects"] = report.Truth,
            ["missed"] = report.Missed, ["false"] = report.False, ["recall"] = report.Recall ?? 0,
            ["imagesWithMiss"] = report.ImagesWithMiss, ["imagesWithFalse"] = report.ImagesWithFalse,
        };
        if (report.Precision is { } precision) metrics["precision"] = precision;
        if (report.MeanAveragePrecision is { } map) metrics["mAP50"] = map;
        if (report.MeanIou is { } iou) metrics["meanIou"] = iou;
        foreach (var c in report.PerClass.Where(c => c.Recall is not null)) metrics[$"recall:{c.Name}"] = c.Recall!.Value;

        string headline = $"물체 {report.Truth}개 중 놓침 {report.Missed}개 · 헛검출 {report.False}개 (신뢰도 {report.Confidence:0.00})" +
                          (report.MeanAveragePrecision is { } m ? $" · mAP50 {m:0.000}" : "");
        // 결과에 남기는 값(자릿수를 줄인 것)으로 채점했다 — 화면이 이 결과로 다시 세면 같은 숫자가 나온다
        static NormBox Rounded(NormBox b) => new(Math.Round(b.X, 5), Math.Round(b.Y, 5), Math.Round(b.Width, 5), Math.Round(b.Height, 5));
        static EvaluationBoxDto Dto(EvalBox b, bool truth) =>
            new(b.ClassName, b.Box.X, b.Box.Y, b.Box.Width, b.Box.Height, truth ? null : b.Score);
        // 놓친 것이 있는 사진이 앞에, 그다음 헛검출이 있는 사진 — 화면은 문턱을 움직이면 다시 늘어놓는다
        var order = report.Images.Select((r, i) => (r, i)).OrderByDescending(t => t.r.Missed).ThenByDescending(t => t.r.False).Select(t => t.i);
        return (metrics, headline, new EvaluationResultDto([], Classes: classes,
            Images: order.Select(i => new EvaluationImageDto(scored[i].ImageId,
                scored[i].Truth.Select(b => Dto(b, true)).ToList(), scored[i].Found.Select(b => Dto(b, false)).ToList())).ToList(),
            Confidence: DetectionConfidence, ScoreFloor: DetectionScoreFloor, NmsIou: DetectionPostProcess.DefaultIouThreshold));
    }

    /// <summary>틀린 것이 앞에, 그 안에서는 모델이 확신한 순 — 확신하고 틀린 것이 문턱으로도 걸러지지 않아 가장 위험하다</summary>
    private static List<EvaluationItemDto> Order(List<EvaluationItemDto> scored) =>
        scored.OrderBy(s => s.Correct).ThenByDescending(s => s.Correct ? -s.Score : s.Score).ToList();

    private static Image Required(Dictionary<Guid, Image> images, Guid id) =>
        images.TryGetValue(id, out var image) ? image
            : throw new InvalidOperationException($"판에 든 사진이 저장소에 없습니다 ({id}). 판에 든 사진은 지워지지 않아야 합니다.");
}
