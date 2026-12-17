namespace BODA.VMS.MLOps.Core.Domain;

/// <summary>라인 하나가 모델 참조 하나에 대해 지금 어떤 상태인가 (배포 현황 화면)</summary>
public enum DeploymentState
{
    /// <summary>라인이 마지막으로 받아 간 버전이 그 참조가 지금 가리키는 버전이다.</summary>
    UpToDate,

    /// <summary>
    /// 그 참조가 가리키는 버전이 바뀌었는데 라인은 아직 예전 것을 들고 있다 — 승격한 뒤 라인이 레시피를 다시 열지 않았다.
    /// 라인은 레시피를 열 때만 참조를 다시 푼다.
    /// </summary>
    Behind,

    /// <summary>
    /// 라인이 다음에 물으면 서버가 내주지 않는다 — 받아 갈 버전이 없거나(운영에서 내리고 새 버전을 올리지 않았다 · 고정한 버전을 지웠다),
    /// 고정한 버전이 후보·폐기 단계가 됐다. 그때부터 그 모델을 쓰는 검사 도구는 불합격이다.
    /// </summary>
    WillBeRefused,

    /// <summary>라인이 마지막으로 물었을 때 서버가 내주지 않았다.</summary>
    Refused,
}

/// <summary>
/// 배포 현황의 판단 규칙. 화면이나 서비스에서 따로 판단하지 않는다 — 라인이 무엇을 받는지는
/// <see cref="ModelStageExtensions.IsDeployable"/> 과 이 규칙 두 곳이 정한다.
/// </summary>
public static class DeploymentStatus
{
    /// <param name="lastWasRefusal">라인의 마지막 요청이 거절이었나</param>
    /// <param name="deliveredVersionId">라인이 마지막으로 풀어 간 버전 (거절만 있었으면 null)</param>
    /// <param name="targetVersionId">그 참조가 지금 가리키는 버전 (그 단계에 버전이 없거나 그 번호가 없으면 null)</param>
    /// <param name="targetStage">그 버전의 지금 단계</param>
    public static DeploymentState Evaluate(bool lastWasRefusal, Guid? deliveredVersionId, Guid? targetVersionId, ModelStage? targetStage)
    {
        if (lastWasRefusal) return DeploymentState.Refused;
        if (targetVersionId is null || targetStage is not { } stage || !stage.IsDeployable()) return DeploymentState.WillBeRefused;
        return targetVersionId == deliveredVersionId ? DeploymentState.UpToDate : DeploymentState.Behind;
    }

    /// <summary>
    /// 라인이 달라고 한 것("production" · "staging" · "v3")을 읽는다. 단계면 Stage 가, 번호면 Number 가 채워진다.
    /// 읽을 수 없으면 둘 다 null (옛 기록이거나 라인이 따라갈 수 없는 단계를 물은 것).
    /// </summary>
    public static (ModelStage? Stage, int? Number) ParseAsked(string? asked)
    {
        if (string.IsNullOrWhiteSpace(asked)) return (null, null);
        var text = asked.Trim();
        if ((text[0] is 'v' or 'V') && int.TryParse(text.AsSpan(1), out var number) && number > 0) return (null, number);
        return Enum.TryParse<ModelStage>(text, ignoreCase: true, out var stage) ? (stage, null) : (null, null);
    }
}
