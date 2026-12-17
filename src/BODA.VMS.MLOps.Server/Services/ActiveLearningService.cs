using System.Diagnostics;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Server.Data;
using BODA.VMS.MLOps.Server.Data.Entities;
using Microsoft.ML.OnnxRuntime;
using Microsoft.EntityFrameworkCore;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 새 사진 훑기 (Active Learning, 개발 문서 §5.4 · §5.5 4번). WPF 도구의 "폴더를 훑어 실패작 고르기" 를 옮긴 것이다 —
/// 웹에서 폴더에 해당하는 것은 수집 사진(이미지 풀)이다.
///
/// <para><b>훑기만 한다.</b> 데이터셋에 담는 것은 사람이 고른 뒤 따로 부른다(사진 담기 + 고른 사진만 사전 라벨링).
/// 모델이 헷갈린 사진을 자동으로 담으면, 사람이 보지 않은 사진이 학습 데이터로 흘러간다.</para>
/// <para><b>순서는 "모델이 자신 없어 한 사진부터"</b> — 후보가 하나도 없는 것, 그다음 가장 높은 점수가 낮은 순.
/// WPF 의 "신뢰도 낮은 순" 과 같다. 이번 묶음 안에서의 순서이고, 이미지 풀은 최근 것부터 묶음으로 나눠 훑는다.</para>
/// <para>추론은 돌려 보기와 같은 길(<see cref="DetectionInference"/> · <see cref="TaskInference"/>)로, 같은 바닥값·NMS 로 돈다.
/// 무엇이 "자신 없음" 인지는 유형마다 다르다 — 검출 · 분할은 후보가 없거나 최고 점수가 낮은 것, 분류는 1위 확률이 낮은 것,
/// 이상탐지는 점수가 문턱에 가까운 것(<see cref="PrelabelRules.Anomaly"/> 와 같은 식)이다.
/// OCR 은 하지 않는다 — 수집 사진에는 읽을 자리가 정해져 있지 않다.</para>
/// </summary>
public sealed class ActiveLearningService(
    MlopsDbContext db, ImagePoolService pool, DetectionInference inference, TaskInference tasks, ILogger<ActiveLearningService> logger)
{
    /// <summary>한 번에 훑는 사진 수 상한. 서버 CPU 로 돌므로 요청 하나가 너무 오래 붙잡지 않게 한다.</summary>
    public const int MaxPerScan = 60;

    public async Task<ActiveLearningScanResultDto> ScanAsync(Guid datasetId, ActiveLearningScanRequest req, CancellationToken ct)
    {
        var dataset = await db.Datasets.AsNoTracking().FirstOrDefaultAsync(d => d.Id == datasetId, ct)
                      ?? throw ApiException.NotFound("데이터셋");
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model)
                          .FirstOrDefaultAsync(v => v.Id == req.ModelVersionId, ct)
                      ?? throw ApiException.NotFound("모델 버전");

        if (dataset.TaskType == TaskType.Ocr)
            throw ApiException.BadRequest(ErrorCodes.Validation,
                "OCR 데이터셋은 새 사진 훑기를 하지 않습니다 — 인식 모델은 글자 줄 하나를 읽는데, 수집 사진에는 읽을 자리가 정해져 있지 않습니다.");
        if (version.Model.TaskType != dataset.TaskType)
            throw ApiException.BadRequest(ErrorCodes.TaskTypeMismatch,
                $"데이터셋은 {dataset.TaskType} 인데 모델은 {version.Model.TaskType} 입니다.");
        if (!ModelTrySupport.SupportsScan(dataset.TaskType, version.Format))
            throw ApiException.BadRequest(ErrorCodes.Validation,
                $"이 규약({version.Format})은 새 사진 훑기를 아직 지원하지 않습니다. 검출(YOLO · D-FINE) · 인스턴스 분할(RF-DETR) · 분류 · 이상탐지 모델이어야 합니다.");

        // 이름이 하나도 겹치지 않는 모델로 훑으면 고른 뒤 미리 채울 라벨이 하나도 없다 — 사전 라벨링과 같은 규칙
        var modelClasses = Mapping.Json(version.ClassesJson, Array.Empty<string>());
        var datasetClasses = DatasetService.ClassesOf(dataset);
        if (!modelClasses.Any(c => datasetClasses.Contains(c, StringComparer.Ordinal)))
            throw ApiException.BadRequest(ErrorCodes.ClassMismatch,
                $"모델 클래스({string.Join(", ", modelClasses)})가 데이터셋 클래스({string.Join(", ", datasetClasses)})와 하나도 겹치지 않습니다.");

        int take = Math.Clamp(req.Take, 1, MaxPerScan);
        var (images, total) = await pool.ListAsync(new ImagePoolService.ImageQuery(
            datasetId, InDataset: false, req.Source, LineId: null, req.Tag, Search: null, LabelStatus: null,
            Skip: Math.Max(0, req.Skip), Take: take), ct);

        var watch = Stopwatch.StartNew();
        var items = new List<ActiveLearningItemDto>(images.Count);

        if (images.Count > 0)
        {
            using var session = inference.Open(version);
            var look = LookFor(dataset.TaskType, version, session, modelClasses, datasetClasses);
            foreach (var image in images)
            {
                ct.ThrowIfCancellationRequested();
                try
                {
                    items.Add(await look(image, ct));
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "새 사진 훑기 실패 {ImageId}", image.Id);
                    items.Add(new ActiveLearningItemDto(image.ToDto(), null, [], ex.Message));
                }
            }
        }

        // 자신 없어 한 순서 — 애매함이 큰 것부터. 읽지 못한 사진은 맨 뒤.
        // (검출 · 분할 · 분류의 애매함은 1 − 최고 점수라 "후보 없음 → 최고 점수가 낮은 순" 과 같다)
        var ordered = items
            .OrderBy(i => i.Error is null ? 0 : 1)
            .ThenByDescending(i => i.Uncertainty)
            .ToList();

        logger.LogInformation("새 사진 훑기 {Dataset} · 모델 v{Number} · {Count}장 {Elapsed}ms (풀 {Total}장 중 {Skip}부터)",
            datasetId, version.Number, images.Count, watch.ElapsedMilliseconds, total, req.Skip);
        return new ActiveLearningScanResultDto(version.Id, modelClasses, ModelTryService.ScoreFloor,
            images.Count, total, Math.Max(0, req.Skip) + images.Count, ordered, watch.ElapsedMilliseconds, dataset.TaskType);
    }

    /// <summary>유형마다 사진 한 장을 "모델의 답 + 얼마나 애매한가" 로 바꾸는 길</summary>
    private Func<Image, CancellationToken, Task<ActiveLearningItemDto>> LookFor(
        TaskType task, ModelVersion version, InferenceSession session, string[] modelClasses, IReadOnlyList<string> datasetClasses)
    {
        string NameOf(int index) => index >= 0 && index < modelClasses.Length ? modelClasses[index] : $"#{index}";
        ActiveLearningItemDto Boxes(Image image, List<TryDetectionDto> detections) => new(
            image.ToDto(), detections.Count == 0 ? null : detections[0].Score, detections,
            Uncertainty: detections.Count == 0 ? 1 : Math.Clamp(1 - detections[0].Score, 0, 1));

        switch (task)
        {
            case TaskType.Detection:
            {
                int inputSize = DetectionInference.InputSizeOf(version);
                double nms = version.Format == ModelFormat.Yolo ? ModelTryService.NmsIou : 1.0;
                return async (image, ct) =>
                {
                    var found = await inference.InferAsync(session, version.Format, image, inputSize, ModelTryService.ScoreFloor, nms, ct);
                    return Boxes(image, found.OrderByDescending(d => d.Score)
                        .Select(d => new TryDetectionDto(d.ClassIndex, NameOf(d.ClassIndex), Math.Round(d.Score, 4), d.Box.X, d.Box.Y, d.Box.Width, d.Box.Height))
                        .ToList());
                };
            }
            case TaskType.Segmentation:
            {
                // 마스크는 싣지 않는다 — 고르는 화면이라 상자면 충분하고, 60장의 마스크는 응답을 몇십 MB 로 만든다
                var size = TaskInference.InputSizeOf(session, version);
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    var found = await Task.Run(() => tasks.RfdetrSeg(session, bitmap, size, ModelTryService.ScoreFloor), ct);
                    return Boxes(image, found.OrderByDescending(s => s.Score)
                        .Select(s => new TryDetectionDto(s.ClassIndex, NameOf(s.ClassIndex), Math.Round(s.Score, 4), s.Box.X, s.Box.Y, s.Box.Width, s.Box.Height))
                        .ToList());
                };
            }
            case TaskType.Classification:
            {
                var size = TaskInference.InputSizeOf(session, version);
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    var top = await Task.Run(() => tasks.Classify(session, bitmap, size), ct);
                    if (top.Count == 0) return new ActiveLearningItemDto(image.ToDto(), null, [], Verdict: "결과 없음");
                    string verdict = string.Join(" · ", top.Take(2).Select(c => $"{NameOf(c.ClassIndex)} {c.Score:0.00}"));
                    return new ActiveLearningItemDto(image.ToDto(), Math.Round(top[0].Score, 4), [],
                        Uncertainty: Math.Clamp(1 - top[0].Score, 0, 1), Verdict: verdict);
                };
            }
            case TaskType.Anomaly:
            {
                var size = TaskInference.InputSizeOf(session, version);
                double threshold = ModelTryService.AnomalyThresholdOf(session) ?? EvaluationService.DefaultAnomalyThreshold;
                return async (image, ct) =>
                {
                    using var bitmap = await tasks.DecodeAsync(image, ct);
                    double score = (await Task.Run(() => tasks.Anomaly(session, bitmap, size), ct)).Score;
                    // 애매함은 사전 라벨과 같은 식 — 문턱에 가까울수록 크다
                    var draft = PrelabelRules.Anomaly(score, threshold, datasetClasses);
                    bool anomalous = Core.Evaluation.AnomalyMetrics.IsAnomalous(score, threshold);
                    return new ActiveLearningItemDto(image.ToDto(), Math.Round(score, 4), [],
                        Uncertainty: draft.Uncertainty, Verdict: $"점수 {score:0.000} → {(anomalous ? "이상" : "정상")} (문턱 {threshold:0.00})");
                };
            }
            default:
                throw ApiException.BadRequest(ErrorCodes.Validation, $"{task} 데이터셋은 새 사진 훑기를 지원하지 않습니다.");
        }
    }
}
