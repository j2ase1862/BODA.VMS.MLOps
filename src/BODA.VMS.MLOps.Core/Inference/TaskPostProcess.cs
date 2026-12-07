using BODA.VMS.MLOps.Core.Labeling;

namespace BODA.VMS.MLOps.Core.Inference;

/// <summary>분류 한 클래스의 점수 (소프트맥스 확률)</summary>
public sealed record ClassScore(int ClassIndex, double Score);

/// <summary>
/// 이상탐지 한 장. <see cref="Map"/> 은 0~1 로 자른 이상 맵(행 우선, <see cref="MapWidth"/> × <see cref="MapHeight"/>) —
/// 모델이 맵을 내지 않으면 null.
/// </summary>
public sealed record AnomalyOutput(double Score, float[]? Map, int MapWidth, int MapHeight);

/// <summary>
/// 인스턴스 하나. 상자는 원본 기준 0~1. <see cref="Mask"/> 는 상자 안을 <see cref="MaskWidth"/> × <see cref="MaskHeight"/>
/// 로 나눈 이진 마스크(행 우선, true = 인스턴스).
/// </summary>
public sealed record SegInstance(NormBox Box, int ClassIndex, double Score, bool[] Mask, int MaskWidth, int MaskHeight);

/// <summary>
/// 분류 · 이상탐지 · RF-DETR 인스턴스 분할의 출력 후처리 — 검출(<see cref="DetectionPostProcess"/>) 옆자리.
///
/// <para><b>규약은 라인 런타임(VMS)이 정한다.</b> 여기 계산은 VMS 의 엔진과 한 줄씩 맞춘 것이다 —
/// 돌려 보기에서 합격인데 라인에서 불합격이 나오면 돌려 보기를 믿을 이유가 없다.</para>
/// <list type="bullet">
/// <item><b>분류</b> — VMS <c>ClassifierOnnxEngine.ParseOutput</c>: 출력 [1,C] 또는 [C] 의 로짓에 소프트맥스.</item>
/// <item><b>이상탐지</b> — VMS <c>AnomalyOnnxEngine.Detect</c>: 점수 [1]/[1,1] (이름에 map 이 없는 것), 맵 [1,1,H,W] (0~1 로 자름).
///   점수가 없으면 맵의 최댓값. 둘 다 없으면 규약이 아니다 — 점수 0 = '정상' 으로 넘기면 불량이 합격한다.</item>
/// <item><b>RF-DETR 분할</b> — VMS <c>RfdetrSegOnnxEngine.Segment</c>: dets[1,Q,4] 정규화 cxcywh · labels[1,Q,C] 로짓(시그모이드,
///   배경 열 제외) · masks[1,Q,mh,mw] 로짓(이중선형으로 키워 0 에서 자름). NMS 없음, (질의 × 클래스) 쌍을 점수순으로 상한까지.</item>
/// </list>
/// </summary>
public static class TaskPostProcess
{
    /// <summary>분류에서 돌려주는 상위 클래스 수 (VMS TopN 과 같다)</summary>
    public const int TopClasses = 5;

    /// <summary>VMS RfdetrSegTool 의 기본 상한</summary>
    public const int MaxInstances = 100;

    /// <summary>로짓 → 소프트맥스 → 점수 내림차순 상위 <paramref name="top"/>개.</summary>
    public static List<ClassScore> Classify(ReadOnlySpan<float> logits, int top = TopClasses)
    {
        if (logits.Length == 0) return [];
        float max = float.MinValue;
        foreach (var v in logits) if (v > max) max = v;

        var scores = new double[logits.Length];
        double sum = 0;
        for (int i = 0; i < logits.Length; i++)
        {
            scores[i] = Math.Exp(logits[i] - max);
            sum += scores[i];
        }
        return scores.Select((s, i) => new ClassScore(i, s / sum))
            .OrderByDescending(c => c.Score).ThenBy(c => c.ClassIndex)
            .Take(Math.Max(1, top)).ToList();
    }

    /// <summary>모델 출력 하나 (이름 · 모양 · 값)</summary>
    public sealed record Output(string Name, int[] Dimensions, float[] Values);

    /// <exception cref="NotSupportedException">점수도 맵도 알아볼 수 없을 때</exception>
    public static AnomalyOutput Anomaly(IReadOnlyList<Output> outputs)
    {
        double? score = null;
        float[]? map = null;
        int mapW = 0, mapH = 0;
        foreach (var o in outputs)
        {
            var d = o.Dimensions;
            string name = o.Name.ToLowerInvariant();
            bool scalar = (d.Length == 1 && d[0] == 1) || (d.Length == 2 && d[0] == 1 && d[1] == 1);
            bool mapShape = d.Length == 4 && d[0] == 1 && d[1] == 1;
            if (scalar && (name.Contains("score") || !name.Contains("map")))
                score = o.Values[0];
            else if (mapShape)
            {
                mapH = d[2];
                mapW = d[3];
                map = new float[mapW * mapH];
                for (int i = 0; i < map.Length; i++) map[i] = Math.Clamp(o.Values[i], 0f, 1f);
            }
        }

        if (score is null)
        {
            if (map is null)
                throw new NotSupportedException(
                    "이상 탐지 모델 규약이 아닙니다 — 출력 " +
                    string.Join(", ", outputs.Select(o => $"{o.Name}[{string.Join("x", o.Dimensions)}]")) +
                    ". 점수 [1] 또는 [1,1], 또는 이상 맵 [1,1,H,W] 출력이 필요합니다.");
            score = map.Max();   // 맵만 내는 모델 — 맵의 최댓값 (anomalib pred_score 정의)
        }
        return new AnomalyOutput(score.Value, map, mapW, mapH);
    }

    /// <param name="dets">[Q,4] 정규화 cxcywh</param>
    /// <param name="labels">[Q,C] 로짓</param>
    /// <param name="masks">[Q,mh,mw] 로짓</param>
    /// <param name="background">배경 열. 음수면 배경 열 없음</param>
    /// <param name="imageWidth">원본 너비 — 상자를 VMS 처럼 픽셀로 반올림해 자르는 데 쓴다</param>
    /// <param name="maxMaskSide">돌려주는 마스크의 긴 변 상한 (화면에 겹칠 용도라 원본 해상도까지는 필요 없다)</param>
    public static List<SegInstance> RfdetrSeg(
        ReadOnlySpan<float> dets, ReadOnlySpan<float> labels, ReadOnlySpan<float> masks,
        int queries, int classes, int maskH, int maskW, int background,
        int imageWidth, int imageHeight, double confidence, int maxInstances = MaxInstances, int maxMaskSide = 160)
    {
        var found = new List<SegInstance>();
        if (queries <= 0 || classes <= 0 || maskH <= 0 || maskW <= 0 || imageWidth <= 0 || imageHeight <= 0) return found;
        if (dets.Length < queries * 4 || labels.Length < queries * classes || masks.Length < queries * maskH * maskW) return found;

        // (질의 × 클래스) 쌍 — 질의마다 최고 하나만 고르면 두 클래스에서 문턱을 넘은 쪽 하나가 사라진다
        var candidates = new List<(int Query, int Class, double Score)>();
        for (int q = 0; q < queries; q++)
            for (int c = 0; c < classes; c++)
            {
                if (c == background) continue;
                double score = 1.0 / (1.0 + Math.Exp(-labels[q * classes + c]));
                if (score >= confidence) candidates.Add((q, c, score));
            }
        candidates.Sort((a, b) => b.Score.CompareTo(a.Score));
        if (candidates.Count > maxInstances) candidates.RemoveRange(maxInstances, candidates.Count - maxInstances);

        int plane = maskH * maskW;
        foreach (var (q, c, score) in candidates)
        {
            // VMS 와 같이 픽셀로 반올림해 그림 안으로 자른다
            float cx = dets[q * 4] * imageWidth, cy = dets[q * 4 + 1] * imageHeight;
            float w = dets[q * 4 + 2] * imageWidth, h = dets[q * 4 + 3] * imageHeight;
            int x1 = Math.Clamp((int)Math.Round(cx - w / 2f), 0, imageWidth - 1);
            int y1 = Math.Clamp((int)Math.Round(cy - h / 2f), 0, imageHeight - 1);
            int x2 = Math.Clamp((int)Math.Round(cx + w / 2f), 0, imageWidth);
            int y2 = Math.Clamp((int)Math.Round(cy + h / 2f), 0, imageHeight);
            if (x2 <= x1 || y2 <= y1) continue;

            // 마스크: VMS 는 맵 전체를 원본 크기로 이중선형 확대한 뒤 상자를 잘라 0 에서 자른다.
            // 같은 표본 위치(픽셀 중심)에서 값을 읽되, 상자를 화면용 해상도로 줄여 표본을 뜬다.
            int boxW = x2 - x1, boxH = y2 - y1;
            double shrink = Math.Min(1.0, (double)maxMaskSide / Math.Max(boxW, boxH));
            int outW = Math.Max(1, (int)Math.Round(boxW * shrink)), outH = Math.Max(1, (int)Math.Round(boxH * shrink));
            var mask = new bool[outW * outH];
            var logits = masks.Slice(q * plane, plane);
            double sx = (double)maskW / imageWidth, sy = (double)maskH / imageHeight;
            for (int my = 0; my < outH; my++)
            {
                double py = y1 + (my + 0.5) * boxH / outH - 0.5;   // 원본 픽셀 행 (픽셀 중심)
                for (int mx = 0; mx < outW; mx++)
                {
                    double px = x1 + (mx + 0.5) * boxW / outW - 0.5;
                    mask[my * outW + mx] = Bilinear(logits, maskW, maskH, (px + 0.5) * sx - 0.5, (py + 0.5) * sy - 0.5) > 0;
                }
            }

            found.Add(new SegInstance(
                new NormBox((double)x1 / imageWidth, (double)y1 / imageHeight, (double)boxW / imageWidth, (double)boxH / imageHeight),
                c, score, mask, outW, outH));
        }
        return found;
    }

    /// <summary>OpenCV INTER_LINEAR 의 표본 규칙 — 가장자리는 끝 값으로 붙인다</summary>
    private static double Bilinear(ReadOnlySpan<float> plane, int w, int h, double fx, double fy)
    {
        int x0 = (int)Math.Floor(fx), y0 = (int)Math.Floor(fy);
        double ax = fx - x0, ay = fy - y0;
        if (x0 < 0) { x0 = 0; ax = 0; }
        if (y0 < 0) { y0 = 0; ay = 0; }
        if (x0 >= w - 1) { x0 = w - 1; ax = 0; }
        if (y0 >= h - 1) { y0 = h - 1; ay = 0; }
        int x1 = Math.Min(x0 + 1, w - 1), y1 = Math.Min(y0 + 1, h - 1);
        double top = plane[y0 * w + x0] * (1 - ax) + plane[y0 * w + x1] * ax;
        double bottom = plane[y1 * w + x0] * (1 - ax) + plane[y1 * w + x1] * ax;
        return top * (1 - ay) + bottom * ay;
    }
}
