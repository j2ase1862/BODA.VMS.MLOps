using BODA.VMS.MLOps.Core.Inference;
using BODA.VMS.MLOps.Core.Labeling;

namespace BODA.VMS.MLOps.Core.Evaluation;

/// <summary>채점에 쓰는 상자 하나 — 정답이면 점수는 1</summary>
public sealed record EvalBox(string ClassName, NormBox Box, double Score = 1);

/// <summary>사진 한 장의 정답 상자와 모델이 낸 상자 (바닥 점수까지, 라인과 같은 NMS 를 지난 것)</summary>
public sealed record EvalImage(Guid ImageId, IReadOnlyList<EvalBox> Truth, IReadOnlyList<EvalBox> Found);

/// <summary>클래스 하나의 성적 (문턱을 건 뒤)</summary>
/// <param name="Truth">정답 물체 수</param>
/// <param name="Found">모델이 낸 상자 수</param>
/// <param name="Matched">정답과 짝이 된 수</param>
/// <param name="AveragePrecision">AP — 문턱을 0 에서 1 까지 움직이며 본 정밀도·재현율 곡선의 넓이. 정답이 없는 클래스는 null</param>
public sealed record DetectionClassStat(string Name, int Truth, int Found, int Matched, double? AveragePrecision)
{
    public int Missed => Truth - Matched;
    public int False => Found - Matched;
    public double? Precision => Found > 0 ? (double)Matched / Found : null;
    public double? Recall => Truth > 0 ? (double)Matched / Truth : null;
}

/// <summary>사진 한 장에서 맞은 것 · 놓친 것 · 헛검출</summary>
/// <param name="TruthMatched">정답 상자마다 짝이 됐는지 (<see cref="EvalImage.Truth"/> 와 같은 순서)</param>
/// <param name="FoundMatched">모델 상자마다 — 짝이 됐으면 true, 헛검출이면 false, 문턱 아래라 버린 것은 null (<see cref="EvalImage.Found"/> 와 같은 순서)</param>
public sealed record DetectionImageResult(Guid ImageId, int Matched, int Missed, int False, bool[] TruthMatched, bool?[] FoundMatched);

/// <summary>검출 채점표 — 문턱 하나에서의 성적과 문턱에 매이지 않는 AP</summary>
public sealed record DetectionReport(
    double Confidence, double MatchIou, IReadOnlyList<DetectionClassStat> PerClass, IReadOnlyList<DetectionImageResult> Images,
    double? MeanAveragePrecision, double? MeanIou)
{
    public int Truth => PerClass.Sum(c => c.Truth);
    public int Found => PerClass.Sum(c => c.Found);
    public int Matched => PerClass.Sum(c => c.Matched);
    /// <summary>놓친 물체 (미검) — 불량 검출이라면 고객에게 나가는 쪽이다</summary>
    public int Missed => Truth - Matched;
    /// <summary>없는 것을 냈거나 클래스가 틀린 상자 (과검)</summary>
    public int False => Found - Matched;
    public double? Precision => Found > 0 ? (double)Matched / Found : null;
    public double? Recall => Truth > 0 ? (double)Matched / Truth : null;
    public int ImagesWithMiss => Images.Count(i => i.Missed > 0);
    public int ImagesWithFalse => Images.Count(i => i.False > 0);
}

/// <summary>
/// 검출 모델을 정답 상자와 견준다 (순수 계산). 서버가 대표 숫자를 낼 때와 화면이 문턱을 움직일 때 같은 식을 쓴다.
///
/// <para><b>짝짓기.</b> 사진마다 모델 상자를 점수 높은 순으로 보며, 같은 클래스이고 아직 짝이 없는 정답 가운데 가장 많이 겹치는 것과
/// 짝을 짓는다 (겹침 IoU ≥ <c>matchIou</c>). 정답 하나에는 상자 하나만 짝이 된다 — 같은 물체에 상자 둘을 내면 하나는 헛검출이다.
/// 클래스가 틀리면 자리가 맞아도 짝이 아니다: 그 정답은 놓친 것으로, 그 상자는 헛검출로 센다.</para>
///
/// <para><b>문턱에 따라 달라지는 것과 아닌 것.</b> 놓침 · 헛검출 · 정밀도 · 재현율은 신뢰도 문턱을 어디 두느냐에 따라 달라진다 —
/// 라인 검사 도구에 넣을 값으로 봐야 한다. AP 는 문턱을 전부 움직여 본 값이라 모델끼리 견줄 때 쓴다.</para>
/// </summary>
public static class DetectionMetrics
{
    /// <summary>정답과 같은 물체로 보는 겹침 (mAP50 의 50)</summary>
    public const double DefaultMatchIou = 0.5;

    /// <param name="averagePrecision">이미 센 클래스별 AP. AP 는 문턱과 무관하므로, 문턱만 바꿔 다시 셀 때는 앞의 것을 넘겨 다시 세지 않는다.</param>
    public static DetectionReport Build(
        IReadOnlyList<string> classes, IReadOnlyList<EvalImage> images, double confidence, double matchIou = DefaultMatchIou,
        IReadOnlyDictionary<string, double?>? averagePrecision = null)
    {
        var names = classes.ToList();
        foreach (var name in images.SelectMany(i => i.Truth.Concat(i.Found)).Select(b => b.ClassName))
            if (!names.Contains(name, StringComparer.Ordinal)) names.Add(name);

        var truth = names.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        var found = names.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        var matched = names.ToDictionary(n => n, _ => 0, StringComparer.Ordinal);
        var perImage = new List<DetectionImageResult>(images.Count);
        double iouSum = 0;
        int iouCount = 0;

        foreach (var image in images)
        {
            var pairs = Match(image, confidence, matchIou);
            var truthMatched = new bool[image.Truth.Count];
            var foundMatched = new bool?[image.Found.Count];
            for (int f = 0; f < image.Found.Count; f++)
                if (image.Found[f].Score >= confidence) { foundMatched[f] = false; found[image.Found[f].ClassName]++; }
            foreach (var t in image.Truth) truth[t.ClassName]++;
            foreach (var (t, f, iou) in pairs)
            {
                truthMatched[t] = true;
                foundMatched[f] = true;
                matched[image.Truth[t].ClassName]++;
                iouSum += iou;
                iouCount++;
            }
            perImage.Add(new DetectionImageResult(image.ImageId, pairs.Count,
                truthMatched.Count(m => !m), foundMatched.Count(m => m == false), truthMatched, foundMatched));
        }

        // 넘겨받은 것이 있으면 다시 세지 않는다 — 거기 없는 클래스는 null (AP 를 쓰지 않는 호출이 빈 표를 넘긴다)
        var ap = names.ToDictionary(n => n,
            n => averagePrecision is not null ? averagePrecision.GetValueOrDefault(n) : AveragePrecision(images, n, matchIou),
            StringComparer.Ordinal);
        var perClass = names.Select(n => new DetectionClassStat(n, truth[n], found[n], matched[n], ap[n])).ToList();
        var scored = perClass.Where(c => c.AveragePrecision is not null).Select(c => c.AveragePrecision!.Value).ToList();
        return new DetectionReport(confidence, matchIou, perClass, perImage,
            scored.Count > 0 ? scored.Average() : null, iouCount > 0 ? iouSum / iouCount : null);
    }

    /// <summary>사진 한 장의 짝 — (정답 자리, 모델 상자 자리, 겹침). 문턱 아래 상자는 보지 않는다.</summary>
    public static List<(int Truth, int Found, double Iou)> Match(EvalImage image, double confidence, double matchIou = DefaultMatchIou)
    {
        var pairs = new List<(int, int, double)>();
        var taken = new bool[image.Truth.Count];
        var order = Enumerable.Range(0, image.Found.Count).Where(f => image.Found[f].Score >= confidence)
            .OrderByDescending(f => image.Found[f].Score).ThenBy(f => f);
        foreach (int f in order)
        {
            int best = -1;
            double bestIou = 0;
            for (int t = 0; t < image.Truth.Count; t++)
            {
                if (taken[t] || !string.Equals(image.Truth[t].ClassName, image.Found[f].ClassName, StringComparison.Ordinal)) continue;
                double iou = DetectionPostProcess.Iou(image.Truth[t].Box, image.Found[f].Box);
                if (iou >= matchIou && iou > bestIou) { best = t; bestIou = iou; }
            }
            if (best < 0) continue;
            taken[best] = true;
            pairs.Add((best, f, bestIou));
        }
        return pairs;
    }

    /// <summary>
    /// 클래스 하나의 AP — 그 클래스의 상자를 모든 사진에 걸쳐 점수 높은 순으로 늘어놓고, 하나씩 받아들일 때마다의
    /// 정밀도·재현율 곡선 아래 넓이 (정밀도는 오른쪽 최댓값으로 고르게 편 것 — COCO · VOC2010 이후와 같다).
    /// 정답이 하나도 없는 클래스는 재현율을 말할 수 없어 null.
    ///
    /// <para>점수가 같은 상자들은 한 묶음으로 받아들인다 — 문턱으로는 그 사이를 가를 수 없기 때문이다.
    /// 하나씩 세면 사진을 어떤 순서로 넣었느냐에 따라 값이 달라진다 (서버가 낸 숫자와 화면이 다시 센 숫자가 어긋났었다).</para>
    /// </summary>
    public static double? AveragePrecision(IReadOnlyList<EvalImage> images, string className, double matchIou = DefaultMatchIou)
    {
        int total = images.Sum(i => i.Truth.Count(t => string.Equals(t.ClassName, className, StringComparison.Ordinal)));
        if (total == 0) return null;

        // 사진마다 바닥 점수까지 짝을 지어 두면, 점수 높은 순으로 받아들일 때의 맞음·틀림이 그대로 나온다
        // (짝짓기가 점수 높은 순이라, 문턱을 올려도 남은 상자의 짝은 바뀌지 않는다)
        var hits = new List<(double Score, bool Hit)>();
        foreach (var image in images)
        {
            var only = new EvalImage(image.ImageId,
                image.Truth.Where(t => string.Equals(t.ClassName, className, StringComparison.Ordinal)).ToList(),
                image.Found.Where(f => string.Equals(f.ClassName, className, StringComparison.Ordinal)).ToList());
            var matchedFound = Match(only, double.NegativeInfinity, matchIou).Select(p => p.Found).ToHashSet();
            for (int f = 0; f < only.Found.Count; f++) hits.Add((only.Found[f].Score, matchedFound.Contains(f)));
        }
        if (hits.Count == 0) return 0;

        var groups = hits.GroupBy(h => h.Score).OrderByDescending(g => g.Key)
            .Select(g => (Count: g.Count(), Hits: g.Count(h => h.Hit))).ToList();
        var precision = new double[groups.Count];
        var recall = new double[groups.Count];
        int tp = 0, accepted = 0;
        for (int i = 0; i < groups.Count; i++)
        {
            tp += groups[i].Hits;
            accepted += groups[i].Count;
            precision[i] = (double)tp / accepted;
            recall[i] = (double)tp / total;
        }
        for (int i = groups.Count - 2; i >= 0; i--) precision[i] = Math.Max(precision[i], precision[i + 1]);

        double area = 0, previous = 0;
        for (int i = 0; i < groups.Count; i++)
        {
            area += (recall[i] - previous) * precision[i];
            previous = recall[i];
        }
        return area;
    }
}
