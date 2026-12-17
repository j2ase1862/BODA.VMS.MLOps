using BODA.VMS.MLOps.Core.Monitoring;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>라인 판정과 사람 판정 견주기 — 과검은 본 그대로, 미검은 "아직 모른다" 를 말할 줄 알아야 한다</summary>
public class LineAgreementTests
{
    private static IEnumerable<LinePhoto> Photos(int count, bool lineOk, bool? humanOk) => Enumerable.Repeat(new LinePhoto(lineOk, humanOk), count);

    [Fact]
    public void 과검은_라벨링한_NG_사진_가운데_사람이_보니_양품인_것이다()
    {
        var r = LineAgreement.Evaluate([.. Photos(6, false, false), .. Photos(2, false, true), .. Photos(12, false, null)]);

        (r.NgPhotos, r.NgLabeled, r.Overkill).Should().Be((20, 8, 2));
        r.OverkillRate.Should().Be(0.25);
        LineAgreement.DescribeOverkill(r).Should().Contain("라벨링한 NG 사진 8장 가운데 2장").And.Contain("라벨링하지 않은 NG 사진 12장");
    }

    [Fact]
    public void 라벨링한_것이_없으면_과검을_0_이라고_하지_않는다()
    {
        var r = LineAgreement.Evaluate(Photos(5, false, null));
        r.OverkillRate.Should().BeNull();
        LineAgreement.DescribeOverkill(r).Should().Contain("아직 라벨링하지 않았습니다");
    }

    [Fact]
    public void 양품_표본이_모자라면_미검은_아직_모른다()
    {
        // 29장에서 한 장도 안 나왔다 — "미검 없음" 이 아니다
        var r = LineAgreement.Evaluate(Photos(LineAgreement.MinOkSample - 1, true, true));

        r.Escape.Should().Be(EscapeKnowledge.Unknown);
        (r.EscapeRate, r.EscapeUpperBound).Should().Be((null, null));
        LineAgreement.DescribeEscape(r).Should().StartWith("아직 모릅니다").And.Contain("29장");

        // 표본에서 불량이 나왔어도 표본이 모자라면 비율을 말하지 않는다 (나온 사실은 Escaped 에 남는다)
        var seen = LineAgreement.Evaluate([.. Photos(9, true, true), new LinePhoto(true, false)]);
        (seen.Escape, seen.Escaped).Should().Be((EscapeKnowledge.Unknown, 1));
    }

    [Fact]
    public void 표본에서_한_장도_안_나와도_0_이_아니라_많아야_얼마로_말한다()
    {
        var r = LineAgreement.Evaluate(Photos(200, true, true));

        r.Escape.Should().Be(EscapeKnowledge.NoneSeen);
        r.EscapeRate.Should().Be(0);
        r.EscapeUpperBound.Should().BeApproximately(0.0188, 0.0005, "200장에서 0장이면 많아야 약 1.9%");
        LineAgreement.DescribeEscape(r).Should().Contain("그래도 0 은 아닙니다").And.Contain("많아야 1.9%");
    }

    [Fact]
    public void 표본에서_나오면_본_비율과_많아야_얼마를_함께_말한다()
    {
        var r = LineAgreement.Evaluate([.. Photos(97, true, true), .. Photos(3, true, false), .. Photos(50, true, null)]);

        (r.OkPhotos, r.OkLabeled, r.Escaped, r.Escape).Should().Be((150, 100, 3, EscapeKnowledge.Seen));
        r.EscapeRate.Should().Be(0.03);
        r.EscapeUpperBound.Should().BeApproximately(0.0845, 0.001);
        LineAgreement.DescribeEscape(r).Should().Contain("100장 가운데 3장");
    }

    [Theory]
    [InlineData(0, 30, 0.1135)]
    [InlineData(0, 100, 0.0370)]
    [InlineData(5, 100, 0.1118)]
    [InlineData(100, 100, 1.0)]
    public void 상한은_Wilson_구간의_95_퍼센트_상한이다(int k, int n, double expected) =>
        LineAgreement.UpperBound(k, n).Should().BeApproximately(expected, 0.0005);

    [Fact]
    public void 사진이_없으면_없다고_말한다()
    {
        var r = LineAgreement.Evaluate([]);
        LineAgreement.DescribeOverkill(r).Should().Contain("NG 사진이 없습니다");
        LineAgreement.DescribeEscape(r).Should().Contain("양품 표본이 올라오지 않았습니다");
    }
}
