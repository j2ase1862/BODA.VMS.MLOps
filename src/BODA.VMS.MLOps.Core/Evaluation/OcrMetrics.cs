namespace BODA.VMS.MLOps.Core.Evaluation;

/// <summary>헷갈린 글자 쌍 — 정답은 <see cref="Expected"/> 인데 <see cref="Read"/> 로 읽은 횟수</summary>
public sealed record CharConfusion(string Expected, string Read, int Count);

/// <summary>OCR 채점표</summary>
/// <param name="Lines">채점한 줄 수</param>
/// <param name="Correct">글자가 그대로 같은 줄 수</param>
/// <param name="Unread">한 글자도 읽지 못한 줄 수</param>
/// <param name="Characters">정답 글자 수의 합</param>
/// <param name="CharErrors">편집 거리의 합 (바꿈 · 빠뜨림 · 더 읽음)</param>
/// <param name="Confusions">자주 헷갈린 글자 쌍 (많은 순)</param>
public sealed record OcrReport(
    int Lines, int Correct, int Unread, int Characters, int CharErrors, IReadOnlyList<CharConfusion> Confusions)
{
    /// <summary>줄 정확도 — 한 글자라도 다르면 그 줄은 틀린 것이다 (S/N 은 한 글자 차이가 다른 부품이다)</summary>
    public double LineAccuracy => Lines > 0 ? (double)Correct / Lines : 0;

    /// <summary>글자 오류율 — 편집 거리 ÷ 정답 글자 수. 줄 정확도가 낮을 때 "거의 다 읽는데 한두 글자" 인지 "통째로 못 읽는지" 를 가른다.</summary>
    public double CharErrorRate => Characters > 0 ? (double)CharErrors / Characters : 0;
}

/// <summary>
/// OCR 인식 모델을 정답 글자와 견준다 (순수 계산).
/// 글자는 앞뒤 공백만 떼고 그대로 견준다 — 대소문자 · 가운데 공백 · <c>0</c>/<c>O</c> 를 너그럽게 맞추면 정확도가 부풀려진다
/// (<see cref="Inference.OcrRecognition.Matches"/> 와 같은 규칙).
/// </summary>
public static class OcrMetrics
{
    /// <summary>못 읽었거나 더 읽은 자리를 헷갈린 쌍에 적을 때 쓰는 표시</summary>
    public const string Nothing = "∅";

    public static OcrReport Build(IEnumerable<(string Expected, string Read)> lines, int topConfusions = 20)
    {
        int count = 0, correct = 0, unread = 0, characters = 0, errors = 0;
        var pairs = new Dictionary<(string, string), int>();
        foreach (var (expectedRaw, readRaw) in lines)
        {
            string expected = expectedRaw.Trim(), read = readRaw.Trim();
            count++;
            characters += expected.Length;
            if (read.Length == 0 && expected.Length > 0) unread++;
            if (string.Equals(expected, read, StringComparison.Ordinal)) { correct++; continue; }

            foreach (var (e, r) in Align(expected, read))
            {
                errors++;
                // 통째로 못 읽은 줄의 글자를 하나하나 "빠뜨림" 으로 세면 표가 그것으로 덮인다 — 그 줄은 Unread 로 따로 센다
                if (read.Length == 0) continue;
                var key = (e ?? Nothing, r ?? Nothing);
                pairs[key] = pairs.GetValueOrDefault(key) + 1;
            }
        }

        var top = pairs.OrderByDescending(p => p.Value).ThenBy(p => p.Key.Item1, StringComparer.Ordinal).ThenBy(p => p.Key.Item2, StringComparer.Ordinal)
            .Take(topConfusions).Select(p => new CharConfusion(p.Key.Item1, p.Key.Item2, p.Value)).ToList();
        return new OcrReport(count, correct, unread, characters, errors, top);
    }

    /// <summary>두 글자열의 편집 거리 (Levenshtein — 바꿈 · 빠뜨림 · 더 읽음이 각각 1)</summary>
    public static int EditDistance(string expected, string read) => Align(expected, read).Count;

    /// <summary>
    /// 어긋난 자리들 — (정답 글자, 읽은 글자). 빠뜨린 글자는 읽은 쪽이 null, 더 읽은 글자는 정답 쪽이 null.
    /// 길이가 곧 편집 거리다.
    /// </summary>
    public static List<(string? Expected, string? Read)> Align(string expected, string read)
    {
        int n = expected.Length, m = read.Length;
        var d = new int[n + 1, m + 1];
        for (int i = 0; i <= n; i++) d[i, 0] = i;
        for (int j = 0; j <= m; j++) d[0, j] = j;
        for (int i = 1; i <= n; i++)
            for (int j = 1; j <= m; j++)
                d[i, j] = Math.Min(Math.Min(d[i - 1, j] + 1, d[i, j - 1] + 1),
                    d[i - 1, j - 1] + (expected[i - 1] == read[j - 1] ? 0 : 1));

        var ops = new List<(string?, string?)>();
        for (int i = n, j = m; i > 0 || j > 0;)
        {
            if (i > 0 && j > 0 && expected[i - 1] == read[j - 1] && d[i, j] == d[i - 1, j - 1]) { i--; j--; }
            else if (i > 0 && j > 0 && d[i, j] == d[i - 1, j - 1] + 1) { ops.Add((expected[i - 1].ToString(), read[j - 1].ToString())); i--; j--; }
            else if (i > 0 && d[i, j] == d[i - 1, j] + 1) { ops.Add((expected[i - 1].ToString(), null)); i--; }
            else { ops.Add((null, read[j - 1].ToString())); j--; }
        }
        ops.Reverse();
        return ops;
    }
}
