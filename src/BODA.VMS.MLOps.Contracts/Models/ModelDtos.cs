using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Contracts.Models;

public sealed record CreateModelRequest(string Name, TaskType TaskType, string[] Classes, string? Description = null);

public sealed record UpdateModelRequest(string? Name = null, string? Description = null, bool? IsArchived = null);

public sealed record ModelVersionSummary(Guid Id, int Number, ModelStage Stage, ModelFormat Format, string Sha256, DateTime CreatedAt);

public sealed record ModelDto(
    Guid Id, string Name, TaskType TaskType, string[] Classes, string? Description,
    string CreatedBy, DateTime CreatedAt, bool IsArchived,
    ModelVersionSummary? LatestVersion, ModelVersionSummary? ProductionVersion, int VersionCount);

/// <summary>multipart 'meta' 파트 (Phase 1 §5) — ONNX 메타데이터가 부족할 때 보충</summary>
public sealed record VersionUploadMeta(
    string[]? Classes = null,
    int? InputSize = null,
    string? License = null,
    string? Notes = null,
    Dictionary<string, double>? Metrics = null);

public sealed record ModelVersionDto(
    Guid Id, Guid ModelId, int Number, string Sha256, long SizeBytes, ModelFormat Format, int? InputSize,
    string[] Classes, Dictionary<string, string> Metadata, Dictionary<string, double> Metrics,
    VersionSource Source, Guid? TrainingJobId, string? License, ModelStage Stage,
    string? StageChangedBy, DateTime? StageChangedAt, string? Notes, string CreatedBy, DateTime CreatedAt,
    string? ValidationStatus, string[] Warnings, IReadOnlyList<StageHistoryDto>? StageHistory = null);

public sealed record StageHistoryDto(ModelStage FromStage, ModelStage ToStage, string ChangedBy, DateTime ChangedAt, string? Reason);

public sealed record PromoteRequest(ModelStage Stage, string? Reason = null, bool ConfirmLicense = false);

/// <summary>라인 PC 의 model:// 참조 해석 응답 (Phase 1 §5 resolve)</summary>
public sealed record ResolveResponse(Guid ModelId, Guid ModelVersionId, int Number, string Sha256, long SizeBytes, ModelStage Stage, string ArtifactUrl);

/// <summary>
/// 모델 돌려 보기 (개발 문서 §5.5 3번) — 고른 사진에 그 버전을 돌린다. 승격하는 사람이 지표 숫자만 보고 누르지 않게.
/// 결과는 <see cref="TryModelResultDto.ScoreFloor"/> 까지 담아 보내므로 신뢰도 문턱은 화면이 바로 바꾼다.
/// </summary>
/// <param name="DatasetId">
/// 사진을 고른 데이터셋. OCR 에서만 쓴다 — 인식 모델은 글자 줄 하나를 받으므로, 그 데이터셋에서 사람이 그린
/// 글자 상자마다 잘라 읽고 라벨의 글자와 견준다. 주지 않았거나 그 사진에 상자가 없으면 사진 전체를 한 줄로 읽는다
/// (ROI 로 잘라 둔 사진 — 라인 OCR 도구의 [Read ROI as One Line] 과 같다).
/// </param>
public sealed record TryModelRequest(Guid[] ImageIds, Guid? DatasetId = null);

/// <summary>
/// OCR 로 읽은 글자 한 줄. 좌표는 읽은 자리(0~1 정규화) — 라벨 상자이거나 사진 전체다.
/// </summary>
/// <param name="Text">읽은 글자 (앞뒤 공백을 뗀 것). 아무것도 못 읽었으면 빈 문자열</param>
/// <param name="Confidence">0~1 — 낸 글자들의 확률 평균 (라인 OCR 도구의 Confidence/100 과 같은 값)</param>
/// <param name="Expected">그 상자에 사람이 적은 글자. 라벨 없이 사진 전체를 읽었으면 null</param>
public sealed record TryTextDto(double X, double Y, double W, double H, string Text, double Confidence, string? Expected = null);

/// <summary>후보 하나. 좌표는 0~1 정규화 (x, y 는 왼쪽 위)</summary>
/// <param name="Mask">인스턴스 분할의 마스크 — 상자 크기에 맞춰 늘려 겹칠 흰색 + 알파 PNG 의 data URL. 검출은 null.</param>
public sealed record TryDetectionDto(int ClassIndex, string ClassName, double Score, double X, double Y, double W, double H, string? Mask = null);

/// <summary>분류 한 클래스의 확률 (소프트맥스)</summary>
public sealed record TryClassScoreDto(int ClassIndex, string ClassName, double Score);

/// <param name="MaxScore">검출 · 분할: 가장 높은 후보 점수(후보가 없으면 null — 바닥값 아래라 모른다는 뜻). 분류: 1위 확률. 이상탐지: 이상 점수.
/// OCR: 가장 자신 없는 줄의 신뢰도 (라인이 모니터링에 싣는 MinConfidence/100 과 같다). 읽은 줄이 없으면 null.</param>
/// <param name="TopClasses">분류: 확률 상위 클래스(1위부터). 다른 작업은 null.</param>
/// <param name="Heatmap">이상탐지: 이상 맵을 색으로 칠한 PNG 의 data URL (사진 전체에 늘려 겹친다). 맵을 내지 않는 모델은 null.</param>
/// <param name="Texts">OCR: 읽은 줄들 (라벨 상자 순서). 다른 작업은 null.</param>
public sealed record TryImageResultDto(
    Guid ImageId, IReadOnlyList<TryDetectionDto> Detections, double? MaxScore, string? Error = null,
    IReadOnlyList<TryClassScoreDto>? TopClasses = null, string? Heatmap = null,
    IReadOnlyList<TryTextDto>? Texts = null);

/// <param name="NmsIou">서버가 YOLO 에 건 NMS 문턱. 화면은 이보다 낮은 값으로만 더 거를 수 있다. D-FINE 은 NMS 를 쓰지 않아 null.
/// 화면이 클래스별 NMS 를 거는 것은 검출뿐이다 — RF-DETR 분할은 런타임이 NMS 를 걸지 않는다.</param>
/// <param name="TaskType">어느 작업으로 돌렸나 — 화면이 결과를 무엇으로 그릴지 정한다</param>
/// <param name="Threshold">문턱 기본값. 이상탐지는 모델이 새긴 값(학습 스크립트가 문턱을 0.5 로 맞춰 내보낸다), 그 밖에는 null.</param>
public sealed record TryModelResultDto(
    Guid ModelVersionId, ModelFormat Format, string[] Classes, double ScoreFloor, double? NmsIou,
    IReadOnlyList<TryImageResultDto> Images, long ElapsedMs,
    TaskType TaskType = TaskType.Detection, double? Threshold = null);

/// <summary>
/// 돌려 보기를 지원하는 모델 — 서버의 거절과 화면의 [돌려 보기] 버튼이 같은 규칙을 쓴다.
/// YOLO-seg 는 결과 처리를 확인할 실제 모델이 아직 없어 빠져 있다. OCR 은 PP-OCR <b>인식</b> 모델이다
/// (글자 찾기 모델은 학습하지 않는다 — 인식 모델이 아니면 서버가 이유를 말하며 거절한다).
/// </summary>
public static class ModelTrySupport
{
    /// <summary>
    /// 사전 라벨링(모델로 미리 채우기)을 지원하는 모델 — 서버의 거절과 화면의 버튼 · 모델 목록이 같은 규칙을 쓴다.
    /// 추론은 돌려 보기와 같은 길이라 지원 범위도 같다 (YOLO 분할은 결과 처리를 확인할 실제 모델이 없어 빠져 있다).
    /// </summary>
    public static bool SupportsPrelabel(TaskType task, ModelFormat format) => Supports(task, format);

    /// <summary>
    /// 새 사진 훑기를 지원하는 모델. OCR 은 뺀다 — 인식 모델은 글자 줄 하나를 읽는데 수집 사진에는 읽을 자리가 정해져 있지 않다.
    /// 사진을 통째로 읽은 신뢰도로 "모델이 헷갈린 사진" 을 고르면, 글자가 화면 한구석에 있는 멀쩡한 사진이 전부 위로 올라온다.
    /// </summary>
    public static bool SupportsScan(TaskType task, ModelFormat format) => task != TaskType.Ocr && Supports(task, format);

    public static bool Supports(TaskType task, ModelFormat format) => task switch
    {
        TaskType.Detection => format is ModelFormat.Yolo or ModelFormat.DFine,
        TaskType.Classification => format == ModelFormat.Classifier,
        TaskType.Anomaly => format == ModelFormat.Anomaly,
        TaskType.Segmentation => format == ModelFormat.RfdetrSeg,
        TaskType.Ocr => format == ModelFormat.PpOcr,
        _ => false,
    };
}
