using BODA.VMS.MLOps.Core.Inference;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>
/// 돌려 보기의 분류 · 이상탐지 · RF-DETR 분할 후처리. 라인 런타임(VMS)의 엔진과 같은 계산이어야 한다 —
/// 다르면 "돌려 보기에서는 합격, 라인에서는 불합격" 이 생긴다.
/// </summary>
public class TaskPostProcessTests
{
    [Fact]
    public void 분류는_로짓에_소프트맥스를_걸어_확률순으로_돌려준다()
    {
        var top = TaskPostProcess.Classify([2f, 0f, 1f]);

        top.Select(c => c.ClassIndex).Should().Equal(0, 2, 1);
        double sum = Math.Exp(2) + Math.Exp(0) + Math.Exp(1);
        top[0].Score.Should().BeApproximately(Math.Exp(2) / sum, 1e-9);
        top.Sum(c => c.Score).Should().BeApproximately(1, 1e-9);
    }

    [Fact]
    public void 분류는_상위_다섯까지만()
    {
        TaskPostProcess.Classify(Enumerable.Range(0, 9).Select(i => (float)i).ToArray()).Should().HaveCount(5);
    }

    [Fact]
    public void 이상탐지는_점수_출력을_쓰고_맵은_0에서_1로_자른다()
    {
        var a = TaskPostProcess.Anomaly([
            new("anomaly_map", [1, 1, 2, 2], [1.7f, -0.3f, 0.2f, 0.4f]),
            new("pred_score", [1], [0.7f]),
        ]);

        a.Score.Should().BeApproximately(0.7, 1e-6);
        a.Map.Should().Equal(1f, 0f, 0.2f, 0.4f);
        (a.MapWidth, a.MapHeight).Should().Be((2, 2));
    }

    [Fact]
    public void 이상탐지에서_점수가_없으면_맵의_최댓값()
    {
        var a = TaskPostProcess.Anomaly([new("anomaly_map", [1, 1, 1, 3], [0.1f, 0.6f, 0.3f])]);
        a.Score.Should().BeApproximately(0.6, 1e-6);
    }

    [Fact]
    public void 이상탐지_규약이_아니면_점수_0으로_넘기지_않고_거절한다()
    {
        // 분류 모델을 이상탐지로 잘못 올린 경우 — 점수 0 = '정상' 이 되면 불량이 합격한다
        var act = () => TaskPostProcess.Anomaly([new("output", [1, 4], [1f, 2f, 3f, 4f])]);
        act.Should().Throw<NotSupportedException>().WithMessage("*output[1x4]*");
    }

    private static (float[] Dets, float[] Labels, float[] Masks) Seg(int queries, int classes, int mh, int mw) =>
        (new float[queries * 4], Enumerable.Repeat(-9f, queries * classes).ToArray(), Enumerable.Repeat(-4f, queries * mh * mw).ToArray());

    [Fact]
    public void 분할은_배경_열을_빼고_질의마다_넘은_클래스를_모두_남긴다()
    {
        var (dets, labels, masks) = Seg(queries: 2, classes: 3, mh: 4, mw: 4);
        dets[0] = 0.5f; dets[1] = 0.5f; dets[2] = 0.5f; dets[3] = 0.5f;
        labels[0] = 3f; labels[1] = 1f;      // 질의 0: 클래스 0 · 1 둘 다 문턱을 넘는다
        labels[3 + 2] = 9f;                  // 질의 1: 배경 열만 높다

        var found = TaskPostProcess.RfdetrSeg(dets, labels, masks, 2, 3, 4, 4, background: 2,
            imageWidth: 100, imageHeight: 100, confidence: 0.5);

        found.Select(f => f.ClassIndex).Should().Equal(0, 1);
        found[0].Score.Should().BeApproximately(1 / (1 + Math.Exp(-3)), 1e-9);
        found.Should().OnlyContain(f => f.Box.X == 0.25 && f.Box.Width == 0.5);
    }

    [Fact]
    public void 분할_상한을_넘으면_점수가_높은_것만()
    {
        var (dets, labels, masks) = Seg(queries: 5, classes: 2, mh: 2, mw: 2);
        for (int q = 0; q < 5; q++)
        {
            dets[q * 4] = 0.5f; dets[q * 4 + 1] = 0.5f; dets[q * 4 + 2] = 0.2f; dets[q * 4 + 3] = 0.2f;
            labels[q * 2] = q;   // 점수 = 질의 번호 순
        }
        var found = TaskPostProcess.RfdetrSeg(dets, labels, masks, 5, 2, 2, 2, background: 1,
            imageWidth: 50, imageHeight: 50, confidence: 0.05, maxInstances: 2);
        found.Should().HaveCount(2);
        found[0].Score.Should().BeGreaterThan(found[1].Score);
        found[1].Score.Should().BeApproximately(1 / (1 + Math.Exp(-3)), 1e-9);
    }

    [Fact]
    public void 분할_마스크는_런타임처럼_이중선형으로_키워_0에서_자른다()
    {
        // 마스크 4×4 의 왼쪽 두 열만 양수, 사진 전체가 상자 → 키운 마스크도 왼쪽 절반만 켜진다
        var (dets, labels, masks) = Seg(queries: 1, classes: 2, mh: 4, mw: 4);
        dets[0] = 0.5f; dets[1] = 0.5f; dets[2] = 1f; dets[3] = 1f;
        labels[0] = 5f;
        for (int y = 0; y < 4; y++) { masks[y * 4] = 4f; masks[y * 4 + 1] = 4f; }

        var one = TaskPostProcess.RfdetrSeg(dets, labels, masks, 1, 2, 4, 4, background: 1,
            imageWidth: 40, imageHeight: 20, confidence: 0.5).Single();

        (one.MaskWidth, one.MaskHeight).Should().Be((40, 20));
        for (int x = 0; x < 40; x++)
            one.Mask[5 * 40 + x].Should().Be(x < 20, $"x={x}: 두 열 사이(1.5 칸) 가 경계 → 원본 20 픽셀");
    }

    [Fact]
    public void 분할_마스크는_화면용으로_긴_변을_줄인다()
    {
        var (dets, labels, masks) = Seg(queries: 1, classes: 2, mh: 2, mw: 2);
        dets[0] = 0.5f; dets[1] = 0.5f; dets[2] = 1f; dets[3] = 1f;
        labels[0] = 5f;
        var one = TaskPostProcess.RfdetrSeg(dets, labels, masks, 1, 2, 2, 2, background: 1,
            imageWidth: 1600, imageHeight: 800, confidence: 0.5, maxMaskSide: 160).Single();
        (one.MaskWidth, one.MaskHeight).Should().Be((160, 80));
    }
}
