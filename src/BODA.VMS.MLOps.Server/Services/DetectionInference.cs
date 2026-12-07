using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Server.Storage;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 레지스트리에 등록된 검출 모델(YOLO · D-FINE)을 사진 한 장에 돌린다.
/// 사전 라벨링(<see cref="PrelabelService"/>)과 모델 돌려 보기(<see cref="ModelTryService"/>)가 같은 추론을 쓴다 —
/// 둘이 다르게 돌면 "돌려 보기에서는 잡혔는데 미리 채우기에서는 안 잡힌다" 가 생긴다.
///
/// <para><b>전처리와 입력은 규약마다 다르고, 규약은 런타임(VMS)이 정한다.</b>
/// YOLO 는 레터박스(<see cref="LetterBox"/>, 여백 회색 114) + RGB 0~1. D-FINE 은 비율을 무시하고 늘려 맞춘 리사이즈 + RGB 0~1 에
/// 원본 크기 <c>orig_target_sizes</c>(h, w, int64)를 함께 넣고, 상자를 원본 픽셀 xyxy 로 받는다
/// (VMS <c>DFineOnnxEngine</c>, <c>train_dfine.py</c> export). 크기 입력을 빠뜨리면 세션 실행이 실패해,
/// 한동안 D-FINE 모델의 사전 라벨링이 모든 사진을 건너뛰었다.</para>
/// <para><b>픽셀까지 VMS 와 같게 만든다.</b> 리사이즈는 OpenCV <c>INTER_LINEAR</c> 이식(<see cref="TaskInference.ResizeLinear"/>),
/// 디코딩 · 0~1 나누기 순서도 분류 · 분할과 같은 코드를 쓴다. SkiaSharp 리사이즈로는 상자가 1 px 남짓, 점수가 0.001 가량 달랐다.</para>
/// <para>여기서 여는 모델은 업로드 검증을 이미 통과한 레지스트리 아티팩트다. 업로드 경로에서는 세션을 만들지 않는다
/// (판별은 <c>OnnxSafeReader</c> 가 protobuf 만 읽는다).</para>
/// </summary>
public sealed class DetectionInference(IArtifactStorage storage)
{
    /// <summary>검출 모델 기본 입력 크기 (메타에 imgsz 가 없을 때)</summary>
    public const int DefaultInputSize = 640;

    public static bool Supports(ModelFormat format) => format is ModelFormat.Yolo or ModelFormat.DFine;

    public static int InputSizeOf(ModelVersion version) => version.InputSize is > 0 ? version.InputSize.Value : DefaultInputSize;

    public InferenceSession Open(ModelVersion version)
    {
        var artifact = storage.LocalPath(version.ArtifactKey);
        if (artifact is null || !File.Exists(artifact))
            throw ApiException.NotFound("모델 아티팩트 파일");

        var options = new Microsoft.ML.OnnxRuntime.SessionOptions
        {
            GraphOptimizationLevel = GraphOptimizationLevel.ORT_ENABLE_ALL,
        };
        try
        {
            return new InferenceSession(artifact, options);
        }
        catch (Exception ex)
        {
            // 손상된 ONNX 가 네이티브 예외로 올라와도 요청은 ApiError 로 끝나야 한다
            throw ApiException.BadRequest(ErrorCodes.Validation, $"모델을 여는 데 실패했습니다: {ex.Message}");
        }
    }

    /// <param name="iou">클래스별 NMS 문턱 (YOLO · D-FINE 모두, VMS 와 같다). 1 이상이면 D-FINE 은 거르지 않는다.</param>
    public async Task<List<Detection>> InferAsync(
        InferenceSession session, ModelFormat format, Image image, int inputSize,
        double confidence, double iou, CancellationToken ct)
    {
        await using var stream = storage.OpenRead(image.StorageKey);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        memory.Position = 0;

        return await Task.Run(() =>
        {
            using var bitmap = TaskInference.DecodeRgba(memory);

            if (format != ModelFormat.DFine)
            {
                var box = LetterBox.For(bitmap.Width, bitmap.Height, inputSize);
                var inputName = session.InputMetadata.Keys.First();
                using var yolo = session.Run([NamedOnnxValue.CreateFromTensor(inputName, LetterBoxTensor(bitmap, box))]);
                return ReadYolo(yolo, box, confidence, iou);
            }

            // D-FINE — 크기 입력은 이름으로, 없으면 int64 입력으로 찾는다 (런타임과 같은 규칙)
            var names = session.InputMetadata.Keys.ToList();
            var sizesInput = names.FirstOrDefault(n => n == "orig_target_sizes")
                             ?? names.FirstOrDefault(n => session.InputMetadata[n].ElementType == typeof(long));
            var imagesInput = names.FirstOrDefault(n => n != sizesInput) ?? names[0];

            var inputs = new List<NamedOnnxValue> { NamedOnnxValue.CreateFromTensor(imagesInput, StretchedTensor(bitmap, inputSize)) };
            if (sizesInput is not null)
            {
                var sizes = new DenseTensor<long>([1, 2]);
                sizes[0, 0] = bitmap.Height;   // (h, w) — 순서가 바뀌면 정사각형이 아닌 사진에서 상자가 어긋난다
                sizes[0, 1] = bitmap.Width;
                inputs.Add(NamedOnnxValue.CreateFromTensor(sizesInput, sizes));
            }
            using var results = session.Run(inputs);
            var found = ReadDFine(results, bitmap.Width, bitmap.Height, confidence, hasSizesInput: sizesInput is not null);
            // VMS 는 D-FINE 에도 클래스별 NMS 를 건다 (낮은 문턱에서 겹친 상자). 1 이상이면 거르지 않는다 — 화면이 거른다.
            return iou < 1 ? DetectionPostProcess.NonMaxSuppression(found, iou) : found;
        }, ct);
    }

    /// <summary>
    /// 레터박스 — VMS <c>YoloOnnxEngine</c> 와 같다: 줄인 그림(INTER_LINEAR)을 회색(114) 정사각형 가운데에 놓고 0~1 로 나눈다.
    /// </summary>
    public static DenseTensor<float> LetterBoxTensor(SKBitmap rgba, LetterBox box)
    {
        var resized = TaskInference.ResizeLinear(rgba.GetPixelSpan(), rgba.RowBytes, rgba.Width, rgba.Height, box.ScaledWidth, box.ScaledHeight);
        int size = box.InputSize;
        var canvas = new byte[size * size * 3];
        Array.Fill(canvas, (byte)114);
        int rowBytes = box.ScaledWidth * 3;
        for (int y = 0; y < box.ScaledHeight; y++)
            Array.Copy(resized, y * rowBytes, canvas, ((y + box.PadY) * size + box.PadX) * 3, rowBytes);
        return TaskInference.UnitTensor(canvas, size, size);
    }

    /// <summary>D-FINE 규약 — 비율을 무시하고 입력 크기로 늘려 맞춘다(INTER_LINEAR). 여백 없음, RGB 0~1.</summary>
    public static DenseTensor<float> StretchedTensor(SKBitmap rgba, int size) =>
        TaskInference.UnitTensor(
            TaskInference.ResizeLinear(rgba.GetPixelSpan(), rgba.RowBytes, rgba.Width, rgba.Height, size, size), size, size);

    private static List<Detection> ReadYolo(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results, LetterBox box, double confidence, double iou)
    {
        var output = results.FirstOrDefault(r => r.Name == "output0")?.AsTensor<float>()
                     ?? results.First().AsTensor<float>();
        var dimensions = output.Dimensions;
        if (dimensions.Length != 3) return [];

        // [1, 4+nc, anchors] 가 보통이고, [1, anchors, 4+nc] 로 내보낸 모델도 있다 — 짧은 쪽이 채널 (VMS 와 같은 판별)
        var values = output.ToArray();
        if (dimensions[1] < dimensions[2])
            return DetectionPostProcess.Yolo(values, dimensions[1], dimensions[2], box, confidence, iou);

        int anchors = dimensions[1], channels = dimensions[2];
        var transposed = new float[values.Length];
        for (int a = 0; a < anchors; a++)
            for (int c = 0; c < channels; c++)
                transposed[c * anchors + a] = values[a * channels + c];
        return DetectionPostProcess.Yolo(transposed, channels, anchors, box, confidence, iou);
    }

    private static List<Detection> ReadDFine(
        IDisposableReadOnlyCollection<DisposableNamedOnnxValue> results,
        int width, int height, double confidence, bool hasSizesInput)
    {
        var byName = results.ToDictionary(r => r.Name);
        if (byName.ContainsKey("logits") && byName.ContainsKey("pred_boxes"))
            // 0건으로 조용히 끝내면 "모델이 아무것도 못 찾는다" 로 읽힌다 — 못 읽는다고 말한다
            throw new NotSupportedException("HF 원본 export(logits · pred_boxes) D-FINE 은 아직 읽지 못합니다. train_dfine.py 의 deploy export 를 쓰세요.");

        // 이름이 다른 deploy export 는 위치로 (labels, boxes, scores) — 런타임과 같은 규칙
        var ordered = results.ToList();
        var labelsValue = byName.GetValueOrDefault("labels") ?? (ordered.Count >= 3 ? ordered[0] : null);
        var boxesValue = byName.GetValueOrDefault("boxes") ?? (ordered.Count >= 3 ? ordered[1] : null);
        var scoresValue = byName.GetValueOrDefault("scores") ?? (ordered.Count >= 3 ? ordered[2] : null);
        if (labelsValue is null || boxesValue is null || scoresValue is null) return [];

        long[] labels = labelsValue.Value switch
        {
            Tensor<long> l => l.ToArray(),
            Tensor<int> i => i.ToArray().Select(v => (long)v).ToArray(),
            _ => [],
        };
        var boxes = boxesValue.AsTensor<float>().ToArray();
        var scores = scoresValue.AsTensor<float>().ToArray();
        int count = scores.Length;

        // 크기 입력이 없는 export 는 상자를 0~1 로 낼 수 있다 — 그때는 원본 크기로 나누지 않는다
        bool normalized = !hasSizesInput && boxes.Length > 0 && boxes.All(v => v <= 1.0001f);
        return DetectionPostProcess.DFine(labels, boxes, scores, count, width, height, confidence, normalizedBoxes: normalized);
    }
}
