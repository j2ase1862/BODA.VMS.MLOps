using BODA.VMS.MLOps.Core.Evaluation;
using BODA.VMS.MLOps.Core.Labeling;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>검출 채점 — 무엇을 놓친 것으로, 무엇을 헛검출로 세는가</summary>
public class DetectionMetricsTests
{
    private static readonly string[] Classes = ["T", "Y"];
    private static EvalBox T(double x, double y, double score = 1, string cls = "T") => new(cls, new NormBox(x, y, 0.2, 0.2), score);
    private static EvalImage Image(EvalBox[] truth, EvalBox[] found) => new(Guid.NewGuid(), truth, found);

    [Fact]
    public void 같은_클래스이고_절반_넘게_겹쳐야_짝이다()
    {
        var report = DetectionMetrics.Build(Classes, [Image(
            [T(0.1, 0.1), T(0.6, 0.1), T(0.1, 0.6)],
            [T(0.11, 0.1, 0.9),               // 거의 같은 자리 — 짝
             T(0.6, 0.1, 0.9, cls: "Y"),      // 자리는 맞는데 클래스가 틀렸다 — 정답은 놓침, 상자는 헛검출
             T(0.25, 0.6, 0.9)])],            // 조금 겹친다 (IoU 0.14) — 짝이 아니다
            confidence: 0.5);

        (report.Truth, report.Found, report.Matched, report.Missed, report.False).Should().Be((3, 3, 1, 2, 2));
        report.Recall.Should().BeApproximately(1 / 3d, 1e-9);
        report.Precision.Should().BeApproximately(1 / 3d, 1e-9);
        var t = report.PerClass.Single(c => c.Name == "T");
        (t.Truth, t.Found, t.Matched, t.Missed, t.False).Should().Be((3, 2, 1, 2, 1));
        var y = report.PerClass.Single(c => c.Name == "Y");
        (y.Truth, y.Found, y.False).Should().Be((0, 1, 1));
        y.Recall.Should().BeNull("Y 정답이 없다");
        y.AveragePrecision.Should().BeNull();
        report.Images.Single().TruthMatched.Should().Equal(true, false, false);
        report.Images.Single().FoundMatched.Should().Equal(true, false, false);
        report.MeanIou.Should().BeGreaterThan(0.85);
    }

    [Fact]
    public void 같은_물체에_상자_둘을_내면_하나는_헛검출이다()
    {
        var report = DetectionMetrics.Build(Classes, [Image([T(0.1, 0.1)], [T(0.1, 0.1, 0.9), T(0.12, 0.1, 0.8)])], confidence: 0.5);

        (report.Matched, report.Missed, report.False).Should().Be((1, 0, 1));
        report.Images.Single().FoundMatched.Should().Equal(true, false);   // 점수 높은 쪽이 짝
    }

    [Fact]
    public void 문턱_아래_상자는_없는_것이다_놓침과_헛검출이_문턱에_따라_달라진다()
    {
        var image = Image([T(0.1, 0.1), T(0.6, 0.6)], [T(0.1, 0.1, 0.9), T(0.6, 0.6, 0.3), T(0.4, 0.1, 0.2)]);

        var strict = DetectionMetrics.Build(Classes, [image], confidence: 0.5);
        (strict.Missed, strict.False).Should().Be((1, 0), "0.3 짜리 상자를 버려 물체 하나를 놓쳤다");
        strict.Images.Single().FoundMatched.Should().Equal(true, null, null);

        var loose = DetectionMetrics.Build(Classes, [image], confidence: 0.1);
        (loose.Missed, loose.False).Should().Be((0, 1), "문턱을 내리면 놓침은 줄고 헛검출이 는다");

        // AP 는 문턱과 무관하다
        strict.MeanAveragePrecision.Should().Be(loose.MeanAveragePrecision);
    }

    [Fact]
    public void 정답이_없는_사진에서_나온_상자는_전부_헛검출이다()
    {
        var report = DetectionMetrics.Build(Classes, [Image([], [T(0.1, 0.1, 0.9), T(0.5, 0.5, 0.8)]), Image([T(0.1, 0.1)], [T(0.1, 0.1, 0.9)])], 0.5);

        (report.Truth, report.Missed, report.False, report.ImagesWithFalse, report.ImagesWithMiss).Should().Be((1, 0, 2, 1, 0));
    }

    [Fact]
    public void AP_는_점수_높은_순으로_받아들일_때의_정밀도_재현율_곡선_넓이다()
    {
        // 정답 2개. 점수 순: 맞음(0.9) · 틀림(0.8) · 맞음(0.7)
        // 정밀도 1 → 1/2 → 2/3, 오른쪽 최댓값으로 펴면 1 · 2/3 · 2/3. 재현율 0.5 · 0.5 · 1 → 0.5×1 + 0.5×2/3
        var images = new[]
        {
            Image([T(0.1, 0.1)], [T(0.1, 0.1, 0.9), T(0.6, 0.6, 0.8)]),
            Image([T(0.1, 0.1)], [T(0.1, 0.1, 0.7)]),
        };
        DetectionMetrics.AveragePrecision(images, "T").Should().BeApproximately(0.5 + 0.5 * 2 / 3, 1e-9);
        DetectionMetrics.AveragePrecision(images, "Y").Should().BeNull("정답이 없는 클래스");

        // 하나도 못 낸 클래스는 0 — null(말할 수 없음)이 아니다
        DetectionMetrics.AveragePrecision([Image([T(0.1, 0.1)], [])], "T").Should().Be(0);
        // 전부 맞으면 1
        DetectionMetrics.AveragePrecision([Image([T(0.1, 0.1), T(0.6, 0.6)], [T(0.1, 0.1, 0.9), T(0.6, 0.6, 0.2)])], "T").Should().Be(1);
    }

    [Fact]
    public void 점수가_같은_상자는_한_묶음으로_받아들여_순서에_따라_AP_가_달라지지_않는다()
    {
        // 정답 1개에 점수가 같은 상자 둘 (하나는 맞고 하나는 틀림). 하나씩 세면 맞은 것이 먼저 오느냐에 따라 1 또는 0.5 가 된다
        var hitFirst = new[] { Image([T(0.1, 0.1)], [T(0.1, 0.1, 0.9)]), Image([], [T(0.5, 0.5, 0.9)]) };
        var missFirst = new[] { hitFirst[1], hitFirst[0] };

        DetectionMetrics.AveragePrecision(hitFirst, "T").Should().Be(0.5);
        DetectionMetrics.AveragePrecision(missFirst, "T").Should().Be(0.5);
    }

    [Fact]
    public void mAP_는_정답이_있는_클래스만_평균한다()
    {
        var report = DetectionMetrics.Build(Classes, [Image([T(0.1, 0.1)], [T(0.1, 0.1, 0.9)])], 0.5);
        report.MeanAveragePrecision.Should().Be(1, "Y 는 정답이 없어 평균에서 빠진다 — 0 으로 넣으면 0.5 가 된다");
    }

    [Fact]
    public void 모델에_없는_클래스의_정답도_놓친_것으로_센다()
    {
        var report = DetectionMetrics.Build(Classes, [Image([T(0.1, 0.1, cls: "Z")], [])], 0.5);
        report.PerClass.Select(c => c.Name).Should().Equal("T", "Y", "Z");
        report.Missed.Should().Be(1);
    }
}
