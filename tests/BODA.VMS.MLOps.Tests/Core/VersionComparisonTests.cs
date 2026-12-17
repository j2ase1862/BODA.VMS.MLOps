using BODA.VMS.MLOps.Core.Evaluation;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>두 버전을 같은 시험 사진으로 견주기 — 점수 차이가 아니라 "무엇이 새로 틀렸는가"</summary>
public class VersionComparisonTests
{
    [Fact]
    public void 점수가_올라도_운영이_맞히던_것을_틀리면_따로_센다()
    {
        // 운영: 10개 중 7개 맞음. 후보: 8개 맞음 — 틀리던 3개를 고치고, 맞히던 2개를 틀렸다
        var baseline = Enumerable.Range(0, 10).Select(i => ($"img{i}", i < 7));
        var candidate = Enumerable.Range(0, 10).Select(i => ($"img{i}", i is >= 2 and < 10));

        var result = VersionComparison.Compare(candidate, baseline);

        result.Compared.Should().Be(10);
        result.Regressed.Should().Equal("img0", "img1");
        result.Fixed.Should().Equal("img7", "img8", "img9");
        (result.BothWrong, result.BothRight).Should().Be((0, 5));
    }

    [Fact]
    public void 둘_다_틀린_것은_새로_생긴_문제가_아니다()
    {
        var result = VersionComparison.Compare([("a", false), ("b", true)], [("a", false), ("b", true)]);
        (result.Regressed.Count, result.Fixed.Count, result.BothWrong, result.BothRight).Should().Be((0, 0, 1, 1));
    }

    [Fact]
    public void 한쪽에만_있는_것은_견주지_않는다()
    {
        var result = VersionComparison.Compare([("a", false), ("only-mine", false)], [("a", true), ("only-theirs", true)]);
        result.Compared.Should().Be(1);
        result.Regressed.Should().Equal("a");
    }
}
