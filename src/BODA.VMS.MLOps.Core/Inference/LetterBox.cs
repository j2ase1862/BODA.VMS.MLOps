namespace BODA.VMS.MLOps.Core.Inference;

/// <summary>
/// 검출 모델 입력 전처리의 좌표 규약 — 비율을 지키며 줄이고 남는 자리를 회색으로 채운다.
///
/// <para>
/// 늘려서 정사각형에 맞추면 물체가 찌그러져 학습 때와 다른 그림이 되고, 좌표를 되돌릴 때도
/// 가로세로 배율이 달라 계산이 지저분해진다. 그래서 한 배율로 줄이고 남는 자리를 채운다.
/// Ultralytics 가 쓰는 방식과 같다.
/// </para>
/// <para>
/// 여기서 하는 일은 배율과 여백을 정하고, 모델이 돌려준 좌표를 원본으로 되돌리는 것뿐이다.
/// 실제 픽셀을 옮기는 일은 이미지 라이브러리를 가진 쪽(서버)이 한다.
/// </para>
/// </summary>
public readonly record struct LetterBox
{
    private LetterBox(int width, int height, int inputSize, int scaledWidth, int scaledHeight, int padX, int padY, float scale)
    {
        Width = width;
        Height = height;
        InputSize = inputSize;
        ScaledWidth = scaledWidth;
        ScaledHeight = scaledHeight;
        PadX = padX;
        PadY = padY;
        Scale = scale;
    }

    /// <summary>원본 크기</summary>
    public int Width { get; }
    public int Height { get; }

    /// <summary>모델이 받는 정사각형 한 변</summary>
    public int InputSize { get; }

    /// <summary>줄인 뒤의 크기</summary>
    public int ScaledWidth { get; }
    public int ScaledHeight { get; }

    /// <summary>왼쪽·위 여백 (가운데 정렬)</summary>
    public int PadX { get; }
    public int PadY { get; }

    /// <summary>원본 → 입력 배율 (float — VMS 와 같은 정밀도)</summary>
    public float Scale { get; }

    public static LetterBox For(int width, int height, int inputSize)
    {
        if (width <= 0 || height <= 0) throw new ArgumentOutOfRangeException(nameof(width), "이미지 크기는 1 이상이어야 합니다.");
        if (inputSize <= 0) throw new ArgumentOutOfRangeException(nameof(inputSize), "입력 크기는 1 이상이어야 합니다.");

        // 라인 런타임(VMS YoloOnnxEngine)과 같은 식 — float 배율, 줄인 크기는 버림.
        // 반올림으로 하면 줄인 크기가 1 px 달라지는 사진이 있고, 그러면 입력 전체가 다른 그림이 된다.
        float scale = Math.Min((float)inputSize / width, (float)inputSize / height);
        int scaledWidth = Math.Max(1, (int)(width * scale));
        int scaledHeight = Math.Max(1, (int)(height * scale));
        int padX = (inputSize - scaledWidth) / 2;
        int padY = (inputSize - scaledHeight) / 2;
        return new LetterBox(width, height, inputSize, scaledWidth, scaledHeight, padX, padY, scale);
    }

    /// <summary>
    /// 모델 입력 좌표(0~inputSize)를 원본 기준 0~1 정규화로 되돌린다.
    /// 여백을 빼고 배율로 나눈 뒤 원본 크기로 나누는 순서다 — VMS 와 같이 float 로 셈한다
    /// (VMS 는 여기서 정수 픽셀로 버리지만, 정규화 좌표는 그 전 값을 그대로 둔다).
    /// </summary>
    public (double X, double Y) ToNormalized(double inputX, double inputY)
    {
        double x = ((float)inputX - PadX) / Scale / (double)Width;
        double y = ((float)inputY - PadY) / Scale / (double)Height;
        return (Math.Clamp(x, 0, 1), Math.Clamp(y, 0, 1));
    }

    /// <summary>
    /// YOLO 출력(입력 좌표계 cx·cy·w·h)을 원본 기준 정규화 사각형으로 — VMS <c>YoloOnnxEngine</c> 과 같은 식이다:
    /// float 로 여백을 빼고 배율로 나눈 뒤 정수 픽셀로 버리고 그림 안으로 자른다. NMS 도 이 상자로 하므로
    /// 픽셀까지 같아야 겹침 판정이 같아진다 (가장자리에 붙은 얇은 상자에서 달랐다).
    /// </summary>
    public Labeling.NormBox CenterBoxToNormalized(float cx, float cy, float w, float h)
    {
        int x1 = Math.Clamp((int)((cx - w / 2 - PadX) / Scale), 0, Width);
        int y1 = Math.Clamp((int)((cy - h / 2 - PadY) / Scale), 0, Height);
        int x2 = Math.Clamp((int)((cx + w / 2 - PadX) / Scale), 0, Width);
        int y2 = Math.Clamp((int)((cy + h / 2 - PadY) / Scale), 0, Height);
        return new Labeling.NormBox((double)x1 / Width, (double)y1 / Height, (double)(x2 - x1) / Width, (double)(y2 - y1) / Height);
    }

    /// <summary>모델 입력 좌표의 사각형(x1,y1,x2,y2)을 원본 기준 정규화 사각형으로.</summary>
    public Labeling.NormBox BoxToNormalized(double x1, double y1, double x2, double y2)
    {
        var (left, top) = ToNormalized(Math.Min(x1, x2), Math.Min(y1, y2));
        var (right, bottom) = ToNormalized(Math.Max(x1, x2), Math.Max(y1, y2));
        return new Labeling.NormBox(left, top, right - left, bottom - top);
    }
}
