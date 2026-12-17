using BODA.VMS.MLOps.Core.Evaluation;
using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;
using FluentAssertions;

namespace BODA.VMS.MLOps.Tests.Core;

/// <summary>마스크와 사람이 그린 윤곽의 겹침 — 상자가 맞아도 마스크가 덜 덮은 것을 숫자로 본다</summary>
public class SegMaskOverlapTests
{
    /// <summary>상자 (0.2, 0.2, 0.4, 0.4) 를 10×10 칸으로 나눈 마스크 — <paramref name="filled"/> 가 참인 칸만 찬다</summary>
    private static SegInstance Instance(Func<int, int, bool> filled)
    {
        var mask = new bool[100];
        for (int y = 0; y < 10; y++)
            for (int x = 0; x < 10; x++) mask[y * 10 + x] = filled(x, y);
        return new SegInstance(new NormBox(0.2, 0.2, 0.4, 0.4), 0, 0.9, mask, 10, 10);
    }

    private static NormPoint[] Rect(double x, double y, double w, double h) =>
        [new(x, y), new(x + w, y), new(x + w, y + h), new(x, y + h)];

    [Fact]
    public void 상자를_꽉_채운_마스크와_같은_네모_윤곽은_완전히_겹친다()
    {
        SegMaskOverlap.Iou(Instance((_, _) => true), Rect(0.2, 0.2, 0.4, 0.4)).Should().Be(1);
    }

    [Fact]
    public void 상자는_같아도_마스크가_반만_덮으면_겹침은_절반이다()
    {
        // 상자 IoU 는 1 이다 — 짝은 지어지지만 마스크는 물체의 왼쪽 절반뿐이다
        SegMaskOverlap.Iou(Instance((x, _) => x < 5), Rect(0.2, 0.2, 0.4, 0.4)).Should().Be(0.5);
    }

    [Fact]
    public void 윤곽이_상자_밖으로_나가면_그만큼_합집합이_커진다()
    {
        // 윤곽이 오른쪽으로 상자 너비만큼 더 뻗어 있다: 겹침 100칸, 합집합 200칸
        var (intersection, maskArea, polygonArea) = SegMaskOverlap.Count(Instance((_, _) => true), Rect(0.2, 0.2, 0.8, 0.4));
        (intersection, maskArea, polygonArea).Should().Be((100, 100, 200));
        SegMaskOverlap.Iou(Instance((_, _) => true), Rect(0.2, 0.2, 0.8, 0.4)).Should().Be(0.5);

        // 윤곽이 상자와 떨어져 있으면 0
        SegMaskOverlap.Iou(Instance((_, _) => true), Rect(0.7, 0.7, 0.2, 0.2)).Should().Be(0);
    }

    [Fact]
    public void 세모_윤곽은_칸_중심이_안에_든_만큼만_센다()
    {
        // 상자의 왼쪽 위 절반을 덮는 세모 — 넓이는 상자의 절반 안팎 (칸 중심으로 세므로 어림이다)
        NormPoint[] triangle = [new(0.2, 0.2), new(0.6, 0.2), new(0.2, 0.6)];
        var (intersection, _, polygonArea) = SegMaskOverlap.Count(Instance((_, _) => true), triangle);
        polygonArea.Should().BeInRange(45, 55);
        intersection.Should().Be(polygonArea, "세모는 상자 안에 다 들어 있다");
    }

    [Fact]
    public void 점이_모자란_윤곽이나_빈_마스크는_0_이다()
    {
        SegMaskOverlap.Iou(Instance((_, _) => true), [new(0.2, 0.2), new(0.6, 0.6)]).Should().Be(0);
        SegMaskOverlap.Iou(Instance((_, _) => false), Rect(0.2, 0.2, 0.4, 0.4)).Should().Be(0);
    }
}
