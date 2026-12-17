namespace BODA.VMS.MLOps.Core.Evaluation;

/// <summary>같은 시험 사진으로 채점한 두 버전의 차이</summary>
/// <param name="Compared">두 버전이 함께 채점한 것의 수</param>
/// <param name="Regressed">기준(운영) 버전은 맞혔는데 이 버전이 틀린 것 — 바꾸면 새로 생기는 문제다</param>
/// <param name="Fixed">기준 버전은 틀렸는데 이 버전이 맞힌 것</param>
/// <param name="BothWrong">둘 다 틀린 것</param>
public sealed record ComparisonResult(int Compared, IReadOnlyList<string> Regressed, IReadOnlyList<string> Fixed, int BothWrong)
{
    public int BothRight => Compared - Regressed.Count - Fixed.Count - BothWrong;
}

/// <summary>
/// 후보와 운영을 같은 판 · 같은 분할로 견준다 (순수 계산).
///
/// <para>점수 두 개만 나란히 두면 "97% → 98%" 로 보이고 끝난다. 그런데 그 1%p 가 "틀리던 것 3장을 고치고 맞히던 것 2장을 틀린" 결과일 수 있다.
/// 라인에서 문제가 되는 것은 뒤쪽이다 — 어제까지 잡던 불량을 오늘부터 놓친다. 그래서 채점한 것 하나하나를 짝지어
/// <b>운영은 맞혔는데 이 버전이 틀린 것</b>을 따로 센다.</para>
///
/// <para>채점한 것의 이름(사진, OCR 이면 사진 + 글자 상자)이 같은 것끼리만 견준다. 한쪽에만 있는 것은 세지 않는다 —
/// 같은 판 · 같은 분할이면 생기지 않는 일이다.</para>
/// </summary>
public static class VersionComparison
{
    public static ComparisonResult Compare(
        IEnumerable<(string Key, bool Correct)> candidate, IEnumerable<(string Key, bool Correct)> baseline)
    {
        var mine = new Dictionary<string, bool>(StringComparer.Ordinal);
        foreach (var (key, correct) in candidate) mine[key] = correct;

        var regressed = new List<string>();
        var corrected = new List<string>();
        int compared = 0, bothWrong = 0;
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var (key, theirs) in baseline)
        {
            if (!seen.Add(key) || !mine.TryGetValue(key, out bool ours)) continue;
            compared++;
            if (theirs && !ours) regressed.Add(key);
            else if (!theirs && ours) corrected.Add(key);
            else if (!theirs) bothWrong++;
        }
        return new ComparisonResult(compared, regressed, corrected, bothWrong);
    }
}
