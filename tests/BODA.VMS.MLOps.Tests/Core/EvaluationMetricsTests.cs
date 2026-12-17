using BODA.VMS.MLOps.Core.Evaluation;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>평가의 채점 규칙 — 숫자가 무엇을 뜻하는지를 여기서 못 박는다</summary>
public class EvaluationMetricsTests
{
    [Fact]
    public void 정확도가_높아도_불량을_못_잡는_모델은_재현율에서_드러난다()
    {
        // 양품 19장 · 불량 1장에 전부 "good" 이라고만 하는 모델 — 정확도는 95% 다
        var items = Enumerable.Repeat(("good", "good"), 19).Append(("defect", "good"));
        var report = ClassificationMetrics.Build(["good", "defect"], items);

        report.Accuracy.Should().Be(0.95);
        var defect = report.PerClass.Single(c => c.Name == "defect");
        defect.Recall.Should().Be(0, "불량 1장을 놓쳤다");
        defect.Precision.Should().BeNull("한 번도 불량이라고 하지 않았다 — 0 이 아니라 '말할 수 없음' 이다");
        report.Confusion.Should().BeEquivalentTo(new[] { new[] { 19, 0 }, new[] { 1, 0 } }, o => o.WithStrictOrdering());
    }

    [Fact]
    public void 혼동_행렬은_정답이_행_예측이_열이다()
    {
        var report = ClassificationMetrics.Build(["a", "b", "c"],
            [("a", "a"), ("a", "b"), ("b", "b"), ("c", "a"), ("c", "c"), ("c", "c")]);

        report.Classes.Should().Equal("a", "b", "c");
        report.Confusion[0].Should().Equal(1, 1, 0);
        report.Confusion[1].Should().Equal(0, 1, 0);
        report.Confusion[2].Should().Equal(1, 0, 2);
        (report.Total, report.Correct).Should().Be((6, 4));
        var a = report.PerClass[0];
        (a.Support, a.Predicted, a.Correct).Should().Be((2, 2, 1));
        a.Precision.Should().Be(0.5);
        a.Recall.Should().Be(0.5);
        report.PerClass[1].Precision.Should().Be(0.5);
        report.PerClass[2].Recall.Should().BeApproximately(2 / 3d, 1e-9);
    }

    [Fact]
    public void 모델에_없는_클래스의_사진은_틀린_것으로_남는다()
    {
        // 데이터셋에 클래스를 더한 뒤 옛 모델을 채점하는 경우 — 그 사진을 조용히 빼면 점수가 좋아진다
        var report = ClassificationMetrics.Build(["good", "defect"], [("good", "good"), ("scratch", "defect")]);

        report.Classes.Should().Equal("good", "defect", "scratch");
        report.Accuracy.Should().Be(0.5);
        report.PerClass.Single(c => c.Name == "scratch").Recall.Should().Be(0);
    }

    [Fact]
    public void 사진이_없으면_정확도는_0_이고_나누다_죽지_않는다()
    {
        var report = ClassificationMetrics.Build(["a"], []);
        (report.Total, report.Accuracy).Should().Be((0, 0));
        report.PerClass.Single().Recall.Should().BeNull();
    }

    [Theory]
    [InlineData("ABC123", "ABC123", 0)]
    [InlineData("ABC123", "ABC128", 1)]     // 바꿈
    [InlineData("ABC123", "ABC12", 1)]      // 빠뜨림
    [InlineData("ABC123", "ABC1123", 1)]    // 더 읽음
    [InlineData("ABC", "", 3)]
    [InlineData("", "AB", 2)]
    [InlineData("kitten", "sitting", 3)]
    public void 편집_거리(string expected, string read, int distance) =>
        OcrMetrics.EditDistance(expected, read).Should().Be(distance);

    [Fact]
    public void OCR_은_한_글자라도_다르면_그_줄이_틀린_것이고_글자_오류율은_따로_센다()
    {
        var report = OcrMetrics.Build([
            ("SN-0012", "SN-0012"),
            ("SN-0O12", "SN-0012"),     // O 를 0 으로 — 너그럽게 맞추지 않는다
            ("SN-0088", "SN-0086"),
            ("SN-0099", "SN-009"),      // 마지막 글자를 빠뜨렸다
        ]);

        (report.Lines, report.Correct, report.Unread).Should().Be((4, 1, 0));
        report.LineAccuracy.Should().Be(0.25);
        (report.Characters, report.CharErrors).Should().Be((28, 3));
        report.CharErrorRate.Should().BeApproximately(3 / 28d, 1e-9);
        report.Confusions.Should().BeEquivalentTo([
            new CharConfusion("8", "6", 1), new CharConfusion("9", OcrMetrics.Nothing, 1), new CharConfusion("O", "0", 1)]);
    }

    [Fact]
    public void 자주_헷갈린_글자가_위에_온다()
    {
        var report = OcrMetrics.Build([("8", "B"), ("88", "BB"), ("0", "O"), ("A", "A")]);
        report.Confusions[0].Should().Be(new CharConfusion("8", "B", 3));
        report.Confusions[1].Should().Be(new CharConfusion("0", "O", 1));
    }

    [Fact]
    public void 통째로_못_읽은_줄은_따로_세고_헷갈린_글자_표를_덮지_않는다()
    {
        var report = OcrMetrics.Build([("ABCDEFGH", ""), ("AB", "A8")]);

        report.Unread.Should().Be(1);
        report.CharErrors.Should().Be(9, "못 읽은 8 글자도 오류율에는 들어간다");
        report.Confusions.Should().Equal(new CharConfusion("B", "8", 1));
    }

    [Fact]
    public void 앞뒤_공백은_떼고_가운데_공백과_대소문자는_그대로_견준다()
    {
        var report = OcrMetrics.Build([(" AB 1 ", "AB 1"), ("AB 1", "AB1"), ("ab", "AB")]);
        report.Correct.Should().Be(1);
        report.Confusions.Should().Contain(new CharConfusion(" ", OcrMetrics.Nothing, 1));
    }
}
