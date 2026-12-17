using System.Text.Json;
using BODA.VMS.MLOps.Core.Labeling;

namespace BODA.VMS.MLOps.Core.Inference;

/// <summary>인식한 글자 한 줄. <see cref="Confidence"/> 는 0~1 — 낸 글자들의 확률 평균이다.</summary>
public readonly record struct OcrLine(string Text, double Confidence);

/// <summary>
/// PP-OCR 인식(rec) 모델의 앞뒤 계산 — 라인 런타임(VMS <c>PaddleOcrOnnxEngine.RecognizeText</c>)과 같은 규약.
///
/// <para>
/// 줄 하나를 높이 48 로 줄여(가로는 비율대로) <c>(x/255 − 0.5)/0.5</c> 로 넣고, 출력 <c>[1,T,C]</c>(이미 확률)를
/// CTC 탐욕 디코딩으로 읽는다. 칸 0 은 blank, 1..N 은 모델에 새겨진 문자 사전(<c>character</c>), 칸이 하나 더 있으면
/// 그 마지막 칸이 공백이다(<c>use_space_char</c>).
/// </para>
/// <para>
/// 여기는 순수 계산만 둔다 (HTTP·파일·ONNX 세션 없음). 세션을 돌리는 쪽은 서버의 <c>TaskInference</c> 다.
/// 런타임과 한 군데라도 다르면 "돌려 보기에서는 읽혔는데 라인에서는 안 읽힌다" 가 되므로, 고칠 때는 VMS 쪽을 먼저 본다.
/// </para>
/// </summary>
public static class OcrRecognition
{
    /// <summary>인식 모델이 받는 줄 높이 (VMS <c>RecImageHeight</c>)</summary>
    public const int Height = 48;

    /// <summary>세로가 가로의 1.5 배를 넘으면 세로쓰기로 보고 반시계로 90° 돌려 읽는다 (VMS 와 같다)</summary>
    public static bool ShouldRotate(int width, int height) => height > width * 1.5f;

    /// <summary>높이 48 로 줄였을 때의 가로 — 비율 유지, 올림, 최소 10. float 로 셈하는 것까지 VMS 와 같다.</summary>
    public static int TargetWidth(int width, int height) =>
        Math.Max((int)Math.Ceiling((float)width * Height / height), 10);

    /// <summary>
    /// 모델 metadata <c>character</c> — 출력 칸 1..N 의 글자를 담은 JSON 문자열 배열 (<c>train_ppocr.py</c> 가 새긴다).
    /// 없거나 읽지 못하면 null. 사전 없이 읽으면 글자가 통째로 어긋나므로 호출 측은 여기서 멈춰야 한다.
    /// </summary>
    public static string[]? ParseCharacters(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        try
        {
            var parsed = JsonSerializer.Deserialize<string[]>(raw);
            return parsed is { Length: > 0 } ? parsed : null;
        }
        catch (JsonException) { return null; }
    }

    /// <summary>
    /// CTC 탐욕 디코딩. <paramref name="probabilities"/> 는 <c>[T, C]</c> 를 행 우선으로 편 것 (PP-OCR ONNX 는 softmax 가 들어 있어 이미 확률이다).
    /// 연속으로 같은 칸은 하나로, blank(0) 는 버린다. 신뢰도는 낸 글자들의 확률 평균 — 아무것도 못 읽으면 빈 글자에 0.
    /// </summary>
    public static OcrLine Decode(ReadOnlySpan<float> probabilities, int steps, int classes, IReadOnlyList<string> characters)
    {
        // 칸: 0 = blank, 1..N = 사전, (있다면) N+1 = 공백
        int spaceIndex = classes == characters.Count + 2 ? characters.Count + 1 : -1;
        var text = new System.Text.StringBuilder();
        double sum = 0;
        int emitted = 0, last = 0;

        for (int t = 0; t < steps; t++)
        {
            var row = probabilities.Slice(t * classes, classes);
            int best = 0;
            float bestValue = float.MinValue;
            for (int c = 0; c < classes; c++)
                if (row[c] > bestValue) { bestValue = row[c]; best = c; }

            if (best != 0 && best != last)
            {
                string? glyph = best <= characters.Count ? characters[best - 1] : best == spaceIndex ? " " : null;
                if (glyph is not null)
                {
                    text.Append(glyph);
                    sum += Math.Clamp(bestValue, 0f, 1f);
                    emitted++;
                }
            }
            last = best;
        }

        // 런타임은 읽은 글자를 Trim 해서 낸다 — 공백만 읽었으면 못 읽은 것이다
        var trimmed = text.ToString().Trim();
        return trimmed.Length == 0 ? new OcrLine("", 0) : new OcrLine(trimmed, sum / emitted);
    }

    /// <summary>
    /// 정규화 상자를 화소 사각형으로. 내보내기가 학습 크롭을 자르는 규칙과 같아야 한다 —
    /// 반올림이 다르면 학습 때 본 크롭과 돌려 볼 때의 크롭이 한 화소씩 어긋난다. 그림 밖으로 나간 부분은 잘라 내고, 남는 것이 없으면 null.
    /// </summary>
    public static (int X, int Y, int Width, int Height)? PixelRect(NormBox box, int imageWidth, int imageHeight)
    {
        int x = (int)Math.Round(box.X * imageWidth);
        int y = (int)Math.Round(box.Y * imageHeight);
        int w = Math.Max(1, (int)Math.Round(box.Width * imageWidth));
        int h = Math.Max(1, (int)Math.Round(box.Height * imageHeight));
        int right = Math.Min(x + w, imageWidth), bottom = Math.Min(y + h, imageHeight);
        x = Math.Max(x, 0);
        y = Math.Max(y, 0);
        return right - x <= 0 || bottom - y <= 0 ? null : (x, y, right - x, bottom - y);
    }

    /// <summary>RGBA 그림에서 사각형을 잘라 빈틈 없는 RGBA 버퍼로 (행 우선, 화소당 4바이트)</summary>
    public static byte[] CropRgba(ReadOnlySpan<byte> rgba, int stride, (int X, int Y, int Width, int Height) rect)
    {
        var result = new byte[rect.Width * rect.Height * 4];
        for (int row = 0; row < rect.Height; row++)
            rgba.Slice((rect.Y + row) * stride + rect.X * 4, rect.Width * 4).CopyTo(result.AsSpan(row * rect.Width * 4));
        return result;
    }

    /// <summary>
    /// 반시계로 90° (OpenCV <c>ROTATE_90_COUNTERCLOCKWISE</c>) — 오른쪽 위 모서리가 왼쪽 위로 온다.
    /// 결과는 가로 <paramref name="height"/> · 세로 <paramref name="width"/>.
    /// </summary>
    public static byte[] Rotate90CounterClockwise(ReadOnlySpan<byte> rgba, int width, int height)
    {
        var result = new byte[width * height * 4];
        for (int y = 0; y < width; y++)          // 결과의 행
            for (int x = 0; x < height; x++)     // 결과의 열
                rgba.Slice((x * width + (width - 1 - y)) * 4, 4).CopyTo(result.AsSpan((y * height + x) * 4));
        return result;
    }

    /// <summary>
    /// 라벨과 견줄 때의 글자 — 앞뒤 공백만 뗀다. 대소문자·가운데 공백은 그대로 둔다:
    /// 각인의 <c>O</c> 와 <c>0</c> 처럼 한 글자 차이가 곧 불량이라, 너그럽게 맞춰 주면 정확도가 부풀려진다.
    /// </summary>
    public static bool Matches(string recognized, string? expected) =>
        expected is not null && string.Equals(recognized.Trim(), expected.Trim(), StringComparison.Ordinal);
}
