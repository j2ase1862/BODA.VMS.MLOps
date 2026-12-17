using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Server.Auth;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Server.Storage;
using Microsoft.EntityFrameworkCore;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>사전 라벨링 한 번의 결과</summary>
public sealed record PrelabelResult(
    int Considered, int Inferred, int Filled, int Skipped, int Annotations, string? Message);

/// <summary>
/// 후보 모델로 미라벨 이미지를 훑어 초기 라벨과 불확실도를 채운다 (개발 문서 §5.4 Active Learning).
///
/// <para><b>워커가 아니라 서버가 돌린다.</b>
/// 학습은 GPU 와 파이썬이 필요해 워커의 몫이지만, 추론은 ONNX Runtime 하나면 되고
/// 서버는 SAM 보조 때문에 이미 그것을 들고 있다. 작업 큐·데이터셋 동기화·아티팩트 왕복을
/// 한 벌 더 만드는 대신, 이미 있는 것으로 끝낸다. 사진 수백 장이면 몇십 초다.
/// </para>
/// <para><b>사람이 손댄 이미지는 건드리지 않는다.</b>
/// 실제로 채우는 일은 <see cref="LabelingService.PrefillAsync"/> 가 하고,
/// 거기서 이미 라벨·검토가 끝난 이미지를 걸러 낸다. 여기서는 대상 고르기와 추론만 한다.
/// </para>
/// <para><b>유형마다 초안의 뜻이 다르다.</b>
/// 검출은 상자, 인스턴스 분할은 마스크의 윤곽, 분류는 1위 클래스, 이상탐지는 "정상" (불량은 종류를 모르므로 비워 둔다),
/// OCR 은 사진 전체를 한 줄로 읽은 글자다. 추론은 돌려 보기 · 평가와 같은 길이고(<see cref="TaskInference"/>),
/// 모델의 답을 초안으로 바꾸는 규칙은 <see cref="PrelabelRules"/> 한 곳이다 — 자신 없으면 비워 두고 애매함만 남긴다.
/// YOLO 분할은 결과 처리를 확인할 실제 모델이 없어 거절한다.
/// </para>
/// </summary>
public sealed class PrelabelService(
    MlopsDbContext db,
    LabelingService labeling,
    DetectionInference inference,
    TaskInference tasks,
    ILogger<PrelabelService> logger,
    TimeProvider clock)
{
    /// <summary>한 번에 훑을 이미지 수 상한. 요청이 너무 길어지지 않도록 나눠 부르게 한다.</summary>
    public const int MaxImagesPerCall = 500;


    public async Task<PrelabelResult> RunAsync(
        Guid datasetId, Guid modelVersionId, double confidence, int maxImages,
        CurrentUser user, CancellationToken ct, IReadOnlyCollection<Guid>? onlyImages = null)
    {
        var dataset = await db.Datasets.AsNoTracking().FirstOrDefaultAsync(d => d.Id == datasetId, ct)
                      ?? throw ApiException.NotFound("데이터셋");
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model)
                          .FirstOrDefaultAsync(v => v.Id == modelVersionId, ct)
                      ?? throw ApiException.NotFound("모델 버전");

        if (version.Model.TaskType != dataset.TaskType)
            throw ApiException.BadRequest(ErrorCodes.TaskTypeMismatch,
                $"데이터셋은 {dataset.TaskType} 인데 모델은 {version.Model.TaskType} 입니다.");
        if (!ModelTrySupport.SupportsPrelabel(dataset.TaskType, version.Format))
            throw ApiException.BadRequest(ErrorCodes.Validation,
                $"이 규약({version.Format})은 사전 라벨링을 아직 지원하지 않습니다. " +
                "검출(YOLO · D-FINE) · 인스턴스 분할(RF-DETR) · 분류 · 이상탐지 · OCR(PP-OCR 인식) 모델이어야 합니다.");

        // 모델의 클래스 이름을 데이터셋 클래스에 맞춘다. 없는 이름은 버린다 —
        // 이름이 다른 모델을 잘못 골랐을 때 조용히 엉뚱한 라벨이 붙는 것을 막는다.
        var modelClasses = Mapping.Json(version.ClassesJson, Array.Empty<string>());
        var datasetClasses = DatasetService.ClassesOf(dataset);
        var shared = modelClasses.Where(c => datasetClasses.Contains(c, StringComparer.Ordinal)).ToArray();
        // OCR 은 클래스가 뜻이 없다(글자 상자의 이름일 뿐) — 읽은 글자가 곧 라벨이다
        if (shared.Length == 0 && dataset.TaskType != TaskType.Ocr)
            throw ApiException.BadRequest(ErrorCodes.ClassMismatch,
                $"모델 클래스({string.Join(", ", modelClasses)})가 데이터셋 클래스({string.Join(", ", datasetClasses)})와 하나도 겹치지 않습니다.");
        // 이상탐지의 초안은 "정상" 이다 — 정상 클래스가 없는 데이터셋에는 붙일 것이 없다
        if (dataset.TaskType == TaskType.Anomaly && !datasetClasses.Any(Core.Export.DatasetExportWriter.IsNormalClass))
            throw ApiException.BadRequest(ErrorCodes.ClassMismatch,
                $"데이터셋에 정상 클래스(good · normal · ok · 정상)가 없습니다 — 이상탐지 사전 라벨은 정상 사진에 그 클래스를 붙입니다. 지금 클래스: {string.Join(", ", datasetClasses)}");
        if (datasetClasses.Length == 0)
            throw ApiException.BadRequest(ErrorCodes.ClassMismatch, "데이터셋에 클래스가 없습니다.");

        var targets = await UnlabeledImagesAsync(datasetId, Math.Clamp(maxImages, 1, MaxImagesPerCall), onlyImages, ct);
        if (targets.Count == 0)
            return new PrelabelResult(0, 0, 0, 0, 0, "채울 미라벨 이미지가 없습니다.");

        var started = clock.GetTimestamp();

        var predictions = new Dictionary<Guid, IReadOnlyList<LabelAnnotation>>();
        var uncertainty = new Dictionary<Guid, double>();
        int skipped = 0, annotations = 0;

        using (var session = inference.Open(version))
        {
            var draft = DraftFor(dataset.TaskType, version, session, modelClasses, datasetClasses, confidence);
            foreach (var image in targets)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    var made = await draft(image, ct);
                    var labels = made.Labels.Where(a => a.IsValid(out _)).ToList();
                    predictions[image.Id] = labels;
                    uncertainty[image.Id] = made.Uncertainty;
                    annotations += labels.Count;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 한 장이 깨져도 나머지는 계속 본다. 못 본 장은 그대로 미라벨로 남는다.
                    logger.LogWarning(ex, "사전 라벨링 실패 {ImageId}", image.Id);
                    skipped++;
                }
            }
        }

        int filled = await labeling.PrefillAsync(datasetId, predictions, uncertainty, user, ct);

        var elapsed = clock.GetElapsedTime(started);
        logger.LogInformation("사전 라벨링 {Dataset} · 모델 v{Number} · {Inferred}장 {Elapsed:0.0}초 · 채움 {Filled}",
            datasetId, version.Number, predictions.Count, elapsed.TotalSeconds, filled);

        var message = dataset.TaskType != TaskType.Ocr && shared.Length < modelClasses.Length
            ? $"모델 클래스 {modelClasses.Length}개 중 {shared.Length}개만 데이터셋에 있어 나머지 예측은 버렸습니다."
            : null;
        return new PrelabelResult(targets.Count, predictions.Count, filled, skipped, annotations, message);
    }

    /// <summary>
    /// 유형마다 사진 한 장을 초안으로 바꾸는 길. 추론은 돌려 보기 · 평가와 같은 코드이고, 초안 규칙은 <see cref="PrelabelRules"/> 다.
    /// 모델에 달린 값(입력 크기 · 문자 사전 · 이상 문턱)은 여기서 한 번만 읽는다.
    /// </summary>
    private Func<Image, CancellationToken, Task<PrelabelDraft>> DraftFor(
        TaskType task, ModelVersion version, InferenceSession session,
        string[] modelClasses, IReadOnlyList<string> datasetClasses, double confidence)
    {
        switch (task)
        {
            case TaskType.Detection:
            {
                int inputSize = DetectionInference.InputSizeOf(version);
                return async (image, ct) =>
                {
                    var found = await inference.InferAsync(session, version.Format, image, inputSize, confidence, DetectionPostProcess.DefaultIouThreshold, ct);
                    var labels = found
                        .Where(d => d.ClassIndex >= 0 && d.ClassIndex < modelClasses.Length)
                        .Select(d => new { Detection = d, Name = modelClasses[d.ClassIndex] })
                        .Where(x => datasetClasses.Contains(x.Name, StringComparer.Ordinal))
                        .Select(x => new LabelAnnotation { Shape = AnnotationShape.Box, ClassName = x.Name, Box = x.Detection.Box.Clamped() })
                        .ToList();
                    return new PrelabelDraft(labels, UncertaintyScore.ForDetections(found));
                };
            }
            case TaskType.Classification:
            {
                var size = TaskInference.InputSizeOf(session, version);
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    return PrelabelRules.Classification(await Task.Run(() => tasks.Classify(session, bitmap, size), ct), modelClasses, datasetClasses, confidence);
                };
            }
            case TaskType.Anomaly:
            {
                var size = TaskInference.InputSizeOf(session, version);
                // 신뢰도 문턱은 쓰지 않는다 — 정상인지는 모델에 새긴 이상 문턱이 가른다 (라인 도구와 같은 값)
                double threshold = ModelTryService.AnomalyThresholdOf(session) ?? EvaluationService.DefaultAnomalyThreshold;
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    return PrelabelRules.Anomaly((await Task.Run(() => tasks.Anomaly(session, bitmap, size), ct)).Score, threshold, datasetClasses);
                };
            }
            case TaskType.Ocr:
            {
                var characters = TaskInference.OcrCharactersOf(session);
                string className = datasetClasses[0];
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    return PrelabelRules.Ocr(await Task.Run(() => tasks.RecognizeLine(session, bitmap, null, characters), ct), className, confidence);
                };
            }
            case TaskType.Segmentation:
            {
                var size = TaskInference.InputSizeOf(session, version);
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    return PrelabelRules.Segmentation(await Task.Run(() => tasks.RfdetrSeg(session, bitmap, size, confidence), ct), modelClasses, datasetClasses);
                };
            }
            default:
                throw ApiException.BadRequest(ErrorCodes.Validation, $"{task} 데이터셋은 사전 라벨링을 지원하지 않습니다.");
        }
    }

    /// <summary>
    /// 아직 사람이 손대지 않은 이미지만 고른다. 이미 라벨·검토가 끝난 것은 대상이 아니고,
    /// 남이 잠가 둔 것도 건드리지 않는다.
    /// </summary>
    private async Task<List<Image>> UnlabeledImagesAsync(Guid datasetId, int take, IReadOnlyCollection<Guid>? only, CancellationToken ct)
    {
        var memberIds = await db.DatasetImages.AsNoTracking()
            .Where(m => m.DatasetId == datasetId).Select(m => m.ImageId).ToListAsync(ct);
        // 새 사진 훑기에서 골라 담은 것만 채울 때 — 그 밖의 미라벨은 사람이 따로 정한다
        if (only is { Count: > 0 }) memberIds = memberIds.Where(only.Contains).ToList();
        if (memberIds.Count == 0) return [];

        var states = await db.ImageLabelStates.AsNoTracking()
            .Where(s => s.DatasetId == datasetId).ToDictionaryAsync(s => s.ImageId, ct);

        var now = clock.GetUtcNow().UtcDateTime;
        var wanted = memberIds.Where(id =>
        {
            if (!states.TryGetValue(id, out var state)) return true;
            if (state.Status is LabelStatus.Labeled or LabelStatus.Reviewed) return false;
            if (state.AnnotationCount > 0) return false;
            return state.LockExpiresAt is null || state.LockExpiresAt <= now;
        }).Take(take).ToList();

        if (wanted.Count == 0) return [];
        var images = await db.Images.AsNoTracking().Where(i => wanted.Contains(i.Id)).ToListAsync(ct);
        return images;
    }
}
