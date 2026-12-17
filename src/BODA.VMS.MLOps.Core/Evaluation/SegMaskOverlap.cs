using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;

namespace BODA.VMS.MLOps.Core.Evaluation;

/// <summary>
/// 모델이 낸 마스크와 사람이 그린 윤곽(폴리곤)이 얼마나 겹치는가 (순수 계산).
///
/// <para>상자가 맞아도 마스크가 물체를 반만 덮을 수 있다 — 분할 결과로 면적이나 윤곽을 재는 검사라면 그쪽이 본론이다.
/// 그래서 짝은 상자로 짓고(<see cref="DetectionMetrics"/>), 짝이 된 것마다 마스크 겹침을 따로 낸다.</para>
///
/// <para>마스크의 칸(상자를 <see cref="SegInstance.MaskWidth"/> × <see cref="SegInstance.MaskHeight"/> 로 나눈 것)을 그대로 격자로 쓴다.
/// 격자를 윤곽이 닿는 데까지 넓혀, 칸의 중심이 마스크 안인지 · 윤곽 안인지를 센다. 칸 하나는 원본 몇 픽셀이므로
/// 값은 그만큼의 어림이다 — 마스크를 그 해상도로 뜨는 한 더 정밀하게 잴 수는 없다.</para>
/// </summary>
public static class SegMaskOverlap
{
    /// <summary>겹침 IoU (0~1). 윤곽이 3점 미만이거나 마스크가 비었으면 0.</summary>
    public static double Iou(SegInstance instance, IReadOnlyList<NormPoint> polygon)
    {
        var (intersection, maskArea, polygonArea) = Count(instance, polygon);
        long union = maskArea + polygonArea - intersection;
        return union > 0 ? (double)intersection / union : 0;
    }

    /// <summary>칸 수로 센 겹침 · 마스크 넓이 · 윤곽 넓이</summary>
    public static (long Intersection, long MaskArea, long PolygonArea) Count(SegInstance instance, IReadOnlyList<NormPoint> polygon)
    {
        long maskArea = instance.Mask.LongCount(m => m);
        if (polygon.Count < 3 || instance.MaskWidth <= 0 || instance.MaskHeight <= 0 || instance.Box.Width <= 0 || instance.Box.Height <= 0)
            return (0, maskArea, 0);

        double cellW = instance.Box.Width / instance.MaskWidth, cellH = instance.Box.Height / instance.MaskHeight;
        // 윤곽이 닿는 칸 범위 (상자 왼쪽 위를 0 으로 둔 칸 번호 — 상자 밖은 음수이거나 마스크 크기를 넘는다)
        int rowFrom = (int)Math.Floor((polygon.Min(p => p.Y) - instance.Box.Y) / cellH);
        int rowTo = (int)Math.Ceiling((polygon.Max(p => p.Y) - instance.Box.Y) / cellH);

        long intersection = 0, polygonArea = 0;
        var crossings = new List<double>();
        for (int row = rowFrom; row < rowTo; row++)
        {
            double y = instance.Box.Y + (row + 0.5) * cellH;
            crossings.Clear();
            for (int i = 0, j = polygon.Count - 1; i < polygon.Count; j = i++)
            {
                var a = polygon[i];
                var b = polygon[j];
                if ((a.Y > y) == (b.Y > y)) continue;
                crossings.Add(a.X + (y - a.Y) / (b.Y - a.Y) * (b.X - a.X));
            }
            crossings.Sort();
            for (int k = 0; k + 1 < crossings.Count; k += 2)
            {
                // 칸 중심이 [들어가는 자리, 나오는 자리) 안에 있는 칸들
                int from = (int)Math.Ceiling((crossings[k] - instance.Box.X) / cellW - 0.5);
                int to = (int)Math.Ceiling((crossings[k + 1] - instance.Box.X) / cellW - 0.5);
                if (to <= from) continue;
                polygonArea += to - from;
                if (row < 0 || row >= instance.MaskHeight) continue;
                for (int col = Math.Max(from, 0); col < Math.Min(to, instance.MaskWidth); col++)
                    if (instance.Mask[row * instance.MaskWidth + col]) intersection++;
            }
        }
        return (intersection, maskArea, polygonArea);
    }
}
