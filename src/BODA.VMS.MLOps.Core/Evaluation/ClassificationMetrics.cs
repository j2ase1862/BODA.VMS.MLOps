namespace BODA.VMS.MLOps.Core.Evaluation;

/// <summary>클래스 하나의 성적</summary>
/// <param name="Support">정답이 이 클래스인 사진 수</param>
/// <param name="Predicted">모델이 이 클래스라고 한 사진 수</param>
/// <param name="Correct">둘이 맞은 수</param>
public sealed record ClassStat(string Name, int Support, int Predicted, int Correct)
{
    /// <summary>정밀도 — 모델이 이 클래스라고 한 것 가운데 맞은 비율. 한 번도 그렇게 말하지 않았으면 null (0 이 아니다).</summary>
    public double? Precision => Predicted > 0 ? (double)Correct / Predicted : null;

    /// <summary>재현율 — 실제로 이 클래스인 것 가운데 찾아낸 비율. 그런 사진이 없으면 null.</summary>
    public double? Recall => Support > 0 ? (double)Correct / Support : null;
}

/// <summary>
/// 분류 채점표.
/// </summary>
/// <param name="Classes">행·열의 순서. 모델의 클래스가 먼저, 모델에는 없고 라벨에만 있는 이름이 뒤에 온다.</param>
/// <param name="Confusion">혼동 행렬 — <c>[정답][예측]</c> 장수</param>
public sealed record ClassificationReport(
    IReadOnlyList<string> Classes, int[][] Confusion, int Total, int Correct, IReadOnlyList<ClassStat> PerClass)
{
    public double Accuracy => Total > 0 ? (double)Correct / Total : 0;
}

/// <summary>
/// 분류 모델을 정답 라벨과 견준다 (순수 계산).
///
/// <para>정확도 하나만 보면 안 되는 이유: 양품이 95% 인 사진 묶음에서는 전부 "양품" 이라고만 해도 95% 가 나온다.
/// 그 모델은 불량을 하나도 못 잡는다 — 그것은 클래스별 재현율과 혼동 행렬에서만 보인다.</para>
/// </summary>
public static class ClassificationMetrics
{
    /// <param name="modelClasses">모델이 내는 클래스 (출력 순서)</param>
    /// <param name="items">사진마다 (정답 이름, 예측 이름)</param>
    public static ClassificationReport Build(IReadOnlyList<string> modelClasses, IEnumerable<(string Expected, string Predicted)> items)
    {
        var list = items.ToList();
        var classes = modelClasses.ToList();
        // 라벨에만 있는 이름도 행으로 둔다 — 모델이 낼 수 없는 클래스의 사진은 전부 틀린 것으로 드러나야 한다
        foreach (var name in list.Select(i => i.Expected).Concat(list.Select(i => i.Predicted)))
            if (!classes.Contains(name, StringComparer.Ordinal)) classes.Add(name);

        var index = classes.Select((c, i) => (c, i)).ToDictionary(t => t.c, t => t.i, StringComparer.Ordinal);
        var confusion = new int[classes.Count][];
        for (int i = 0; i < classes.Count; i++) confusion[i] = new int[classes.Count];
        int correct = 0;
        foreach (var (expected, predicted) in list)
        {
            confusion[index[expected]][index[predicted]]++;
            if (string.Equals(expected, predicted, StringComparison.Ordinal)) correct++;
        }

        var perClass = classes.Select((name, i) => new ClassStat(
            name, confusion[i].Sum(), confusion.Sum(row => row[i]), confusion[i][i])).ToList();
        return new ClassificationReport(classes, confusion, list.Count, correct, perClass);
    }
}
