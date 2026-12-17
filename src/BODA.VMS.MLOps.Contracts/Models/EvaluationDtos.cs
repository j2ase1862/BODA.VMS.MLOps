using BODA.VMS.MLOps.Core.Domain;

namespace BODA.VMS.MLOps.Contracts.Models;

/// <summary>
/// 평가 — 모델 버전 하나를 굳은 데이터셋 판의 사진에 돌려 정답 라벨과 견준다.
///
/// <para>학습 스크립트가 남기는 검증 지표와 다른 것이다. 그것은 "학습이 잘 됐나" 를 보는 값이고(그 사진으로 가장 좋은 시점을 골랐으므로
/// 모델이 이미 본 사진이다), 이것은 "라인에 내보내도 되나" 를 보는 값이다 — 학습 때 쓰지 않은 시험 사진으로, 라인 런타임과 같은
/// 전처리·후처리로 잰다.</para>
/// </summary>
/// <param name="Split">채점할 분할. 기본은 시험. 검증은 허락하지만 그 숫자는 모델이 본 사진의 것이다. 학습은 받지 않는다.</param>
public sealed record CreateEvaluationRequest(Guid DatasetVersionId, DatasetSplit Split = DatasetSplit.Test);

/// <param name="Done">지금까지 돌린 사진 수</param>
/// <param name="Total">돌릴 사진 수</param>
/// <param name="Metrics">대표 숫자들 (유형마다 다르다 — 분류: accuracy, OCR: lineAccuracy · charErrorRate …)</param>
/// <param name="Headline">사람에게 보여 줄 한 줄 요약</param>
public sealed record EvaluationDto(
    Guid Id, Guid ModelVersionId, int ModelVersionNumber, Guid DatasetVersionId, string DatasetVersionName, DatasetSplit Split, TaskType TaskType,
    EvaluationState State, int Done, int Total, IReadOnlyDictionary<string, double> Metrics, string? Headline, string? Error,
    string CreatedBy, DateTime CreatedAt, DateTime? FinishedAt);

/// <param name="Precision">모델이 이 클래스라고 한 것 가운데 맞은 비율. 한 번도 그렇게 말하지 않았으면 null</param>
/// <param name="Recall">실제로 이 클래스인 것 가운데 찾아낸 비율. 그런 사진이 없으면 null</param>
public sealed record EvaluationClassStatDto(string Name, int Support, int Predicted, int Correct, double? Precision, double? Recall);

/// <summary>헷갈린 글자 쌍 (OCR). 빠뜨렸거나 더 읽은 자리는 "∅".</summary>
public sealed record EvaluationCharPairDto(string Expected, string Read, int Count);

/// <summary>
/// 채점한 것 하나 — 분류는 사진 한 장, OCR 은 글자 줄 하나.
/// </summary>
/// <param name="Expected">정답 (분류: 클래스 이름, OCR: 라벨의 글자)</param>
/// <param name="Predicted">모델의 답</param>
/// <param name="Score">분류: 1위 확률, OCR: 줄 신뢰도 (0~1)</param>
/// <param name="X">OCR: 읽은 자리 (0~1 정규화). 분류는 null</param>
public sealed record EvaluationItemDto(
    Guid ImageId, string Expected, string Predicted, double Score, bool Correct,
    double? X = null, double? Y = null, double? W = null, double? H = null);

/// <param name="Classes">분류: 혼동 행렬의 행·열 순서</param>
/// <param name="Confusion">분류: <c>[정답][예측]</c> 장수</param>
/// <param name="Items">채점한 것들 — 틀린 것이 앞에 온다 (그 안에서는 모델이 확신한 순: 확신하고 틀린 것이 가장 위험하다)</param>
public sealed record EvaluationResultDto(
    IReadOnlyList<EvaluationItemDto> Items,
    string[]? Classes = null, int[][]? Confusion = null, IReadOnlyList<EvaluationClassStatDto>? PerClass = null,
    IReadOnlyList<EvaluationCharPairDto>? CharPairs = null);

public sealed record EvaluationDetailDto(EvaluationDto Run, EvaluationResultDto? Result);

/// <summary>
/// 평가를 지원하는 모델 — 서버의 거절과 화면의 [평가] 버튼이 같은 규칙을 쓴다.
/// 유형마다 채점 방식이 다르고 실제 모델로 확인한 것만 연다 (돌려 보기와 같은 원칙).
/// </summary>
public static class EvaluationSupport
{
    public static bool Supports(TaskType task, ModelFormat format) => task switch
    {
        TaskType.Classification => format == ModelFormat.Classifier,
        TaskType.Ocr => format == ModelFormat.PpOcr,
        _ => false,
    };
}
