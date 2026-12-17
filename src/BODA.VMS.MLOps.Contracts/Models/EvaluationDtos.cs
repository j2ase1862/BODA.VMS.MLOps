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
/// <param name="Predicted">모델의 답 (이상탐지: 대표 문턱에서의 판정 — <c>normal</c> 또는 <c>anomaly</c>)</param>
/// <param name="Score">분류: 1위 확률, OCR: 줄 신뢰도 (0~1), 이상탐지: 이상 점수 (문턱 0.5 에 맞춘 값 — 1 을 넘을 수 있다)</param>
/// <param name="X">OCR: 읽은 자리 (0~1 정규화). 분류는 null</param>
public sealed record EvaluationItemDto(
    Guid ImageId, string Expected, string Predicted, double Score, bool Correct,
    double? X = null, double? Y = null, double? W = null, double? H = null);

/// <summary>상자 하나 (0~1 정규화). 정답 상자는 <paramref name="Score"/> 가 null.</summary>
/// <param name="MaskIou">분할: 이 인스턴스의 마스크가 짝이 된 정답 윤곽과 겹친 정도 (0~1). 짝이 없으면 null</param>
public sealed record EvaluationBoxDto(string ClassName, double X, double Y, double W, double H, double? Score = null, double? MaskIou = null);

/// <summary>
/// 검출 · 분할 — 사진 한 장의 정답 상자(분할은 윤곽을 감싼 상자)와 모델이 낸 상자. 모델 상자는 바닥 점수까지 담는다:
/// 놓침 · 헛검출은 신뢰도 문턱에 따라 달라지므로 화면이 문턱을 움직여 가며 같은 식(<c>DetectionMetrics</c>)으로 다시 센다.
/// </summary>
public sealed record EvaluationImageDto(Guid ImageId, IReadOnlyList<EvaluationBoxDto> Truth, IReadOnlyList<EvaluationBoxDto> Found);

/// <param name="Classes">분류: 혼동 행렬의 행·열 순서. 검출: 모델의 클래스</param>
/// <param name="Confusion">분류: <c>[정답][예측]</c> 장수</param>
/// <param name="Items">채점한 것들 — 틀린 것이 앞에 온다 (그 안에서는 모델이 확신한 순: 확신하고 틀린 것이 가장 위험하다). 검출은 비어 있다</param>
/// <param name="Images">검출: 사진마다의 정답 · 모델 상자</param>
/// <param name="Confidence">검출: 대표 숫자를 낸 신뢰도 문턱 (라인 검사 도구의 기본값)</param>
/// <param name="ScoreFloor">검출: 모델 상자를 담은 바닥 점수 — 화면의 문턱은 이보다 내려가지 못한다</param>
/// <param name="NmsIou">검출: 겹친 상자를 거른 문턱 (라인 검사 도구의 기본값). RF-DETR 분할은 런타임도 거르지 않아 null</param>
/// <param name="Threshold">이상탐지: 대표 숫자를 낸 문턱 — 모델에 새긴 값(없으면 0.5). 점수가 이 값 이상이면 이상</param>
public sealed record EvaluationResultDto(
    IReadOnlyList<EvaluationItemDto> Items,
    string[]? Classes = null, int[][]? Confusion = null, IReadOnlyList<EvaluationClassStatDto>? PerClass = null,
    IReadOnlyList<EvaluationCharPairDto>? CharPairs = null,
    IReadOnlyList<EvaluationImageDto>? Images = null, double? Confidence = null, double? ScoreFloor = null, double? NmsIou = null,
    double? Threshold = null);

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
        TaskType.Detection => format is ModelFormat.Yolo or ModelFormat.DFine,
        TaskType.Anomaly => format == ModelFormat.Anomaly,
        // YOLO 분할은 결과 처리를 확인할 실제 모델이 없어 돌려 보기와 같이 닫아 둔다
        TaskType.Segmentation => format == ModelFormat.RfdetrSeg,
        _ => false,
    };
}

/// <summary>견준 것 하나 — 이 버전과 기준(운영) 버전이 그 사진(또는 글자 줄)에 각각 무엇이라고 했는지</summary>
public sealed record EvaluationComparedItemDto(Guid ImageId, string Candidate, string Baseline);

/// <summary>
/// 같은 판 · 같은 분할로 채점한 운영 버전과의 차이. 점수 두 개를 나란히 두는 것으로는 보이지 않는 것 —
/// <b>운영은 맞혔는데 이 버전이 틀린 것</b>(바꾸면 새로 생기는 문제)을 따로 센다.
/// </summary>
/// <param name="BaselineVersionId">견줄 운영 버전. 운영 버전이 없거나 이 버전이 곧 운영이면 null</param>
/// <param name="BaselineRun">운영 버전을 같은 판 · 같은 분할로 채점한 평가. 아직 돌린 적이 없으면 null — 그때는 아래 숫자가 모두 0 이다</param>
/// <param name="Regressed">운영은 맞혔는데 이 버전이 틀린 것의 수</param>
/// <param name="Fixed">운영은 틀렸는데 이 버전이 맞힌 것의 수</param>
/// <param name="RegressedItems">운영은 맞혔는데 이 버전이 틀린 것들 (앞의 일부)</param>
public sealed record EvaluationComparisonDto(
    Guid? BaselineVersionId, int? BaselineVersionNumber, EvaluationDto? BaselineRun,
    int Compared, int Regressed, int Fixed, int BothWrong, IReadOnlyList<EvaluationComparedItemDto> RegressedItems);

/// <summary>
/// 승격을 누르는 사람에게 보여 줄 한 줄 — 이 버전을 시험 사진으로 평가한 적이 있는지, 있다면 결과와 운영과의 차이.
/// 이것으로 승격을 막지 않는다. 보여 주기만 한다.
/// </summary>
/// <param name="Latest">가장 최근에 끝난 평가 (시험 분할의 것이 있으면 그것을 먼저). 없으면 null</param>
public sealed record EvaluationSummaryDto(EvaluationDto? Latest, EvaluationComparisonDto? Comparison);

/// <summary>
/// 평가 결과에서 "채점한 것 하나하나가 맞았는가" 를 꺼낸다 — 두 버전을 견줄 때 서버와 화면이 같은 기준을 쓴다.
/// 분류 · 이상탐지는 사진, OCR 은 사진의 글자 상자, 검출 · 분할은 사진(놓침도 헛검출도 없어야 맞은 것)이 한 단위다.
/// </summary>
public static class EvaluationVerdicts
{
    public sealed record Verdict(string Key, Guid ImageId, bool Correct, string Text);

    public static List<Core.Evaluation.EvalImage> ToEvalImages(EvaluationResultDto result) =>
        (result.Images ?? []).Select(i => new Core.Evaluation.EvalImage(i.ImageId,
            i.Truth.Select(b => new Core.Evaluation.EvalBox(b.ClassName, new Core.Labeling.NormBox(b.X, b.Y, b.W, b.H))).ToList(),
            i.Found.Select(b => new Core.Evaluation.EvalBox(b.ClassName, new Core.Labeling.NormBox(b.X, b.Y, b.W, b.H), b.Score ?? 0)).ToList())).ToList();

    /// <summary>대표 문턱(그 평가의 목록에 보이는 숫자를 낸 문턱)에서의 판정</summary>
    public static List<Verdict> Of(EvaluationResultDto result, TaskType task)
    {
        if (result.Images is not null)
        {
            var images = ToEvalImages(result);
            var report = Core.Evaluation.DetectionMetrics.Build(result.Classes ?? [], images, result.Confidence ?? 0.25,
                averagePrecision: new Dictionary<string, double?>());   // AP 는 여기서 쓰지 않는다
            return report.Images.Select(r => new Verdict(r.ImageId.ToString("N"), r.ImageId, r.Missed == 0 && r.False == 0,
                r.Missed == 0 && r.False == 0 ? $"모두 맞음 ({r.Matched}개)" : $"놓침 {r.Missed} · 헛검출 {r.False}")).ToList();
        }
        return result.Items.Select(i => new Verdict(
            i.X is null ? i.ImageId.ToString("N") : FormattableString.Invariant($"{i.ImageId:N}:{i.X:0.####},{i.Y:0.####},{i.W:0.####},{i.H:0.####}"),
            i.ImageId, i.Correct,
            task switch
            {
                TaskType.Anomaly => $"정답 {i.Expected} · 점수 {i.Score:0.000} → {(i.Predicted == "anomaly" ? "이상" : "정상")}",
                TaskType.Ocr => $"정답 {i.Expected} → {(i.Predicted.Length == 0 ? "(못 읽음)" : i.Predicted)}",
                _ => $"정답 {i.Expected} → {i.Predicted} ({i.Score:0.00})",
            })).ToList();
    }
}
