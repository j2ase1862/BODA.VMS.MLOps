using BODA.VMS.MLOps.Core.Export;

namespace BODA.VMS.MLOps.Core.Evaluation;

/// <summary>라벨 클래스 하나의 성적 — 정상 클래스면 과검을, 불량 클래스면 놓침을 본다</summary>
/// <param name="Normal">정상 클래스인지 (<see cref="DatasetExportWriter.IsNormalClass"/>)</param>
/// <param name="Count">그 클래스의 사진 수</param>
/// <param name="JudgedAnomaly">그 가운데 모델이 이상이라고 한 수</param>
public sealed record AnomalyClassStat(string Name, bool Normal, int Count, int JudgedAnomaly, double MinScore, double MaxScore)
{
    /// <summary>틀린 수 — 정상 클래스는 이상으로 본 것(과검), 불량 클래스는 정상으로 본 것(놓침)</summary>
    public int Wrong => Normal ? JudgedAnomaly : Count - JudgedAnomaly;
}

/// <summary>이상탐지 채점표 — 문턱 하나에서의 성적과 문턱에 매이지 않는 값</summary>
/// <param name="Missed">이상인데 정상으로 본 사진 (미검) — 고객에게 나가는 쪽</param>
/// <param name="Overkill">정상인데 이상으로 본 사진 (과검)</param>
/// <param name="Auroc">정상과 이상을 점수로 얼마나 가르는가 (1 = 완전히 갈림, 0.5 = 못 가름). 한쪽이 없으면 null</param>
/// <param name="MaxNormalScore">정상 사진의 최고 점수</param>
/// <param name="MinAnomalyScore">이상 사진의 최저 점수</param>
public sealed record AnomalyReport(
    double Threshold, int Normals, int Anomalies, int Missed, int Overkill, double? Auroc,
    double? MaxNormalScore, double? MinAnomalyScore, IReadOnlyList<AnomalyClassStat> PerClass)
{
    /// <summary>이상을 잡아낸 비율</summary>
    public double? Recall => Anomalies > 0 ? (double)(Anomalies - Missed) / Anomalies : null;
    /// <summary>정상을 이상으로 본 비율</summary>
    public double? OverkillRate => Normals > 0 ? (double)Overkill / Normals : null;

    /// <summary>
    /// 정상 최고 점수와 이상 최저 점수 사이에 틈이 있는가 — 있으면 그 사이의 문턱은 이 사진들을 전부 맞게 가른다.
    /// 한쪽이 없으면 null.
    /// </summary>
    public bool? Separable => MaxNormalScore is { } n && MinAnomalyScore is { } a ? n < a : null;
}

/// <summary>
/// 이상탐지 모델을 정답 라벨과 견준다 (순수 계산). 서버가 대표 숫자를 낼 때와 화면이 문턱을 움직일 때 같은 식을 쓴다.
///
/// <para>정답은 사진의 클래스다 — 정상 클래스(<c>good</c> · <c>normal</c> · <c>ok</c> · <c>정상</c>)면 정상, 그 밖은 이상.
/// 모델은 사진마다 점수 하나를 내고, 라인 검사 도구는 <b>점수가 문턱 이상이면 이상</b>으로 본다 (<see cref="IsAnomalous"/>).</para>
///
/// <para>놓침 · 과검은 문턱에 따라 달라진다. 그래서 문턱과 무관한 두 가지를 함께 낸다: AUROC 와,
/// 정상 최고 점수 · 이상 최저 점수 — 둘 사이가 벌어져 있으면 그 사이 어디에 문턱을 두어도 갈리고, 겹치면 어떤 문턱으로도 다 가를 수 없다.</para>
/// </summary>
public static class AnomalyMetrics
{
    /// <summary>라인 검사 도구(VMS Anomaly)의 판정 — 문턱과 같으면 이상이다</summary>
    public static bool IsAnomalous(double score, double threshold) => score >= threshold;

    /// <param name="items">사진마다 (라벨의 클래스, 모델 점수)</param>
    public static AnomalyReport Build(IEnumerable<(string ClassName, double Score)> items, double threshold)
    {
        var list = items.Select(i => (Class: i.ClassName, Normal: DatasetExportWriter.IsNormalClass(i.ClassName), i.Score)).ToList();
        var normals = list.Where(i => i.Normal).Select(i => i.Score).ToList();
        var anomalies = list.Where(i => !i.Normal).Select(i => i.Score).ToList();

        // 정상 클래스가 먼저, 그 안에서는 이름순 — 화면의 표가 돌릴 때마다 같은 순서로 나온다
        var perClass = list.GroupBy(i => i.Class, StringComparer.Ordinal)
            .Select(g => new AnomalyClassStat(g.Key, g.First().Normal, g.Count(),
                g.Count(i => IsAnomalous(i.Score, threshold)), g.Min(i => i.Score), g.Max(i => i.Score)))
            .OrderByDescending(c => c.Normal).ThenBy(c => c.Name, StringComparer.Ordinal).ToList();

        return new AnomalyReport(threshold, normals.Count, anomalies.Count,
            Missed: anomalies.Count(s => !IsAnomalous(s, threshold)),
            Overkill: normals.Count(s => IsAnomalous(s, threshold)),
            Auroc(normals, anomalies),
            normals.Count > 0 ? normals.Max() : null, anomalies.Count > 0 ? anomalies.Min() : null, perClass);
    }

    /// <summary>
    /// AUROC — 정상 한 장과 이상 한 장을 아무렇게나 뽑았을 때 이상 쪽 점수가 더 높을 확률 (같으면 절반으로 센다).
    /// </summary>
    public static double? Auroc(IReadOnlyList<double> normals, IReadOnlyList<double> anomalies)
    {
        if (normals.Count == 0 || anomalies.Count == 0) return null;
        var sorted = normals.OrderBy(s => s).ToArray();
        double wins = 0;
        foreach (double a in anomalies)
        {
            int below = LowerBound(sorted, a);                 // a 보다 작은 정상 수
            int notAbove = UpperBound(sorted, a);              // a 이하인 정상 수
            wins += below + 0.5 * (notAbove - below);
        }
        return wins / ((double)normals.Count * anomalies.Count);
    }

    private static int LowerBound(double[] sorted, double value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (sorted[mid] < value) lo = mid + 1; else hi = mid; }
        return lo;
    }

    private static int UpperBound(double[] sorted, double value)
    {
        int lo = 0, hi = sorted.Length;
        while (lo < hi) { int mid = (lo + hi) / 2; if (sorted[mid] <= value) lo = mid + 1; else hi = mid; }
        return lo;
    }
}
