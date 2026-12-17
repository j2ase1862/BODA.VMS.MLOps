using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>
/// PP-OCR 인식의 앞뒤 계산. 라인 런타임(VMS <c>PaddleOcrOnnxEngine</c>)과 같은 규약이어야 한다 —
/// 한 군데라도 다르면 돌려 보기에서는 읽혔는데 라인에서는 안 읽힌다.
/// </summary>
public class OcrRecognitionTests
{
    private static readonly string[] Abc1 = ["A", "B", "1"];

    /// <summary>시간축마다 한 칸에 확률을 몰아 준 출력 [T, C]</summary>
    private static float[] Output(int classes, params (int Index, float P)[] steps)
    {
        var data = new float[steps.Length * classes];
        for (int t = 0; t < steps.Length; t++) data[t * classes + steps[t].Index] = steps[t].P;
        return data;
    }

    [Fact]
    public void Decode_collapses_repeats_and_drops_blanks()
    {
        // 칸: 0 blank · 1 A · 2 B · 3 "1".  A A blank A B → "AAB" (blank 를 사이에 둔 같은 글자는 두 번이다)
        var line = OcrRecognition.Decode(Output(4, (1, 0.9f), (1, 0.8f), (0, 1f), (1, 0.7f), (2, 0.6f)), 5, 4, Abc1);

        line.Text.Should().Be("AAB");
        // 신뢰도는 낸 글자의 확률 평균 — 반복으로 접힌 칸(0.8)과 blank 는 세지 않는다
        line.Confidence.Should().BeApproximately((0.9 + 0.7 + 0.6) / 3, 1e-6);
    }

    [Fact]
    public void Decode_reads_the_extra_last_class_as_space()
    {
        // use_space_char 로 학습한 모델은 칸이 하나 더 있다: [blank, 사전…, 공백]. 버리면 "LOT 26" 이 "LOT26" 이 된다.
        var line = OcrRecognition.Decode(Output(5, (1, 1f), (4, 1f), (3, 1f)), 3, 5, Abc1);
        line.Text.Should().Be("A 1");

        // 칸 수가 사전 + 1 이면 공백 칸이 없는 모델이다 — 마지막 칸은 사전의 마지막 글자
        OcrRecognition.Decode(Output(4, (1, 1f), (3, 1f)), 2, 4, Abc1).Text.Should().Be("A1");
    }

    [Fact]
    public void Decode_of_nothing_is_empty_with_zero_confidence()
    {
        OcrRecognition.Decode(Output(4, (0, 1f), (0, 1f)), 2, 4, Abc1).Should().Be(new OcrLine("", 0));
        // 공백만 읽은 것도 못 읽은 것이다 (런타임이 Trim 한 뒤 빈 글자면 버린다)
        OcrRecognition.Decode(Output(5, (4, 0.9f)), 1, 5, Abc1).Should().Be(new OcrLine("", 0));
    }

    [Theory]
    [InlineData(480, 48, 480)]     // 그대로
    [InlineData(431, 60, 345)]     // 431·48/60 = 344.8 → 올림
    [InlineData(6, 60, 10)]        // 최소 10
    [InlineData(1000, 96, 500)]
    public void Target_width_keeps_the_aspect_ratio_rounding_up(int width, int height, int expected) =>
        OcrRecognition.TargetWidth(width, height).Should().Be(expected);

    [Theory]
    [InlineData(100, 151, true)]   // 세로가 1.5 배를 넘으면 세로쓰기
    [InlineData(100, 150, false)]
    [InlineData(300, 60, false)]
    public void Tall_crops_are_rotated(int width, int height, bool rotate) =>
        OcrRecognition.ShouldRotate(width, height).Should().Be(rotate);

    [Fact]
    public void Rotation_is_counter_clockwise_like_opencv()
    {
        // 2×3 (가로 2, 세로 3) 그림. 화소 값은 행·열 번호 — R = 행, G = 열
        const int w = 2, h = 3;
        var src = new byte[w * h * 4];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) { src[(y * w + x) * 4] = (byte)y; src[(y * w + x) * 4 + 1] = (byte)x; }

        var dst = OcrRecognition.Rotate90CounterClockwise(src, w, h);   // 결과는 가로 3, 세로 2

        // 반시계 90° — 원본의 오른쪽 위(행 0, 열 1)가 결과의 왼쪽 위로, 원본의 왼쪽 위(행 0, 열 0)가 왼쪽 아래로 온다
        (dst[0], dst[1]).Should().Be((0, 1));
        (dst[(1 * 3 + 0) * 4], dst[(1 * 3 + 0) * 4 + 1]).Should().Be((0, 0));
        // 원본의 오른쪽 아래(행 2, 열 1)는 결과의 오른쪽 위
        (dst[2 * 4], dst[2 * 4 + 1]).Should().Be((2, 1));
    }

    [Fact]
    public void Pixel_rect_rounds_like_the_export_crop_and_clips_to_the_image()
    {
        // 내보내기(ImageProcessor.Crop)와 같은 반올림 — 학습 때 본 크롭과 한 화소도 어긋나지 않게
        OcrRecognition.PixelRect(new NormBox(0.1, 0.1, 0.4, 0.2), 320, 240).Should().Be((32, 24, 128, 48));
        // 그림 밖으로 나간 부분은 잘라 낸다
        OcrRecognition.PixelRect(new NormBox(0.9, 0.9, 0.5, 0.5), 100, 100).Should().Be((90, 90, 10, 10));
        // 남는 것이 없으면 null
        OcrRecognition.PixelRect(new NormBox(1.0, 0.2, 0.3, 0.3), 100, 100).Should().BeNull();
    }

    [Fact]
    public void Crop_takes_exactly_the_rectangle()
    {
        const int w = 4, h = 3, stride = w * 4 + 8;   // 줄 끝에 여백이 있는 버퍼 (SKBitmap.RowBytes 가 폭×4 보다 클 수 있다)
        var src = new byte[stride * h];
        for (int y = 0; y < h; y++)
            for (int x = 0; x < w; x++) src[y * stride + x * 4] = (byte)(y * 10 + x);

        var crop = OcrRecognition.CropRgba(src, stride, (1, 1, 2, 2));

        new[] { crop[0], crop[4], crop[8], crop[12] }.Should().Equal(11, 12, 21, 22);
    }

    [Theory]
    [InlineData("AB123", "AB123", true)]
    [InlineData("AB123", " AB123 ", true)]    // 앞뒤 공백만 뗀다
    [InlineData("AB123", "ab123", false)]     // 대소문자는 가린다
    [InlineData("AB0123", "ABO123", false)]   // 0 과 O 는 다른 글자다 — 너그럽게 맞추면 정확도가 부풀려진다
    [InlineData("", "", true)]
    [InlineData("AB", null, false)]
    public void Matching_is_exact_apart_from_outer_whitespace(string recognized, string? expected, bool matches) =>
        OcrRecognition.Matches(recognized, expected).Should().Be(matches);

    [Fact]
    public void Character_dictionary_is_a_json_array()
    {
        OcrRecognition.ParseCharacters("""["A", "B", "1"]""").Should().Equal("A", "B", "1");
        OcrRecognition.ParseCharacters(null).Should().BeNull();
        OcrRecognition.ParseCharacters("[]").Should().BeNull();
        OcrRecognition.ParseCharacters("A,B,1").Should().BeNull("사전을 짐작해서 읽으면 글자가 통째로 어긋난다");
    }
}
