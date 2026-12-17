using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Contracts.Datasets;

// ───────────── 데이터셋 ─────────────

public sealed record CreateDatasetRequest(string Name, TaskType TaskType, string[] Classes, string? Description = null);

/// <param name="AddClasses">
/// 클래스 목록 끝에 덧붙일 이름. 이름 바꾸기·순서 바꾸기·지우기는 없다 — 이미 뜬 판과 학습한 모델이
/// 그 순서를 쥐고 있어, 바꾸면 재현이 깨지거나 라벨이 한 칸 밀린다 (개발 문서 §5.5 2번).
/// </param>
public sealed record UpdateDatasetRequest(string? Name = null, string? Description = null, bool? IsArchived = null, string[]? AddClasses = null);

public sealed record DatasetDto(
    Guid Id, string Name, TaskType TaskType, string[] Classes, string? Description,
    string CreatedBy, DateTime CreatedAt, bool IsArchived, DatasetStatsDto? Stats);

public sealed record DatasetStatsDto(
    int ImageCount, int Labeled, int Reviewed, int Unlabeled, int AnnotationCount,
    int TrainCount, int ValCount, int TestCount, Dictionary<string, int> PerClass);

// ───────────── 이미지 풀 ─────────────

public sealed record ImageDto(
    Guid Id, string Sha256, string FileName, string ContentType, int Width, int Height, long SizeBytes,
    ImageSource Source, string? LineId, string? InspectionId, string[] Tags, string? PerceptualHash,
    DateTime? CapturedAt, string CreatedBy, DateTime CreatedAt,
    string ThumbnailUrl, string ViewUrl, string OriginalUrl,
    /// <summary>데이터셋 범위로 조회했을 때만 채워진다</summary>
    LabelStatus? LabelStatus = null, DatasetSplit? Split = null, int? AnnotationCount = null, string? LockedBy = null,
    /// <summary>
    /// 격자에서 썸네일 위에 라벨을 겹쳐 그리기 위한 것. 데이터셋 범위 조회에서만 채워진다.
    /// 좌표가 정규화라 썸네일 크기에 그대로 얹을 수 있다.
    /// </summary>
    IReadOnlyList<AnnotationDto>? Annotations = null,
    /// <summary>
    /// 흐림·노출 지표. 사람이 걸러 볼 후보를 좁히는 데 쓴다 — 이 값으로 자동으로 버리지 않는다.
    /// 이 값이 생기기 전에 올라온 이미지는 null 이다.
    /// </summary>
    ImageQualityDto? Quality = null,
    /// <summary>ROI 로 잘라 만든 사진이면 그 원본. 원본이 지워졌으면 null 이다.</summary>
    Guid? SourceImageId = null,
    /// <summary>잘라낸 자리 (원본 기준 정규화 x,y,w,h). 자른 사진에만 있다.</summary>
    double[]? Roi = null);

/// <summary>
/// 이미지 한 장의 품질 지표.
///
/// <para>
/// <see cref="Sharpness"/> 는 축소본(긴 변 2048 이하) 기준 라플라시안 분산이라 <b>절대값에 뜻이 없다</b>.
/// 무늬가 촘촘한 부품은 흐려도 크고, 매끈한 도장면은 또렷해도 작다. 같은 라인·같은 배율의
/// 사진들 사이에서 상대적으로 낮은 것을 찾는 데만 쓴다.
/// </para>
/// </summary>
public sealed record ImageQualityDto(
    double Sharpness,
    double MeanLuma,
    double ClippedDarkRatio,
    double ClippedBrightRatio)
{
    /// <summary>날아간 화소 비율 (어두운 쪽 + 밝은 쪽)</summary>
    public double ClippedRatio => ClippedDarkRatio + ClippedBrightRatio;
}

public sealed record ImagePageDto(IReadOnlyList<ImageDto> Items, int Total, int Skip, int Take);

/// <summary>업로드 결과. 같은 파일이면 created=false 로 기존 레코드를 돌려준다.</summary>
public sealed record ImageUploadResultDto(ImageDto Image, bool Created, string? NearDuplicateOf);

public sealed record ImageUploadBatchDto(IReadOnlyList<ImageUploadResultDto> Results, int Created, int Duplicates, string[] Errors);

public sealed record TagImagesRequest(Guid[] ImageIds, string[]? Add = null, string[]? Remove = null);

/// <summary>
/// 고른 사진들을 같은 자리로 잘라 새 사진으로 담는다.
/// 좌표는 어디서나 그렇듯 0~1 정규화라, 해상도가 다른 사진에도 같은 ROI 를 쓸 수 있다.
/// </summary>
/// <param name="DatasetId">잘라낸 사진을 바로 담을 데이터셋. 없으면 수집 사진에만 쌓인다.</param>
public sealed record CropImagesRequest(
    Guid[] ImageIds, double X, double Y, double W, double H,
    Guid? DatasetId = null, DatasetSplit Split = DatasetSplit.Train);

/// <summary>사진 한 장의 자르기 결과. 실패한 장만 <paramref name="Error"/> 가 찬다.</summary>
public sealed record CropResultDto(Guid SourceImageId, string SourceFileName, ImageDto? Image, bool Created, string? Error);

/// <param name="Created">새로 만들어진 장수</param>
/// <param name="Merged">잘라낸 결과가 이미 있던 사진과 같아 한 벌로 합쳐진 장수</param>
/// <param name="AddedToDataset">데이터셋에 새로 담긴 장수</param>
public sealed record CropImagesResultDto(
    IReadOnlyList<CropResultDto> Results, int Created, int Merged, int Failed, int AddedToDataset);

public sealed record DeleteImagesRequest(Guid[] ImageIds);

public sealed record DuplicateGroupDto(IReadOnlyList<ImageDto> Images);

// ───────────── 데이터셋 구성 ─────────────

public sealed record AddImagesRequest(Guid[] ImageIds, DatasetSplit Split = DatasetSplit.Train);

public sealed record SetSplitRequest(Guid[] ImageIds, DatasetSplit Split);

/// <summary>
/// 비율로 나눈다. 나머지(1 − 학습 − 검증)가 시험이다. 기본은 70/15/15 —
/// 시험이 0 이면 모델을 채점할, 학습 때 보지 않은 사진이 한 장도 없다.
/// </summary>
public sealed record AutoSplitRequest(double TrainRatio = 0.7, double ValRatio = 0.15);

/// <summary>
/// 자동 분할의 결과. 분할별 장수는 데이터셋 전체의 지금 모습이고, <see cref="Assigned"/> 가 이번에 나눈 장수다.
/// </summary>
/// <param name="Locked">이미 판에 담겨 굳은 사진 — 건드리지 않았다</param>
public sealed record AutoSplitResultDto(int Train, int Val, int Test, int Assigned, int Locked);

/// <param name="Changed">분할을 바꾼 장수</param>
/// <param name="KeptHeldOut">시험으로 굳어 있어 옮기지 않은 장수</param>
/// <param name="KeptLearned">학습·검증에 쓴 적이 있어 시험으로 옮기지 않은 장수</param>
public sealed record SetSplitResultDto(int Changed, int KeptHeldOut, int KeptLearned);

// ───────────── 라벨링 ─────────────

/// <summary>좌표는 0~1 정규화. 도형에 따라 쓰는 필드가 다르다.</summary>
public sealed record AnnotationDto(
    AnnotationShape Shape,
    string ClassName,
    double? X = null, double? Y = null, double? W = null, double? H = null,
    double[][]? Points = null,
    string? Text = null);

public sealed record ImageLabelsDto(
    Guid DatasetId, Guid ImageId, IReadOnlyList<AnnotationDto> Annotations,
    LabelStatus Status, string? LockedBy, DateTime? LockExpiresAt, bool LockedByMe,
    string? LabeledBy, DateTime? LabeledAt, string? ReviewedBy, DateTime? ReviewedAt);

public sealed record SaveLabelsRequest(IReadOnlyList<AnnotationDto> Annotations, bool MarkLabeled = false);

public sealed record ReviewRequest(bool Approved);

/// <summary>격자에서 고른 이미지를 한꺼번에 승인한다. 반려는 한 장씩만 한다 — 왜 돌려보내는지 그 사진을 보고 정해야 해서.</summary>
public sealed record ApproveImagesRequest(Guid[] ImageIds);

/// <param name="Approved">이번에 승인한 장수</param>
/// <param name="AlreadyReviewed">이미 검토 완료여서 그대로 둔 장수</param>
/// <param name="Unlabeled">라벨이 없어 건너뛴 장수</param>
/// <param name="LockedByOthers">다른 사람이 라벨링 중이라 건너뛴 장수</param>
public sealed record ApproveImagesResultDto(int Approved, int AlreadyReviewed, int Unlabeled, int LockedByOthers);

public sealed record NextImageDto(Guid? ImageId);

/// <summary>
/// 라벨링 화면이 한 번에 받아 가는 자리표. 앞뒤로 넘길 이미지와 남은 일이 함께 있어야
/// "다음이 없다" 가 끝난 것인지 막힌 것인지 화면이 말할 수 있다.
/// </summary>
/// <param name="Total">데이터셋에 담긴 이미지 수</param>
/// <param name="Labeled">Labeled·Reviewed 인 이미지 수</param>
/// <param name="Position">지금 이미지가 목록에서 몇 번째인지 (1부터, 모르면 0)</param>
/// <param name="Previous">목록 순서로 앞 이미지 (라벨 상태와 무관)</param>
/// <param name="Next">목록 순서로 뒤 이미지 (라벨 상태와 무관)</param>
/// <param name="NextToLabel">아직 라벨이 남은 다음 이미지 — 없으면 다 끝난 것이다</param>
public sealed record LabelQueueDto(
    int Total, int Labeled, int Position, Guid? Previous, Guid? Next, Guid? NextToLabel);

/// <summary>
/// 고른 사진 안에서만 오가는 자리표. <see cref="LabelQueueDto"/> 의 숫자와 앞뒤가 모두 범위 기준이 된다.
/// </summary>
/// <param name="Current">지금 이미지 (막 들어왔으면 없음)</param>
/// <param name="Scope">[라벨링 시작] 을 누를 때 격자에서 고르거나 거른 사진. 없으면 데이터셋 전체</param>
public sealed record LabelQueueRequest(Guid? Current, IReadOnlyList<Guid>? Scope);

// ───────────── Active Learning ─────────────

/// <summary>후보 모델이 한 장에 대해 내놓은 것. 사람이 손댄 이미지에는 채우지 않는다.</summary>
public sealed record PrefillImageDto(
    Guid ImageId,
    IReadOnlyList<AnnotationDto> Annotations,
    /// <summary>
    /// 이 이미지가 얼마나 애매한지 (클수록 애매하다). 라벨링 큐가 이 값이 큰 것부터 내보낸다.
    /// 척도는 모델마다 다르므로 서버는 값을 해석하지 않고 순서에만 쓴다.
    /// </summary>
    double? Uncertainty = null);

public sealed record PrefillRequest(IReadOnlyList<PrefillImageDto> Images);

public sealed record PrefillResultDto(int Filled, int Received);

/// <summary>후보 모델로 미라벨 이미지를 훑어 초기 라벨과 불확실도를 채운다.</summary>
public sealed record PrelabelRequest(
    Guid ModelVersionId,
    /// <summary>이보다 낮은 확신도는 버린다. 낮추면 더 많이 붙지만 사람이 지울 것도 늘어난다.</summary>
    double Confidence = 0.25,
    /// <summary>한 번에 훑을 이미지 수. 남으면 다시 부르면 된다.</summary>
    int MaxImages = 200,
    /// <summary>이 사진들만 채운다 (새 사진 훑기에서 골라 담은 것). 비우면 미라벨 전부가 대상이다.</summary>
    Guid[]? ImageIds = null);

/// <summary>
/// 새 사진 훑기 (Active Learning, 개발 문서 §5.4·§5.5 4번) — 데이터셋에 아직 없는 수집 사진을 후보 모델로 훑어,
/// 모델이 가장 자신 없어 한 사진부터 보여 준다. 사람이 골라 담아야 데이터셋에 들어간다.
/// </summary>
public sealed record ActiveLearningScanRequest(
    Guid ModelVersionId,
    /// <summary>수집 경로로 좁힌다 (라인 NG · 직접 올림). 비우면 전부.</summary>
    ImageSource? Source = null,
    string? Tag = null,
    /// <summary>이미지 풀에서 몇 장 건너뛸지 — 다음 묶음을 훑을 때 앞 결과의 NextSkip 을 넣는다.</summary>
    int Skip = 0,
    int Take = 60);

/// <param name="MaxScore">가장 높은 후보 점수. 후보가 없으면 null — 모델이 그 사진에서 아무것도 못 본 것이다.</param>
/// <param name="Uncertainty">얼마나 애매한가 (0~1, 클수록 애매) — 이 순서로 늘어놓는다. 검출 · 분할은 최고 점수에서 나온다</param>
/// <param name="Verdict">검출이 아닌 유형에서 모델의 답을 한 줄로 (분류: 1위 · 2위 클래스, 이상탐지: 점수와 판정). 검출 · 분할은 null — 화면이 상자로 말한다</param>
public sealed record ActiveLearningItemDto(
    ImageDto Image, double? MaxScore, IReadOnlyList<TryDetectionDto> Detections, string? Error = null,
    double Uncertainty = 1, string? Verdict = null);

/// <param name="Items">모델이 자신 없어 한 순서 — 후보 없음, 그다음 최고 점수가 낮은 순. 이번 묶음 안에서의 순서다.</param>
/// <param name="NextSkip">다음 묶음을 훑을 때 넣을 Skip. PoolTotal 이상이면 더 없다.</param>
public sealed record ActiveLearningScanResultDto(
    Guid ModelVersionId, string[] ModelClasses, double ScoreFloor,
    int Scanned, int PoolTotal, int NextSkip, IReadOnlyList<ActiveLearningItemDto> Items, long ElapsedMs,
    TaskType TaskType = TaskType.Detection);

public sealed record PrelabelResultDto(
    /// <summary>대상으로 고른 미라벨 이미지 수</summary>
    int Considered,
    /// <summary>실제로 추론을 마친 수</summary>
    int Inferred,
    /// <summary>라벨을 채운 이미지 수 (사람이 손댄 것은 제외된다)</summary>
    int Filled,
    /// <summary>읽지 못해 건너뛴 수</summary>
    int Skipped,
    /// <summary>붙인 라벨 개수 합계</summary>
    int Annotations,
    string? Message = null);

// ───────────── 스냅샷 ─────────────

public sealed record CreateSnapshotRequest(
    string? Name = null,
    /// <summary>라벨이 없는 이미지도 담는다. 검출에서 배경 샘플로 쓸 때만 켠다.</summary>
    bool IncludeUnlabeled = false,
    /// <summary>검토를 마친 이미지만 담는다.</summary>
    bool ReviewedOnly = false);
