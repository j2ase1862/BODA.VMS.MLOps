using BODA.VMS.MLOps.Client.Shared;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Client;

/// <summary>
/// 돌려 보기 화면의 판정 — 라인 검사 도구(VMS)와 같은 식이어야 한다.
/// 화면에서 맞춘 문턱을 도구에 그대로 넣었을 때 다른 판정이 나오면 돌려 보기를 믿을 이유가 없다.
/// </summary>
public class TryOverlayTests
{
    private static TryImageResultDto Cls(string name, double score) =>
        new(Guid.NewGuid(), [], score, TopClasses: [new TryClassScoreDto(0, name, score)]);

    private static readonly HashSet<string> Ok = new(["OK"], StringComparer.OrdinalIgnoreCase);

    [Fact]
    public void 분류는_양품_클래스이고_신뢰도를_넘어야_합격()
    {
        TryOverlay.Classify(Cls("OK", 0.9), 0.5, Ok).Pass.Should().BeTrue();
        TryOverlay.Classify(Cls("cap", 0.99), 0.5, Ok).Text.Should().Contain("불량 클래스");
        TryOverlay.Classify(Cls("cap", 0.99), 0.5, Ok).Pass.Should().BeFalse();
        // 확신 없는 양품도 불합격 (VMS ClassifyTool 의 보수적 판정)
        var unsure = TryOverlay.Classify(Cls("ok", 0.4), 0.5, Ok);
        unsure.Pass.Should().BeFalse();
        unsure.Text.Should().Contain("확신 부족");
    }

    [Fact]
    public void 분류에서_양품_클래스를_고르지_않으면_신뢰도만_본다()
    {
        var none = new HashSet<string>();
        TryOverlay.Classify(Cls("cap", 0.8), 0.5, none).Pass.Should().BeTrue();
        TryOverlay.Classify(Cls("cap", 0.3), 0.5, none).Pass.Should().BeFalse();
    }

    [Fact]
    public void 양품_클래스의_처음_값은_이름으로_고른다()
    {
        TryOverlay.DefaultOkClasses(["OK", "cap", "pen"]).Should().BeEquivalentTo(["OK"]);
        TryOverlay.DefaultOkClasses(["good", "defect"]).Should().BeEquivalentTo(["good"]);
        TryOverlay.DefaultOkClasses(["scratch", "dent"]).Should().BeEmpty();
    }

    [Fact]
    public void 이상탐지는_문턱보다_작아야_정상()
    {
        var r = new TryImageResultDto(Guid.NewGuid(), [], 0.5);
        TryOverlay.Anomaly(r, 0.5).Pass.Should().BeFalse("VMS AnomalyTool: 정상 = 점수 < 문턱 — 같으면 이상");
        TryOverlay.Anomaly(r, 0.51).Pass.Should().BeTrue();
    }

    [Fact]
    public void 돌리지_못한_사진은_판정하지_않는다()
    {
        var failed = new TryImageResultDto(Guid.NewGuid(), [], null, "디코딩 실패");
        TryOverlay.Classify(failed, 0.5, Ok).Pass.Should().BeNull();
        TryOverlay.Anomaly(failed, 0.5).Pass.Should().BeNull();
    }

    [Fact]
    public void 분할은_신뢰도만_거르고_겹친_것을_지우지_않는다()
    {
        // 같은 클래스 · 같은 자리 둘 — 검출이면 NMS 로 하나가 지워지지만 RF-DETR 런타임은 지우지 않는다
        TryDetectionDto Box(double score) => new(0, "T", score, 0.1, 0.1, 0.5, 0.5, "data:image/png;base64,AA==");
        var found = new[] { Box(0.6), Box(0.9), Box(0.3) };

        TryOverlay.Instances(found, 0.5).Select(d => d.Score).Should().Equal(0.9, 0.6);
        DetectionOverlay.Visible(found, 0.5, 0.45).Should().HaveCount(1, "검출 규칙이었다면 하나만 남는다");
    }

    [Fact]
    public void 마스크는_상자_자리에_클래스_색으로_칠한다()
    {
        var style = TryOverlay.MaskStyle(new TryDetectionDto(1, "Y", 0.9, 0.25, 0.5, 0.125, 0.25, "data:image/png;base64,AA=="));
        style.Should().Contain("left:25%").And.Contain("top:50%").And.Contain("width:12.5%")
            .And.Contain($"background:{ClassPalette.ColorOf(1)}")
            .And.Contain("mask-image:url('data:image/png;base64,AA==')");
    }

    [Fact]
    public void 돌려_보기_버튼과_서버가_같은_규칙을_쓴다()
    {
        ModelTrySupport.Supports(TaskType.Detection, ModelFormat.DFine).Should().BeTrue();
        ModelTrySupport.Supports(TaskType.Classification, ModelFormat.Classifier).Should().BeTrue();
        ModelTrySupport.Supports(TaskType.Anomaly, ModelFormat.Anomaly).Should().BeTrue();
        ModelTrySupport.Supports(TaskType.Segmentation, ModelFormat.RfdetrSeg).Should().BeTrue();
        ModelTrySupport.Supports(TaskType.Segmentation, ModelFormat.YoloSeg).Should().BeFalse();
        ModelTrySupport.Supports(TaskType.Ocr, ModelFormat.PpOcr).Should().BeFalse();
    }
}
