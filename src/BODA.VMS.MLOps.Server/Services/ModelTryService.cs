using System.Diagnostics;
using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 모델 돌려 보기 (개발 문서 §5.5 3번). 승격은 사람이 결정하는데, 그 사람이 지표 숫자만 보고 누르지 않게
/// 사진 위에 결과를 겹쳐 보여 줄 재료를 낸다. WPF 도구의 추론 미리보기를 옮긴 것이다.
///
/// <para><b>읽기만 한다.</b> 라벨을 채우지 않고(그건 <see cref="PrelabelService"/>), 결과를 저장하지도 않는다.</para>
/// <para><b>지원하는 모델.</b> 검출(YOLO · D-FINE)은 사전 라벨링과 같은 추론(<see cref="DetectionInference"/>),
/// 분류 · 이상탐지 · RF-DETR 인스턴스 분할은 <see cref="TaskInference"/> — 후처리는 모두 라인 런타임(VMS)과 같은 규약이다.
/// YOLO-seg 와 PP-OCR 은 후처리 규약을 확인할 실제 모델이 아직 없어, 확인하지 못한 결과를 보여 주느니 거절한다.</para>
/// <para>신뢰도는 낮은 바닥값까지 담아 보내 화면이 문턱을 바로 바꾸게 한다. YOLO 의 NMS 는 느슨하게(<see cref="NmsIou"/>)
/// 걸어 보내고, 화면이 그보다 낮은 IoU 로 더 거른다 — 슬라이더를 움직일 때마다 서버를 부르지 않게.</para>
/// </summary>
public sealed class ModelTryService(
    MlopsDbContext db, DetectionInference inference, TaskInference tasks, ILogger<ModelTryService> logger)
{
    /// <summary>한 번에 돌리는 사진 수 상한. 서버 CPU 로 돌므로 요청 하나가 오래 붙잡지 않게 한다.</summary>
    public const int MaxImages = 24;
    public const double ScoreFloor = 0.05;
    public const double NmsIou = 0.7;

    public async Task<TryModelResultDto> RunAsync(Guid versionId, TryModelRequest req, CancellationToken ct)
    {
        var version = await db.ModelVersions.AsNoTracking().Include(v => v.Model)
                          .FirstOrDefaultAsync(v => v.Id == versionId, ct)
                      ?? throw ApiException.NotFound("모델 버전");

        if (!Supports(version.Model.TaskType, version.Format))
            throw ApiException.BadRequest(ErrorCodes.Validation,
                $"이 모델은 아직 돌려 볼 수 없습니다 ({version.Model.TaskType} · {version.Format}). 돌려 보기는 검출(YOLO · D-FINE) · 분류 · 이상탐지 · RF-DETR 분할 · OCR(PP-OCR 인식)을 지원합니다 — YOLO 분할은 결과 처리를 확인할 실제 모델이 아직 없습니다.");

        var ids = (req.ImageIds ?? []).Distinct().ToArray();
        if (ids.Length == 0)
            throw ApiException.BadRequest(ErrorCodes.Validation, "돌려 볼 사진을 고르세요.");
        if (ids.Length > MaxImages)
            throw ApiException.BadRequest(ErrorCodes.Validation, $"한 번에 {MaxImages}장까지 돌릴 수 있습니다.");

        var images = await db.Images.AsNoTracking().Where(i => ids.Contains(i.Id)).ToDictionaryAsync(i => i.Id, ct);
        var classes = Mapping.Json(version.ClassesJson, Array.Empty<string>());
        bool detection = version.Model.TaskType == TaskType.Detection;
        bool ocr = version.Format == ModelFormat.PpOcr;
        int inputSize = DetectionInference.InputSizeOf(version);
        double? nms = version.Format == ModelFormat.Yolo ? NmsIou : null;
        double? threshold = null;

        var watch = Stopwatch.StartNew();
        var results = new List<TryImageResultDto>(ids.Length);
        using (var session = inference.Open(version))
        {
            var size = detection ? (inputSize, inputSize) : TaskInference.InputSizeOf(session, version);
            if (version.Format == ModelFormat.Anomaly) threshold = AnomalyThresholdOf(session);
            // OCR: 사전이 없으면 사진을 돌리기 전에 멈춘다. 글자 상자는 사진을 고른 데이터셋의 라벨에서 온다.
            string[]? characters = ocr ? TaskInference.OcrCharactersOf(session) : null;
            var textBoxes = ocr ? await TextBoxesAsync(req.DatasetId, ids, ct) : null;
            foreach (var id in ids)   // 고른 순서대로 돌려준다 — 화면의 격자 순서와 같게
            {
                ct.ThrowIfCancellationRequested();
                if (!images.TryGetValue(id, out var image))
                {
                    results.Add(new TryImageResultDto(id, [], null, "사진이 없습니다."));
                    continue;
                }
                try
                {
                    if (detection)
                    {
                        var found = await inference.InferAsync(session, version.Format, image, inputSize, ScoreFloor, nms ?? 1.0, ct);
                        var detections = found
                            .OrderByDescending(d => d.Score)
                            .Select(d => new TryDetectionDto(d.ClassIndex, NameOf(classes, d.ClassIndex),
                                Math.Round(d.Score, 4), d.Box.X, d.Box.Y, d.Box.Width, d.Box.Height))
                            .ToList();
                        results.Add(new TryImageResultDto(id, detections, detections.Count == 0 ? null : detections[0].Score));
                    }
                    else if (ocr)
                    {
                        using var bitmap = await tasks.DecodeAsync(image, ct);
                        var boxes = textBoxes!.GetValueOrDefault(id, []);
                        results.Add(await Task.Run(() => RunOcr(session, bitmap, boxes, characters!, id), ct));
                    }
                    else
                    {
                        using var bitmap = await tasks.DecodeAsync(image, ct);
                        results.Add(await Task.Run(() => RunTask(session, version.Format, bitmap, size, classes, id), ct));
                    }
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    // 한 장이 깨져도 나머지는 보여 준다
                    logger.LogWarning(ex, "돌려 보기 실패 {ImageId}", id);
                    results.Add(new TryImageResultDto(id, [], null, ex.Message));
                }
            }
        }

        logger.LogInformation("돌려 보기 · 모델 버전 {Version} v{Number} · {Count}장 {Elapsed}ms",
            version.Id, version.Number, ids.Length, watch.ElapsedMilliseconds);
        return new TryModelResultDto(version.Id, version.Format, classes, ScoreFloor, nms, results, watch.ElapsedMilliseconds,
            version.Model.TaskType, threshold);
    }

    public static bool Supports(TaskType task, ModelFormat format) => ModelTrySupport.Supports(task, format);

    /// <summary>
    /// 그 데이터셋에서 사람이 그린 글자 상자 (사진별, 읽는 순서 — 위에서 아래로, 같은 높이면 왼쪽부터). 인식 모델은 글자 줄 하나를 받으므로 읽을 자리가 있어야 한다 —
    /// 라인에서는 그 자리를 검사 도구의 ROI(또는 글자 찾기 모델)가 정하고, 여기서는 라벨 상자가 정한다.
    /// 라벨의 글자를 함께 들고 가 읽은 글자와 견준다. 데이터셋을 주지 않았으면 비어 있다(사진 전체를 한 줄로 읽는다).
    /// </summary>
    private async Task<Dictionary<Guid, List<(NormBox Box, string? Text)>>> TextBoxesAsync(Guid? datasetId, Guid[] imageIds, CancellationToken ct)
    {
        var result = new Dictionary<Guid, List<(NormBox, string?)>>();
        if (datasetId is not { } id) return result;

        var rows = await db.Annotations.AsNoTracking()
            .Where(a => a.DatasetId == id && imageIds.Contains(a.ImageId) && a.Shape == AnnotationShape.Text)
            .ToListAsync(ct);
        foreach (var row in rows)
        {
            if (AnnotationPayload.FromJson(row.Shape, row.ClassName, row.PayloadJson) is not { Box: { } box } label) continue;
            if (!result.TryGetValue(row.ImageId, out var list)) result[row.ImageId] = list = [];
            list.Add((box, label.Text));
        }
        // 한 번에 저장한 라벨은 만든 시각이 같아 그 순서로는 줄이 뒤섞인다 — 자리로 정한다
        foreach (var list in result.Values)
            list.Sort((a, b) => a.Item1.Y != b.Item1.Y ? a.Item1.Y.CompareTo(b.Item1.Y) : a.Item1.X.CompareTo(b.Item1.X));
        return result;
    }

    /// <summary>
    /// OCR — 라벨 상자마다 한 줄씩 읽는다. 상자가 없으면 사진 전체를 한 줄로 읽는다 (ROI 로 잘라 둔 사진).
    /// 못 읽은 줄도 빈 글자로 담아 보낸다 — 화면이 "라벨은 있는데 못 읽었다" 를 보여 줘야 한다.
    /// </summary>
    private TryImageResultDto RunOcr(
        Microsoft.ML.OnnxRuntime.InferenceSession session, SkiaSharp.SKBitmap bitmap,
        List<(NormBox Box, string? Text)> boxes, string[] characters, Guid id)
    {
        var texts = new List<TryTextDto>();
        if (boxes.Count == 0)
        {
            var line = tasks.RecognizeLine(session, bitmap, null, characters) ?? new OcrLine("", 0);
            texts.Add(new TryTextDto(0, 0, 1, 1, line.Text, Math.Round(line.Confidence, 4)));
        }
        else
        {
            foreach (var (box, expected) in boxes)
            {
                var b = box.Clamped();
                var line = tasks.RecognizeLine(session, bitmap, b, characters) ?? new OcrLine("", 0);
                texts.Add(new TryTextDto(b.X, b.Y, b.Width, b.Height, line.Text, Math.Round(line.Confidence, 4), expected));
            }
        }
        var read = texts.Where(t => t.Text.Length > 0).ToList();
        return new TryImageResultDto(id, [], read.Count == 0 ? null : read.Min(t => t.Confidence), Texts: texts);
    }

    private TryImageResultDto RunTask(
        Microsoft.ML.OnnxRuntime.InferenceSession session, ModelFormat format, SkiaSharp.SKBitmap bitmap,
        (int Width, int Height) size, string[] classes, Guid id)
    {
        switch (format)
        {
            case ModelFormat.Classifier:
            {
                var top = tasks.Classify(session, bitmap, size)
                    .Select(c => new TryClassScoreDto(c.ClassIndex, NameOf(classes, c.ClassIndex), Math.Round(c.Score, 4)))
                    .ToList();
                return new TryImageResultDto(id, [], top.Count == 0 ? null : top[0].Score, TopClasses: top);
            }
            case ModelFormat.Anomaly:
            {
                var a = tasks.Anomaly(session, bitmap, size);
                string? heatmap = a.Map is null ? null : DataUrl(TaskInference.HeatmapPng(a.Map, a.MapWidth, a.MapHeight));
                return new TryImageResultDto(id, [], Math.Round(a.Score, 4), Heatmap: heatmap);
            }
            default:   // RF-DETR 분할 — 바닥값까지 담아 보내고 문턱은 화면이 건다 (런타임처럼 NMS 는 없다)
            {
                var found = tasks.RfdetrSeg(session, bitmap, size, ScoreFloor)
                    .Select(s => new TryDetectionDto(s.ClassIndex, NameOf(classes, s.ClassIndex), Math.Round(s.Score, 4),
                        s.Box.X, s.Box.Y, s.Box.Width, s.Box.Height, DataUrl(TaskInference.MaskPng(s.Mask, s.MaskWidth, s.MaskHeight))))
                    .ToList();
                return new TryImageResultDto(id, found, found.Count == 0 ? null : found[0].Score);
            }
        }
    }

    /// <summary>모델에 새긴 이상 문턱 (train_anomaly.py 가 0.5 로 맞춰 내보낸다). 없거나 못 읽으면 null — 화면은 0.5 로 시작한다.</summary>
    internal static double? AnomalyThresholdOf(Microsoft.ML.OnnxRuntime.InferenceSession session) =>
        session.ModelMetadata.CustomMetadataMap.TryGetValue("threshold", out var raw)
        && double.TryParse(raw, System.Globalization.NumberStyles.Float, System.Globalization.CultureInfo.InvariantCulture, out var t)
        && t > 0 ? t : null;

    private static string NameOf(string[] classes, int index) =>
        index >= 0 && index < classes.Length ? classes[index] : $"#{index}";

    private static string DataUrl(byte[] png) => "data:image/png;base64," + Convert.ToBase64String(png);
}
