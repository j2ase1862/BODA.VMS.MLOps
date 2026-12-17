using BODA.VMS.MLOps.Contracts;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Server.Data.Entities;
using BODA.VMS.MLOps.Server.Storage;
using Microsoft.ML.OnnxRuntime;
using Microsoft.ML.OnnxRuntime.Tensors;
using SkiaSharp;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 검출이 아닌 모델(분류 · 이상탐지 · RF-DETR 인스턴스 분할)을 사진 한 장에 돌린다 — 모델 돌려 보기용.
/// 세션은 <see cref="DetectionInference.Open"/> 이 연다 (같은 오류 처리).
///
/// <para><b>전처리는 셋 다 같고, 라인 런타임(VMS)의 것과 같아야 한다</b>: 비율을 무시하고 늘려 맞춘 리사이즈 +
/// RGB + ImageNet 정규화(VMS <c>OnnxModelBase.PreprocessImageNet</c>, 학습 스크립트의 transform 도 같다).
/// 리사이즈는 OpenCV <c>INTER_LINEAR</c> 를 비트까지 같게 옮겼다(<see cref="ResizeLinear"/>) — SkiaSharp 의 축소(밉맵)는 물론,
/// 반올림이 한 단계만 달라도 분할 점수가 눈에 띄게 움직인다.</para>
/// <para>후처리는 <see cref="TaskPostProcess"/> (순수 계산).</para>
/// </summary>
public sealed class TaskInference(IArtifactStorage storage)
{
    /// <summary>try 가 지원하는 형식. YOLO-seg 는 확인할 실제 모델이 없어 아직 거절한다.</summary>
    public static bool Supports(ModelFormat format) =>
        format is ModelFormat.Classifier or ModelFormat.Anomaly or ModelFormat.RfdetrSeg or ModelFormat.PpOcr;

    /// <summary>
    /// PP-OCR 인식 모델이 읽을 문자 사전 — 모델 metadata <c>character</c>. 사전이 없거나 인식 모델이 아니면 이유를 말하며 거절한다:
    /// 다른 사전으로 읽으면 글자가 통째로 어긋난 결과가 "그럴듯하게" 나온다.
    /// </summary>
    public static string[] OcrCharactersOf(InferenceSession session)
    {
        var meta = session.ModelMetadata.CustomMetadataMap;
        if (meta.TryGetValue("ppocr_task", out var task) && !string.Equals(task?.Trim(), "rec", StringComparison.OrdinalIgnoreCase))
            throw ApiException.BadRequest(ErrorCodes.Validation,
                $"PP-OCR 인식(rec) 모델만 돌려 볼 수 있습니다 — 이 모델은 ppocr_task={task} 입니다.");
        meta.TryGetValue("character", out var raw);
        return OcrRecognition.ParseCharacters(raw)
               ?? throw ApiException.BadRequest(ErrorCodes.Validation,
                   "이 모델에는 문자 사전(metadata 'character')이 없어 돌려 볼 수 없습니다. 이 플랫폼에서 학습한 PP-OCR 인식 모델은 사전을 모델 안에 새깁니다.");
    }

    /// <summary>
    /// 글자 줄 하나를 읽는다 — 라인 런타임(VMS <c>PaddleOcrOnnxEngine.RecognizeText</c>)과 같은 순서:
    /// 상자를 자르고(없으면 사진 전체), 세로로 길면 반시계 90°, 높이 48 로 OpenCV INTER_LINEAR 리사이즈,
    /// RGB <c>(x/255 − 0.5)/0.5</c>, 출력 <c>[1,T,C]</c> 를 CTC 로 읽는다. 자를 것이 남지 않으면 null.
    /// </summary>
    public OcrLine? RecognizeLine(InferenceSession session, SKBitmap rgba, NormBox? box, IReadOnlyList<string> characters)
    {
        var whole = (X: 0, Y: 0, Width: rgba.Width, Height: rgba.Height);
        var rect = box is { } b ? OcrRecognition.PixelRect(b, rgba.Width, rgba.Height) : whole;
        if (rect is not { } r || r.Width < 2 || r.Height < 2) return null;

        var crop = OcrRecognition.CropRgba(rgba.GetPixelSpan(), rgba.RowBytes, r);
        int width = r.Width, height = r.Height;
        if (OcrRecognition.ShouldRotate(width, height))
        {
            crop = OcrRecognition.Rotate90CounterClockwise(crop, width, height);
            (width, height) = (height, width);
        }

        int targetWidth = OcrRecognition.TargetWidth(width, height);
        var rgb = ResizeLinear(crop, width * 4, width, height, targetWidth, OcrRecognition.Height);
        var input = session.InputMetadata.Keys.First();
        using var outputs = session.Run([NamedOnnxValue.CreateFromTensor(input,
            Tensor(rgb, targetWidth, OcrRecognition.Height, OcrMean, OcrStd))]);
        var output = outputs.First().AsTensor<float>();
        var dims = output.Dimensions;
        if (dims.Length != 3)
            throw new NotSupportedException($"PP-OCR 인식 출력 모양이 규약과 다릅니다 — [1,T,C] 여야 하는데 [{string.Join("x", dims.ToArray())}] 입니다.");
        return OcrRecognition.Decode(output.ToArray(), dims[1], dims[2], characters);
    }

    private static readonly float[] OcrMean = [0.5f, 0.5f, 0.5f];
    private static readonly float[] OcrStd = [0.5f, 0.5f, 0.5f];

    /// <summary>
    /// 모델이 받는 변의 길이. 그래프 입력이 고정 크기면 그 값(RF-DETR 은 모델마다 배수가 달라 그래프가 정답이다 —
    /// VMS 도 그래프를 먼저 본다), 아니면 등록할 때 읽은 크기, 그것도 없으면 형식별 기본값.
    /// </summary>
    public static (int Width, int Height) InputSizeOf(InferenceSession session, ModelVersion version)
    {
        var dims = session.InputMetadata.Values.FirstOrDefault(m => m.Dimensions.Length == 4)?.Dimensions;
        if (dims is { Length: 4 } && dims[2] > 0 && dims[3] > 0)
            return version.Format == ModelFormat.RfdetrSeg
                ? (Math.Min(dims[2], dims[3]), Math.Min(dims[2], dims[3]))   // 정사각으로만 넣는다 (VMS 와 같다)
                : (dims[3], dims[2]);
        int size = version.InputSize is > 0 ? version.InputSize.Value
            : version.Format == ModelFormat.RfdetrSeg ? 560 : 224;
        return (size, size);
    }

    /// <summary>사진을 RGBA 로 풀어 온다 (회색조 PNG 도 RGB 로 펼쳐진다 — OpenCV imread 기본값과 같다)</summary>
    public async Task<SKBitmap> DecodeAsync(Image image, CancellationToken ct)
    {
        await using var stream = storage.OpenRead(image.StorageKey);
        using var memory = new MemoryStream();
        await stream.CopyToAsync(memory, ct);
        memory.Position = 0;
        return DecodeRgba(memory);
    }

    /// <summary>검출 추론(<see cref="DetectionInference"/>)도 같은 디코딩을 쓴다</summary>
    public static SKBitmap DecodeRgba(Stream memory)
    {
        // 알파를 미리 곱하지 않은 RGBA 로 바로 푼다 — OpenCV 는 알파를 버리고 색 값을 그대로 쓴다
        using var codec = SKCodec.Create(memory)
            ?? throw new ImageProcessor.UnsupportedImageException("이미지를 디코딩하지 못했습니다.");
        var info = new SKImageInfo(codec.Info.Width, codec.Info.Height, SKColorType.Rgba8888, SKAlphaType.Unpremul);
        var rgba = new SKBitmap(info);
        var decoded = codec.GetPixels(info, rgba.GetPixels());
        if (decoded is not (SKCodecResult.Success or SKCodecResult.IncompleteInput))
        {
            rgba.Dispose();
            throw new ImageProcessor.UnsupportedImageException($"이미지를 디코딩하지 못했습니다 ({decoded}).");
        }
        return rgba;
    }

    public List<ClassScore> Classify(InferenceSession session, SKBitmap bitmap, (int Width, int Height) size)
    {
        using var outputs = Run(session, bitmap, size);
        var output = outputs.First().AsTensor<float>();
        // [1,C] 또는 [C] — 둘 다 값의 순서는 클래스 순서다
        return TaskPostProcess.Classify(output.ToArray());
    }

    public AnomalyOutput Anomaly(InferenceSession session, SKBitmap bitmap, (int Width, int Height) size)
    {
        using var outputs = Run(session, bitmap, size);
        return TaskPostProcess.Anomaly(outputs
            .Select(o => new TaskPostProcess.Output(o.Name, o.AsTensor<float>().Dimensions.ToArray(), o.AsTensor<float>().ToArray()))
            .ToList());
    }

    public List<SegInstance> RfdetrSeg(InferenceSession session, SKBitmap bitmap, (int Width, int Height) size, double confidence)
    {
        using var outputs = Run(session, bitmap, size);
        var byName = outputs.ToDictionary(o => o.Name);
        if (!byName.TryGetValue("dets", out var detsValue) || !byName.TryGetValue("labels", out var labelsValue)
            || !byName.TryGetValue("masks", out var masksValue))
            // 이름이 없으면 규약이 아니다. 자리로 짐작하면 엉뚱한 텐서를 마스크로 읽는다 (VMS 와 같다)
            throw new NotSupportedException("RF-DETR 분할 규약이 아닙니다 — dets · labels · masks 출력이 필요합니다.");

        var dets = detsValue.AsTensor<float>();
        var labels = labelsValue.AsTensor<float>();
        var masks = masksValue.AsTensor<float>();
        var dd = dets.Dimensions; var dl = labels.Dimensions; var dm = masks.Dimensions;
        if (dd.Length != 3 || dl.Length != 3 || dm.Length != 4 || dd[2] != 4 || dl[1] != dd[1] || dm[1] != dd[1])
            throw new NotSupportedException(
                $"RF-DETR 분할 출력 모양이 규약과 다릅니다 — dets[{string.Join("x", dd.ToArray())}] · labels[{string.Join("x", dl.ToArray())}] · masks[{string.Join("x", dm.ToArray())}].");

        int classes = dl[2];
        int background = BackgroundClassId(session) ?? classes - 1;   // 기본은 마지막 열 (rf-detr 의 배경 칸)
        return TaskPostProcess.RfdetrSeg(dets.ToArray(), labels.ToArray(), masks.ToArray(),
            dd[1], classes, dm[2], dm[3], background, bitmap.Width, bitmap.Height, confidence);
    }

    private static int? BackgroundClassId(InferenceSession session) =>
        session.ModelMetadata.CustomMetadataMap.TryGetValue("background_class_id", out var raw)
        && int.TryParse(raw?.Trim(), out var id) ? id : null;

    private static IDisposableReadOnlyCollection<DisposableNamedOnnxValue> Run(
        InferenceSession session, SKBitmap bitmap, (int Width, int Height) size)
    {
        var input = session.InputMetadata.Keys.First();
        return session.Run([NamedOnnxValue.CreateFromTensor(input, ImageNetTensor(bitmap, size.Width, size.Height))]);
    }

    private static readonly float[] Mean = [0.485f, 0.456f, 0.406f];
    private static readonly float[] Std = [0.229f, 0.224f, 0.225f];

    /// <summary>늘려 맞춘 리사이즈(OpenCV INTER_LINEAR) → RGB → (값/255 − 평균)/표준편차, [1,3,H,W]</summary>
    public static DenseTensor<float> ImageNetTensor(SKBitmap rgba, int width, int height) =>
        Tensor(ResizeLinear(rgba.GetPixelSpan(), rgba.RowBytes, rgba.Width, rgba.Height, width, height), width, height, Mean, Std);

    private static readonly float[] NoMean = [0f, 0f, 0f];
    private static readonly float[] NoStd = [1f, 1f, 1f];

    /// <summary>RGB 바이트 → [1,3,H,W] 값/255 (VMS <c>PreprocessImageSimple</c> — 검출 모델)</summary>
    public static DenseTensor<float> UnitTensor(byte[] rgb, int width, int height) => Tensor(rgb, width, height, NoMean, NoStd);

    /// <summary>
    /// RGB 바이트(행 우선) → [1,3,H,W]. VMS <c>OnnxModelBase.PreprocessImage</c> 와 같은 셈 순서 —
    /// 값 · 1/(255·표준편차) − 평균/표준편차 (float 반올림까지 같게. 값/255 와는 마지막 자리가 다를 수 있다).
    /// </summary>
    public static DenseTensor<float> Tensor(byte[] rgb, int width, int height, float[] mean, float[] std)
    {
        var tensor = new DenseTensor<float>([1, 3, height, width]);
        var buffer = tensor.Buffer.Span;
        int plane = width * height;
        Span<float> scale = stackalloc float[3];
        Span<float> offset = stackalloc float[3];
        for (int c = 0; c < 3; c++) { scale[c] = 1f / (255f * std[c]); offset[c] = mean[c] / std[c]; }
        for (int i = 0; i < plane; i++)
            for (int c = 0; c < 3; c++)
                buffer[c * plane + i] = rgb[i * 3 + c] * scale[c] - offset[c];
        return tensor;
    }

    /// <summary>
    /// OpenCV <c>resize(INTER_LINEAR)</c> 의 8비트 경로를 비트까지 같게 옮긴 것 (opencv-python 5.0 과 GS 사진 · 여러 크기에서 0 차이).
    /// 결과는 RGB 3채널 바이트(행 우선).
    /// <para>한 단계 차이도 무시하면 안 된다 — RF-DETR 분할은 입력 픽셀 9% 가 1 씩 다를 때 점수가 0.92 → 0.88 로 움직였다.
    /// 같게 맞춘 것 셋: ① 계수는 float 로 셈하고 두 계수를 각각 반올림(11비트, 합이 2048 이 아닐 수 있다),
    /// ② 가로는 정수 그대로 더한 뒤, ③ 세로는 SIMD 경로의 식 — 각 행을 4비트 줄여 16비트 곱의 윗자리를 더하고
    /// 2비트 반올림 — 을 행 끝까지 쓴다 (정수 식 <c>(b0·S0 + b1·S1 + 2²¹) ≫ 22</c> 와는 1 씩 다르다).</para>
    /// </summary>
    public static byte[] ResizeLinear(ReadOnlySpan<byte> rgba, int stride, int srcW, int srcH, int dstW, int dstH)
    {
        var xs = new (int X0, int X1, int A0, int A1)[dstW];
        for (int x = 0; x < dstW; x++)
        {
            var (s, f) = Position(x, (double)srcW / dstW);
            if (s < 0) { s = 0; f = 0; }
            if (s >= srcW - 1) { s = srcW - 1; f = 0; }
            xs[x] = (s, Math.Min(s + 1, srcW - 1), Coefficient(1f - f), Coefficient(f));
        }

        var output = new byte[dstW * dstH * 3];
        var row0 = new int[dstW * 3];
        var row1 = new int[dstW * 3];
        for (int y = 0; y < dstH; y++)
        {
            // 세로 계수는 자르지 않고, 읽을 행만 그림 안으로 붙인다 (OpenCV 와 같다)
            var (s, f) = Position(y, (double)srcH / dstH);
            int b0 = Coefficient(1f - f), b1 = Coefficient(f);
            Horizontal(rgba, stride * Math.Clamp(s, 0, srcH - 1), xs, row0);
            Horizontal(rgba, stride * Math.Clamp(s + 1, 0, srcH - 1), xs, row1);
            int start = y * dstW * 3;
            for (int i = 0; i < row0.Length; i++)
            {
                int v = (((row0[i] >> 4) * b0) >> 16) + (((row1[i] >> 4) * b1) >> 16);
                output[start + i] = (byte)Math.Clamp((v + 2) >> 2, 0, 255);
            }
        }
        return output;

        static (int Index, float Fraction) Position(int d, double scale)
        {
            float f = (float)((d + 0.5) * scale - 0.5);
            int s = (int)MathF.Floor(f);
            return (s, f - s);
        }

        // saturate_cast<short>(v · 2048) — 짝수 쪽 반올림
        static int Coefficient(float v) => (int)MathF.Round(v * 2048f, MidpointRounding.ToEven);

        static void Horizontal(ReadOnlySpan<byte> src, int rowStart, (int X0, int X1, int A0, int A1)[] xs, int[] row)
        {
            for (int x = 0; x < xs.Length; x++)
            {
                var (x0, x1, a0, a1) = xs[x];
                int p0 = rowStart + x0 * 4, p1 = rowStart + x1 * 4;
                for (int c = 0; c < 3; c++)
                    row[x * 3 + c] = src[p0 + c] * a0 + src[p1 + c] * a1;
            }
        }
    }

    /// <summary>이상 맵(0~1) → JET 색 PNG. 화면이 반투명으로 사진 위에 겹친다 (VMS 오버레이와 같은 색표).</summary>
    public static byte[] HeatmapPng(float[] map, int width, int height)
    {
        var span = new byte[width * height * 4];
        for (int i = 0; i < map.Length; i++)
        {
            double v = map[i];
            span[i * 4] = Channel(1.5 - Math.Abs(4 * v - 3));
            span[i * 4 + 1] = Channel(1.5 - Math.Abs(4 * v - 2));
            span[i * 4 + 2] = Channel(1.5 - Math.Abs(4 * v - 1));
            span[i * 4 + 3] = 255;
        }
        return Encode(span, width, height);

        static byte Channel(double v) => (byte)Math.Round(Math.Clamp(v, 0, 1) * 255);
    }

    /// <summary>이진 마스크 → 흰색 + 알파 PNG. 화면이 클래스 색으로 칠한다 (CSS mask).</summary>
    public static byte[] MaskPng(bool[] mask, int width, int height)
    {
        var span = new byte[width * height * 4];
        for (int i = 0; i < mask.Length; i++)
        {
            span[i * 4] = span[i * 4 + 1] = span[i * 4 + 2] = 255;
            span[i * 4 + 3] = mask[i] ? (byte)255 : (byte)0;
        }
        return Encode(span, width, height);
    }

    private static byte[] Encode(byte[] rgba, int width, int height)
    {
        using var bitmap = new SKBitmap(new SKImageInfo(width, height, SKColorType.Rgba8888, SKAlphaType.Unpremul));
        System.Runtime.InteropServices.Marshal.Copy(rgba, 0, bitmap.GetPixels(), rgba.Length);
        using var image = SKImage.FromBitmap(bitmap);
        using var data = image.Encode(SKEncodedImageFormat.Png, 100);
        return data.ToArray();
    }
}
