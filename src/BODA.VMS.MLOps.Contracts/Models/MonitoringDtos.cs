using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Contracts.Models;

/// <summary>
/// 라인에 나간 모델 하나의 상태 (Phase 5 — 모니터링).
/// </summary>
/// <param name="ModelVersionId">우리 레지스트리의 버전</param>
/// <param name="ModelId">그 버전이 속한 모델 계열 — 화면이 상세로 이어 준다</param>
/// <param name="ModelName">모델 계열 이름</param>
/// <param name="Number">버전 번호</param>
/// <param name="Stage">지금 단계</param>
/// <param name="TaskType">작업 유형</param>
/// <param name="Signal">Steady · NotEnoughData · NgRateRose · ConfidenceDropped · InputDrifted</param>
/// <param name="Detail">사람에게 보여 줄 한 줄</param>
/// <param name="BaselineTotal">기준 구간 검사 건수</param>
/// <param name="BaselineNgRate">기준 구간 불량률 0~1</param>
/// <param name="RecentTotal">최근 구간 검사 건수</param>
/// <param name="RecentNgRate">최근 구간 불량률 0~1</param>
/// <param name="PValue">두 불량률 차이가 우연일 확률. 잴 수 없으면 null.</param>
/// <param name="RecentAvgConfidence">최근 구간 DL 신뢰도 평균</param>
/// <param name="RecentConfidenceSamples">그 평균이 몇 건에서 나왔는지</param>
/// <param name="SuggestRetrain">재학습을 권할 만한가. 사람이 정한다 — 자동으로 학습을 걸지 않는다.</param>
/// <param name="SourceJobId">
/// 이 버전을 만든 학습 작업. 있으면 그 설정 그대로 재학습을 열 수 있다.
/// 밖에서 올린 모델은 null 이다 — 그때는 여기서 다시 학습할 수 없고 화면이 그렇게 말한다.
/// </param>
public sealed record ModelHealthDto(
    Guid ModelVersionId,
    Guid ModelId,
    string ModelName,
    int Number,
    ModelStage Stage,
    TaskType TaskType,
    string Signal,
    string Detail,
    int BaselineTotal,
    double BaselineNgRate,
    int RecentTotal,
    double RecentNgRate,
    double? PValue,
    double? RecentAvgConfidence,
    int RecentConfidenceSamples,
    bool SuggestRetrain,
    Guid? SourceJobId);

/// <summary>
/// 모니터링 한 판의 결과.
/// </summary>
/// <param name="Available">
/// 볼 수 있는 상태인가. false 면 <paramref name="Message"/> 가 이유를 말한다 —
/// 주소가 없거나, 운영 웹에 아직 이 API 가 없거나(v1.8.0), 잠깐 닿지 못한 경우다.
/// </param>
/// <param name="Message">사람에게 보여 줄 한 줄</param>
/// <param name="GeneratedAt">언제 본 것인가</param>
/// <param name="Models">모델별 상태</param>
/// <param name="UnmatchedTotal">
/// 우리 모델과 이어지지 않은 검사 건수. 옛 VMS(모델 식별자를 못 싣던 판)이거나
/// DL 을 안 쓴 스텝이다. 이 수가 크면 라인이 아직 옛 판을 쓰고 있다는 뜻이다.
/// </param>
public sealed record ModelMonitorReportDto(
    bool Available,
    string Message,
    DateTime GeneratedAt,
    IReadOnlyList<ModelHealthDto> Models,
    int UnmatchedTotal);

/// <summary>
/// 라인 판정과 사람 판정을 견준 한 줄 — 모델 버전 하나, 또는 어느 모델이 판정했는지 모르는 사진 묶음.
/// </summary>
/// <param name="ModelVersionId">판정한 모델 버전 (사진의 <c>mv:</c> 태그). 모르면 null</param>
/// <param name="NgPhotos">라인이 NG 라고 올린 사진</param>
/// <param name="NgLabeled">그 가운데 사람이 라벨링한 것</param>
/// <param name="Overkill">그 가운데 사람이 보니 양품인 것 (과검)</param>
/// <param name="OverkillRate">과검 비율 (라벨링한 NG 사진 가운데). 라벨링한 것이 없으면 null</param>
/// <param name="OkPhotos">라인이 OK 라고 올린 사진 — 양품의 일부만 표본으로 올라온다</param>
/// <param name="OkLabeled">그 가운데 사람이 라벨링한 것</param>
/// <param name="Escaped">그 가운데 사람이 보니 불량인 것 (미검)</param>
/// <param name="EscapeRate">표본에서 본 미검 비율. 표본이 모자라면 null</param>
/// <param name="EscapeUpperBound">미검 비율이 많아야 얼마인가 (95% 상한). 표본이 모자라면 null</param>
/// <param name="EscapeKnown">미검을 말할 만큼 표본이 있는가. false 면 "없다" 가 아니라 "아직 모른다" 이다</param>
/// <param name="OverkillText">과검을 한 줄로</param>
/// <param name="EscapeText">미검을 한 줄로</param>
public sealed record LineAgreementRowDto(
    Guid? ModelVersionId, Guid? ModelId, string? ModelName, int? Number, ModelStage? Stage,
    int NgPhotos, int NgLabeled, int Overkill, double? OverkillRate,
    int OkPhotos, int OkLabeled, int Escaped, double? EscapeRate, double? EscapeUpperBound, bool EscapeKnown,
    string OverkillText, string EscapeText);

/// <summary>
/// 라인이 올린 사진을 사람이 라벨링한 것으로 본 과검 · 미검. 운영 웹과 무관하게 우리 DB 에서 낸다.
/// </summary>
/// <param name="Days">최근 며칠 치 사진을 봤는가</param>
/// <param name="MinOkSample">미검을 말하기 시작하는 양품 표본 수</param>
public sealed record LineAgreementReportDto(DateTime GeneratedAt, int Days, int MinOkSample, IReadOnlyList<LineAgreementRowDto> Rows);
