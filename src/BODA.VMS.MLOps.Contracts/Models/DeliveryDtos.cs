using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Contracts.Models;

/// <summary>
/// 라인 PC 가 모델을 받아 간 기록 한 줄.
///
/// <para>감사 로그(Delivery 범주)를 화면에서 읽기 좋게 편 것이다. 사고가 났을 때 "그 라인이 그때 어느
/// 버전을 쓰고 있었나" 에 답하기 위한 것으로, 예전에는 라인의 마지막 접속 시각으로만 간접 추정할 수
/// 있었다.</para>
/// </summary>
/// <param name="At">받아 간 시각 (UTC)</param>
/// <param name="Action">Resolved = 어느 버전인지 물어본 것, Downloaded = 파일을 실제로 받아 간 것,
/// Refused = 달라고 했지만 내주지 않은 것 (그 버전이 후보·Retired 단계였다)</param>
/// <param name="LineId">라인 식별자. 라인 토큰이 아닌 주체(엔지니어가 직접 받은 경우 등)면 비어 있다</param>
/// <param name="Actor">요청 주체 이름 (라인 토큰이면 라인 계정 이름)</param>
/// <param name="ModelVersionId">받아 간 모델 버전</param>
/// <param name="Number">그 버전의 번호 (v3 의 3)</param>
/// <param name="Stage">물어본 시점의 스테이지 (Resolved · Refused 에 있다)</param>
/// <param name="Asked">라인이 무엇을 달라고 했는지 — "production" · "staging" · "v3" (Resolved · Refused 에 있다)</param>
public sealed record ModelDeliveryDto(
    DateTime At,
    string Action,
    string? LineId,
    string Actor,
    Guid ModelVersionId,
    int? Number,
    string? Stage,
    string? Asked);

/// <summary>
/// 배포 현황 한 줄 — 라인 하나가 모델 참조 하나로 무엇을 받아 갔고, 지금 그 참조가 무엇을 가리키는가.
///
/// <para>사람이 적는 기록이 아니다. 라인이 참조를 풀고 파일을 받을 때 남는 배포 기록(감사 로그 Delivery)에서 만든다 —
/// 그래서 "라인이 실제로 무엇을 쓰고 있나" 에 답한다. 라인은 레시피를 열 때만 참조를 다시 풀므로,
/// 승격한 뒤 라인이 따라왔는지(<c>upToDate</c>) 아직인지(<c>behind</c>)가 여기서 보인다.</para>
/// </summary>
/// <param name="LineId">라인 식별자. 라인 토큰이 아닌 주체가 물었으면 그 주체 이름</param>
/// <param name="Asked">라인이 달라고 한 것 — "production" · "staging" · "v3". 레시피에 적힌 참조의 꼬리와 같다</param>
/// <param name="DeliveredVersionId">라인이 마지막으로 풀어 간 버전. 거절만 있었으면 null</param>
/// <param name="DeliveredStage">그 버전의 지금 단계 (받아 간 뒤에 바뀌었을 수 있다)</param>
/// <param name="ResolvedAt">마지막으로 그 버전이라고 답해 준 때</param>
/// <param name="DownloadedAt">그 버전의 파일을 실제로 받아 간 때. 캐시에 이미 있어 받지 않았으면 예전 시각이거나 null</param>
/// <param name="TargetVersionId">그 참조가 지금 가리키는 버전. 내줄 것이 없으면 null</param>
/// <param name="RefusedAt">마지막 요청이 거절이었으면 그때</param>
/// <param name="Detail">사람에게 보여 줄 한 줄 — 무엇을 하면 되는지까지</param>
public sealed record DeploymentRowDto(
    string LineId, Guid ModelId, string ModelName, TaskType TaskType, string Asked,
    Guid? DeliveredVersionId, int? DeliveredNumber, ModelStage? DeliveredStage,
    DateTime? ResolvedAt, DateTime? DownloadedAt,
    Guid? TargetVersionId, int? TargetNumber, ModelStage? TargetStage,
    DeploymentState State, DateTime? RefusedAt, string Detail);

/// <param name="Since">이 시각 뒤의 배포 기록에서 만들었다</param>
public sealed record DeploymentReportDto(DateTime GeneratedAt, DateTime Since, IReadOnlyList<DeploymentRowDto> Rows);
