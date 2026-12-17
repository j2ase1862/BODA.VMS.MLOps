using BODA.VMS.MLOps.Core.Evaluation;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>이상탐지 채점 — 놓침 · 과검과, 문턱에 매이지 않는 값</summary>
public class AnomalyMetricsTests
{
    private static readonly (string, double)[] Items =
    [
        ("good", 0.39), ("good", 0.40), ("good", 0.465),
        ("cap", 0.552), ("cap", 0.611), ("pen", 0.70), ("tape", 0.85),
    ];

    [Fact]
    public void 정상_클래스가_아니면_이상이고_문턱_이상이면_이상으로_본다()
    {
        var report = AnomalyMetrics.Build(Items, 0.5);

        (report.Normals, report.Anomalies, report.Missed, report.Overkill).Should().Be((3, 4, 0, 0));
        report.Recall.Should().Be(1);
        report.OverkillRate.Should().Be(0);
        AnomalyMetrics.IsAnomalous(0.5, 0.5).Should().BeTrue("문턱과 같으면 이상이다 — 라인 검사 도구와 같은 쪽");
        AnomalyMetrics.IsAnomalous(0.4999, 0.5).Should().BeFalse();
    }

    [Fact]
    public void 문턱을_올리면_놓침이_늘고_내리면_과검이_는다()
    {
        // GS 시험자료에서 실제로 있던 일 — sigma 3 으로 낸 문턱 0.598 은 cap(0.552)을 정상으로 놓쳤다
        var high = AnomalyMetrics.Build(Items, 0.598);
        (high.Missed, high.Overkill).Should().Be((1, 0));
        high.PerClass.Single(c => c.Name == "cap").Wrong.Should().Be(1);

        var low = AnomalyMetrics.Build(Items, 0.45);
        (low.Missed, low.Overkill).Should().Be((0, 1));
        low.PerClass.Single(c => c.Name == "good").Wrong.Should().Be(1);
    }

    [Fact]
    public void 정상_최고와_이상_최저_사이에_틈이_있으면_가를_수_있다()
    {
        var report = AnomalyMetrics.Build(Items, 0.5);
        (report.MaxNormalScore, report.MinAnomalyScore).Should().Be((0.465, 0.552));
        report.Separable.Should().BeTrue();
        report.Auroc.Should().Be(1);

        // 겹치면 어떤 문턱으로도 다 가를 수 없다
        var mixed = AnomalyMetrics.Build([("good", 0.3), ("good", 0.6), ("cap", 0.5), ("cap", 0.9)], 0.5);
        mixed.Separable.Should().BeFalse();
        mixed.Auroc.Should().Be(0.75, "이상이 정상보다 높은 쌍이 넷 가운데 셋");
    }

    [Fact]
    public void 한쪽만_있으면_AUROC_와_틈은_말할_수_없다()
    {
        var onlyNormal = AnomalyMetrics.Build([("good", 0.3), ("OK", 0.6)], 0.5);
        (onlyNormal.Normals, onlyNormal.Anomalies, onlyNormal.Overkill).Should().Be((2, 0, 1));
        onlyNormal.Auroc.Should().BeNull();
        onlyNormal.Recall.Should().BeNull();
        onlyNormal.Separable.Should().BeNull();
    }

    [Fact]
    public void 점수가_같은_쌍은_절반으로_센다()
    {
        AnomalyMetrics.Auroc([0.5, 0.5], [0.5]).Should().Be(0.5);
        AnomalyMetrics.Auroc([0.1, 0.5], [0.5]).Should().Be(0.75);
    }

    [Fact]
    public void 클래스별_표는_정상이_먼저이고_불량_종류마다_점수_범위를_낸다()
    {
        var report = AnomalyMetrics.Build(Items, 0.6);
        report.PerClass.Select(c => c.Name).Should().Equal("good", "cap", "pen", "tape");
        var cap = report.PerClass[1];
        (cap.Normal, cap.Count, cap.JudgedAnomaly, cap.MinScore, cap.MaxScore, cap.Wrong).Should().Be((false, 2, 1, 0.552, 0.611, 1));
    }
}
