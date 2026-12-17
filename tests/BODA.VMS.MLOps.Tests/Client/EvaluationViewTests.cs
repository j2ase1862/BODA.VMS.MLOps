using BODA.VMS.MLOps.Client.Shared;
using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Client;

/// <summary>[평가] 화면이 숫자 옆에 붙이는 말 — 숫자를 어디까지 믿어도 되는지</summary>
public class EvaluationViewTests
{
    [Fact]
    public void 채점한_수가_적으면_한_장의_무게를_말한다()
    {
        EvaluationView.SampleNote(22, "장").Should().Contain("22장").And.Contain("4.5%p");
        EvaluationView.SampleNote(100, "줄").Should().Contain("한 줄이 1%p");
        EvaluationView.SampleNote(200, "장").Should().BeNull("이쯤이면 한 장이 0.5%p 다");
        EvaluationView.SampleNote(0, "장").Should().BeNull();
    }

    [Fact]
    public void 검증으로_돌린_평가에는_경고가_붙는다()
    {
        EvaluationView.SplitNote(DatasetSplit.Val).Should().Contain("모델이 이미 본 사진");
        EvaluationView.SplitNote(DatasetSplit.Test).Should().BeNull();
    }

    [Fact]
    public void 혼동_행렬은_맞은_칸이_초록_틀린_칸이_빨강이고_0_은_비운다()
    {
        EvaluationView.CellStyle(9, 10, diagonal: true).Should().Contain("success").And.Contain("0.55");
        EvaluationView.CellStyle(1, 10, diagonal: false).Should().Contain("error").And.Contain("0.17");
        EvaluationView.CellStyle(0, 10, diagonal: false).Should().NotContain("background");
        EvaluationView.CellStyle(0, 0, diagonal: true).Should().NotContain("background");
    }

    [Fact]
    public void 판의_분할_장수는_매니페스트의_소문자_이름으로_읽는다()
    {
        var version = new DatasetVersionDto(Guid.NewGuid(), "v1", TaskType.Ocr, "ppocr", "h", 0, 3, ["text"], "me", DateTime.UtcNow, "",
            SplitCounts: new() { ["train"] = 2, ["test"] = 1 });
        EvaluationView.SplitCount(version, DatasetSplit.Test).Should().Be(1);
        EvaluationView.SplitCount(version, DatasetSplit.Val).Should().Be(0);
        EvaluationView.SplitCount(version with { SplitCounts = null }, DatasetSplit.Test).Should().Be(0);
    }

    [Fact]
    public void 채점한_것_한_줄()
    {
        var id = Guid.NewGuid();
        EvaluationView.ItemText(new EvaluationItemDto(id, "defect", "good", 0.6652, false), TaskType.Classification)
            .Should().Be("정답 defect → 모델 good (0.67)");
        EvaluationView.ItemText(new EvaluationItemDto(id, "AB 7", "AB 1", 0.8, false, 0.1, 0.6, 0.6, 0.2), TaskType.Ocr)
            .Should().Be("정답 AB 7 → 읽음 AB 1 (80%)");
        EvaluationView.ItemText(new EvaluationItemDto(id, "AB 7", "", 0, false, 0.1, 0.6, 0.6, 0.2), TaskType.Ocr)
            .Should().Contain("(못 읽음)");
        EvaluationView.BoxStyle(new EvaluationItemDto(id, "a", "b", 0.5, false, 0.1, 0.6, 0.6, 0.2))
            .Should().Contain("left:10%").And.Contain("top:60%").And.Contain("error");
        EvaluationView.BoxStyle(new EvaluationItemDto(id, "a", "a", 0.5, true)).Should().Be("display:none");
    }
}
