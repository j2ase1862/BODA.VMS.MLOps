namespace BODA.VMS.MLOps.Core.Monitoring;

/// <summary>라인이 올린 사진 한 장 — 라인의 판정과, 그 사진을 사람이 라벨링해 낸 판정</summary>
/// <param name="LineOk">라인의 판정 (사진의 <c>verdict:ok</c> · <c>verdict:ng</c> 태그)</param>
/// <param name="HumanOk">사람의 판정 — 라벨이 정상 클래스면 참. 아직 라벨링하지 않았으면 null</param>
public readonly record struct LinePhoto(bool LineOk, bool? HumanOk);

/// <summary>미검을 어디까지 말할 수 있는가</summary>
public enum EscapeKnowledge
{
    /// <summary>라벨링한 양품 표본이 모자라다. "없다" 가 아니라 "아직 모른다" 이다.</summary>
    Unknown,

    /// <summary>표본에서 한 장도 나오지 않았다 — 그래도 0 이라고 하지 않고 "많아야 얼마" 로 말한다.</summary>
    NoneSeen,

    /// <summary>표본에서 나왔다.</summary>
    Seen,
}

/// <summary>
/// 라인 판정과 사람 판정을 견준 결과 (모델 버전 하나, 또는 모델을 모르는 사진 묶음).
/// </summary>
/// <param name="NgPhotos">라인이 NG 라고 올린 사진</param>
/// <param name="NgLabeled">그 가운데 사람이 라벨링한 것</param>
/// <param name="Overkill">그 가운데 사람이 보니 양품인 것 (과검)</param>
/// <param name="OkPhotos">라인이 OK 라고 올린 사진 — 양품의 일부만 표본으로 올라온다</param>
/// <param name="OkLabeled">그 가운데 사람이 라벨링한 것</param>
/// <param name="Escaped">그 가운데 사람이 보니 불량인 것 (미검)</param>
/// <param name="Escape">미검을 어디까지 말할 수 있는가</param>
/// <param name="EscapeUpperBound">미검 비율이 많아야 얼마인가 (95% 신뢰 상한, 0~1). 표본이 모자라면 null</param>
public sealed record LineAgreementResult(
    int NgPhotos, int NgLabeled, int Overkill, int OkPhotos, int OkLabeled, int Escaped,
    EscapeKnowledge Escape, double? EscapeUpperBound)
{
    /// <summary>과검 비율 — 라벨링한 NG 사진 가운데 사람이 보니 양품인 비율. 라벨링한 것이 없으면 null</summary>
    public double? OverkillRate => NgLabeled > 0 ? (double)Overkill / NgLabeled : null;

    /// <summary>표본에서 본 미검 비율 — 라벨링한 양품 표본 가운데 사람이 보니 불량인 비율. 표본이 모자라면 null</summary>
    public double? EscapeRate => Escape == EscapeKnowledge.Unknown ? null : (double)Escaped / OkLabeled;
}

/// <summary>
/// 라인 판정과 사람 판정 견주기 (순수 계산) — 모니터링의 불량률이 정답률이 아니라는 문제를 푸는 조각.
///
/// <para>불량률이 올랐다는 것만으로는 모델이 나빠졌는지 실제로 불량이 늘었는지 알 수 없다. 라인이 올린 사진을 사람이 라벨링하면
/// 그 사진에 대해서는 정답이 생긴다 — 그때 비로소 "라인이 틀렸다" 를 말할 수 있다.</para>
///
/// <para><b>과검과 미검은 믿을 수 있는 정도가 다르다.</b> NG 사진은 전부 올라오므로 과검은 본 그대로다 (라벨링한 것에 한해).
/// 양품은 표본(보통 200 장에 한 장)만 올라온다. 그래서 미검은 표본에서 본 비율로 어림하고, 표본에서 한 장도 안 나왔어도
/// 0 이라고 하지 않는다 — "많아야 얼마" 로 말한다. 표본이 <see cref="MinOkSample"/> 장에 못 미치면 "아직 모른다" 이다.</para>
///
/// <para><b>이 값으로 모델을 자동으로 내리거나 학습을 걸지 않는다.</b> 사람이 본다.</para>
/// </summary>
public static class LineAgreement
{
    /// <summary>
    /// 미검을 말하기 시작하는 양품 표본 수. 이보다 적으면 한 장도 안 나왔어도 "많아야 11%" 밖에 못 말한다 —
    /// 그런 숫자는 안심시키기만 하고 알려 주는 것이 없다.
    /// </summary>
    public const int MinOkSample = 30;

    public static LineAgreementResult Evaluate(IEnumerable<LinePhoto> photos)
    {
        int ngPhotos = 0, ngLabeled = 0, overkill = 0, okPhotos = 0, okLabeled = 0, escaped = 0;
        foreach (var p in photos)
        {
            if (p.LineOk)
            {
                okPhotos++;
                if (p.HumanOk is not { } humanOk) continue;
                okLabeled++;
                if (!humanOk) escaped++;
            }
            else
            {
                ngPhotos++;
                if (p.HumanOk is not { } humanOk) continue;
                ngLabeled++;
                if (humanOk) overkill++;
            }
        }

        var knowledge = okLabeled < MinOkSample ? EscapeKnowledge.Unknown : escaped == 0 ? EscapeKnowledge.NoneSeen : EscapeKnowledge.Seen;
        return new LineAgreementResult(ngPhotos, ngLabeled, overkill, okPhotos, okLabeled, escaped, knowledge,
            knowledge == EscapeKnowledge.Unknown ? null : UpperBound(escaped, okLabeled));
    }

    /// <summary>
    /// n 장 가운데 k 장에서 나왔을 때, 실제 비율이 많아야 얼마인가 (Wilson 구간의 95% 상한).
    /// k 가 0 이어도 0 이 아니다 — 30 장에서 한 장도 안 나왔다면 "많아야 11%" 다.
    /// </summary>
    public static double UpperBound(int k, int n)
    {
        if (n <= 0) return 1;
        const double z = 1.959964;
        double p = (double)k / n, z2 = z * z;
        double center = p + z2 / (2 * n);
        double margin = z * Math.Sqrt(p * (1 - p) / n + z2 / (4.0 * n * n));
        return Math.Min(1, (center + margin) / (1 + z2 / n));
    }

    /// <summary>과검을 한 줄로</summary>
    public static string DescribeOverkill(LineAgreementResult r)
    {
        if (r.NgPhotos == 0) return "라인이 올린 NG 사진이 없습니다";
        if (r.NgLabeled == 0) return $"NG 사진 {r.NgPhotos}장을 아직 라벨링하지 않았습니다";
        return $"라벨링한 NG 사진 {r.NgLabeled}장 가운데 {r.Overkill}장이 사람이 보니 양품 ({r.OverkillRate:P0})" +
               (r.NgLabeled < r.NgPhotos ? $" — 라벨링하지 않은 NG 사진 {r.NgPhotos - r.NgLabeled}장" : "");
    }

    /// <summary>미검을 한 줄로 — 표본에서 본 것과, 그것으로 말할 수 있는 데까지</summary>
    public static string DescribeEscape(LineAgreementResult r) => r.Escape switch
    {
        EscapeKnowledge.Unknown when r.OkPhotos == 0 => "양품 표본이 올라오지 않았습니다 — 미검은 아직 모릅니다",
        EscapeKnowledge.Unknown =>
            $"아직 모릅니다 — 라벨링한 양품 표본이 {r.OkLabeled}장입니다 ({MinOkSample}장부터 말할 수 있습니다" +
            (r.OkPhotos > r.OkLabeled ? $", 라벨링하지 않은 표본 {r.OkPhotos - r.OkLabeled}장" : "") + ")",
        EscapeKnowledge.NoneSeen =>
            $"양품 표본 {r.OkLabeled}장에서 불량이 나오지 않았습니다 — 그래도 0 은 아닙니다. 많아야 {r.EscapeUpperBound:P1}",
        _ => $"양품 표본 {r.OkLabeled}장 가운데 {r.Escaped}장이 사람이 보니 불량 ({r.EscapeRate:P1}, 많아야 {r.EscapeUpperBound:P1})",
    };
}
