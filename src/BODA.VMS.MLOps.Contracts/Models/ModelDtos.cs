using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Contracts.Models;

public sealed record CreateModelRequest(string Name, TaskType TaskType, string[] Classes, string? Description = null);

public sealed record UpdateModelRequest(string? Name = null, string? Description = null, bool? IsArchived = null);

public sealed record ModelVersionSummary(Guid Id, int Number, ModelStage Stage, ModelFormat Format, string Sha256, DateTime CreatedAt);

public sealed record ModelDto(
    Guid Id, string Name, TaskType TaskType, string[] Classes, string? Description,
    string CreatedBy, DateTime CreatedAt, bool IsArchived,
    ModelVersionSummary? LatestVersion, ModelVersionSummary? ProductionVersion, int VersionCount, int ActiveBindingCount);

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
public sealed record TryModelRequest(Guid[] ImageIds);

/// <summary>후보 하나. 좌표는 0~1 정규화 (x, y 는 왼쪽 위)</summary>
/// <param name="Mask">인스턴스 분할의 마스크 — 상자 크기에 맞춰 늘려 겹칠 흰색 + 알파 PNG 의 data URL. 검출은 null.</param>
public sealed record TryDetectionDto(int ClassIndex, string ClassName, double Score, double X, double Y, double W, double H, string? Mask = null);

/// <summary>분류 한 클래스의 확률 (소프트맥스)</summary>
public sealed record TryClassScoreDto(int ClassIndex, string ClassName, double Score);

/// <param name="MaxScore">검출 · 분할: 가장 높은 후보 점수(후보가 없으면 null — 바닥값 아래라 모른다는 뜻). 분류: 1위 확률. 이상탐지: 이상 점수.</param>
/// <param name="TopClasses">분류: 확률 상위 클래스(1위부터). 다른 작업은 null.</param>
/// <param name="Heatmap">이상탐지: 이상 맵을 색으로 칠한 PNG 의 data URL (사진 전체에 늘려 겹친다). 맵을 내지 않는 모델은 null.</param>
public sealed record TryImageResultDto(
    Guid ImageId, IReadOnlyList<TryDetectionDto> Detections, double? MaxScore, string? Error = null,
    IReadOnlyList<TryClassScoreDto>? TopClasses = null, string? Heatmap = null);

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
/// YOLO-seg 와 PP-OCR 은 결과 처리를 확인할 실제 모델이 아직 없어 빠져 있다.
/// </summary>
public static class ModelTrySupport
{
    public static bool Supports(TaskType task, ModelFormat format) => task switch
    {
        TaskType.Detection => format is ModelFormat.Yolo or ModelFormat.DFine,
        TaskType.Classification => format == ModelFormat.Classifier,
        TaskType.Anomaly => format == ModelFormat.Anomaly,
        TaskType.Segmentation => format == ModelFormat.RfdetrSeg,
        _ => false,
    };
}
