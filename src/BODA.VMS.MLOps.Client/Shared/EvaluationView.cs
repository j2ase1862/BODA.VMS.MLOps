using BODA.VMS.MLOps.Contracts.Datasets;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Evaluation;
using BODA.VMS.MLOps.Core.Labeling;
using MudBlazor;

namespace BODA.VMS.MLOps.Client.Shared;

/// <summary>
/// [평가] 화면이 숫자를 읽어 주는 방식 (순수 계산). 화면은 서버가 채점한 결과를 그대로 보여 주고,
/// 여기서는 그 숫자를 어디까지 믿어도 되는지를 말로 덧붙인다.
/// </summary>
public static class EvaluationView
{
    public static string ThumbUrl(Guid imageId) => $"/api/images/{imageId}/thumb";
    public static string ViewUrl(Guid imageId) => $"/api/images/{imageId}/view";

    public static string StateText(EvaluationState s) => s switch
    {
        EvaluationState.Queued => "대기",
        EvaluationState.Running => "채점 중",
        EvaluationState.Succeeded => "끝",
        _ => "실패",
    };

    public static Color StateColor(EvaluationState s) => s switch
    {
        EvaluationState.Queued => Color.Default,
        EvaluationState.Running => Color.Info,
        EvaluationState.Succeeded => Color.Success,
        _ => Color.Error,
    };

    public static string Percent(double? ratio, string format = "0.0") => ratio is { } r ? (r * 100).ToString(format) + "%" : "—";

    /// <summary>판에 그 분할의 사진이 몇 장 굳었는지 (매니페스트의 분할 이름은 소문자)</summary>
    public static int SplitCount(DatasetVersionDto version, DatasetSplit split) =>
        version.SplitCounts is { } counts && counts.TryGetValue(split.ToString().ToLowerInvariant(), out int n) ? n : 0;

    /// <summary>
    /// 채점한 수가 적을 때 덧붙이는 말. 20장에서 한 장은 5%p 다 — 95% 와 100% 의 차이가 사진 한 장이다.
    /// 그 사실을 숫자 옆에 적어 두지 않으면 사람은 소수점 첫째 자리까지 믿는다.
    /// </summary>
    /// <param name="unit">"장" 또는 "줄"</param>
    public static string? SampleNote(int scored, string unit)
    {
        if (scored <= 0 || scored >= 200) return null;
        double step = 100.0 / scored;
        return $"채점한 것이 {scored}{unit}이라 한 {unit}이 {step:0.#}%p 입니다 — 이보다 작은 차이는 우연일 수 있습니다. " +
               $"시험 사진을 늘리면 숫자를 더 믿을 수 있습니다.";
    }

    /// <summary>검증 분할로 돌린 평가에 붙이는 경고 — 그 사진으로 가장 좋은 시점을 골랐으므로 실제보다 좋게 나온다</summary>
    public static string? SplitNote(DatasetSplit split) => split == DatasetSplit.Val
        ? "검증 사진으로 채점했습니다. 학습 도중 이 사진으로 가장 좋은 시점을 골랐으므로 모델이 이미 본 사진이고, 숫자가 실제보다 좋게 나옵니다. 라인에 내보낼지는 시험 사진으로 보세요."
        : null;

    /// <summary>
    /// 혼동 행렬 칸의 바탕 — 그 줄(정답)에서 차지하는 몫만큼 짙어진다. 대각선(맞음)은 초록, 나머지(틀림)는 빨강.
    /// 0 인 칸은 비워 둔다: 틀린 칸이 눈에 띄어야 한다.
    /// </summary>
    public static string CellStyle(int count, int rowTotal, bool diagonal)
    {
        if (count <= 0 || rowTotal <= 0) return "text-align:center; color:var(--mud-palette-text-disabled)";
        double alpha = Math.Round(0.12 + 0.48 * count / rowTotal, 2);
        string tone = diagonal ? "success" : "error";
        return FormattableString.Invariant(
            $"text-align:center; font-weight:600; background:rgba(var(--mud-palette-{tone}-rgb), {alpha})");
    }

    /// <summary>OCR — 읽은 자리의 테두리 (0~1 정규화 → %)</summary>
    public static string BoxStyle(EvaluationItemDto item) => item is { X: { } x, Y: { } y, W: { } w, H: { } h }
        ? FormattableString.Invariant(
            $"position:absolute; left:{x * 100:0.###}%; top:{y * 100:0.###}%; width:{w * 100:0.###}%; height:{h * 100:0.###}%; ") +
          $"border:2px solid var(--mud-palette-{(item.Correct ? "success" : "error")}); box-sizing:border-box; pointer-events:none"
        : "display:none";

    // ───────────── 운영 버전과 견주기 ─────────────

    /// <summary>
    /// 승격 창의 한 줄 — 평가한 적이 없으면 그 사실을, 있으면 결과와 운영과의 차이를 말한다.
    /// <c>Warn</c> 이 참이면 눈에 띄게 보여 준다. <b>어느 경우에도 승격을 막지 않는다</b> — 라인에 내보낼지는 사람이 정한다.
    /// </summary>
    public static (bool Warn, string Text) PromotionNote(EvaluationSummaryDto summary)
    {
        if (summary.Latest is not { } latest)
            return (true, "이 버전은 시험 사진으로 평가한 적이 없습니다. 모델 화면의 지표는 학습 때의 검증 점수라 실제보다 좋게 나옵니다 — " +
                          "버전 행의 [평가] 로 먼저 확인하는 것을 권합니다. 승격은 그대로 할 수 있습니다.");

        string head = $"{latest.DatasetVersionName} · {Display.SplitText(latest.Split)} {latest.Total}장 — {latest.Headline}";
        if (latest.Split != DatasetSplit.Test)
            return (true, head + ". 시험이 아니라 검증 사진으로 낸 숫자입니다 (모델이 이미 본 사진이라 실제보다 좋게 나옵니다).");
        return summary.Comparison is { } c && ComparisonNote(c) is { } note ? (c.Regressed > 0, head + ". " + note) : (false, head + ".");
    }

    /// <summary>운영 버전과의 차이를 한 줄로. 운영 버전이 없으면 null.</summary>
    public static string? ComparisonNote(EvaluationComparisonDto c)
    {
        if (c.BaselineVersionNumber is not { } number) return null;
        if (c.BaselineRun is null) return $"운영 v{number} 은 같은 데이터셋 버전으로 평가한 적이 없어 견줄 수 없습니다.";
        if (c.Regressed == 0 && c.Fixed == 0) return $"운영 v{number} 과 맞고 틀린 것이 같습니다 ({c.Compared}개를 견줌).";
        return $"운영 v{number} 과 견주면: 운영은 맞혔는데 이 버전이 틀린 것 {c.Regressed}개 · 운영이 틀렸는데 이 버전이 맞힌 것 {c.Fixed}개 ({c.Compared}개를 견줌).";
    }

    // ───────────── 검출 ─────────────

    /// <summary>서버가 남긴 상자를 채점 식(<see cref="DetectionMetrics"/>)이 받는 꼴로 — 화면이 문턱을 움직여 다시 셀 때 쓴다</summary>
    public static List<EvalImage> ToEvalImages(EvaluationResultDto result) => EvaluationVerdicts.ToEvalImages(result);

    /// <summary>사진 한 장의 결과를 한 줄로 — 놓침이 먼저 (불량 검출이라면 고객에게 나가는 쪽이다)</summary>
    public static string DetectionCaption(DetectionImageResult r)
    {
        if (r.Missed == 0 && r.False == 0) return r.Matched == 0 ? "물체 없음 · 검출 없음" : $"모두 맞음 ({r.Matched}개)";
        var parts = new List<string>();
        if (r.Missed > 0) parts.Add($"놓침 {r.Missed}");
        if (r.False > 0) parts.Add($"헛검출 {r.False}");
        return string.Join(" · ", parts) + $" (맞음 {r.Matched})";
    }

    /// <summary>상자의 뜻 — 맞은 검출(초록) · 헛검출(빨강) · 놓친 정답(주황 점선)</summary>
    public enum BoxKind { Matched, False, Missed }

    private static string Tone(BoxKind kind) => kind switch { BoxKind.Matched => "success", BoxKind.False => "error", _ => "warning" };

    public static string DetectionBoxStyle(EvaluationBoxDto b, BoxKind kind) =>
        FormattableString.Invariant(
            $"position:absolute; left:{b.X * 100:0.###}%; top:{b.Y * 100:0.###}%; width:{b.W * 100:0.###}%; height:{b.H * 100:0.###}%; ") +
        $"border:2px {(kind == BoxKind.Missed ? "dashed" : "solid")} var(--mud-palette-{Tone(kind)}); box-sizing:border-box; pointer-events:none";

    public static string DetectionTagStyle(BoxKind kind) =>
        $"position:absolute; left:-2px; top:-20px; line-height:18px; padding:0 4px; font-size:12px; white-space:nowrap; color:#fff; background:var(--mud-palette-{Tone(kind)})";

    public static string DetectionTagText(EvaluationBoxDto b, BoxKind kind) => kind switch
    {
        BoxKind.Missed => $"놓침: {b.ClassName}",
        BoxKind.False => $"헛검출: {b.ClassName} {b.Score:0.00}",
        _ => b.MaskIou is { } overlap ? $"{b.ClassName} {b.Score:0.00} · 마스크 {overlap:0.00}" : $"{b.ClassName} {b.Score:0.00}",
    };

    /// <summary>분할 — 지금 문턱에서 짝이 된 인스턴스들의 마스크 겹침 평균. 마스크가 없는 결과(검출)면 null.</summary>
    public static double? MeanMaskIou(EvaluationResultDto result, DetectionReport report)
    {
        var overlaps = (result.Images ?? []).Zip(report.Images)
            .SelectMany(p => p.First.Found.Where((_, f) => f < p.Second.FoundMatched.Length && p.Second.FoundMatched[f] == true))
            .Select(b => b.MaskIou).OfType<double>().ToList();
        return overlaps.Count > 0 ? overlaps.Average() : null;
    }

    // ───────────── 이상탐지 ─────────────

    /// <summary>점수 띠 그림의 가로축 끝 — 점수는 문턱 0.5 에 맞춘 값이라 1 을 넘을 수 있다</summary>
    public static double ScoreAxisMax(IEnumerable<double> scores, double threshold)
    {
        double max = Math.Max(threshold, scores.DefaultIfEmpty(0).Max());
        return Math.Max(1, Math.Ceiling(max * 10 + 1e-9) / 10);
    }

    /// <summary>
    /// 띠 그림의 눈금 하나 — 사진 한 장의 점수 자리. 정답이 정상인 사진과 이상인 사진은 줄을 따로 쓰고 줄마다 이름을 적으므로
    /// 색만으로 가르지 않는다. 색은 판정이 맞았는지다 (틀린 쪽에 있는 눈금이 눈에 띄게).
    /// </summary>
    public static string ScoreTickStyle(double score, double axisMax, bool correct) =>
        FormattableString.Invariant($"position:absolute; left:calc({Math.Clamp(score / axisMax, 0, 1) * 100:0.##}% - 2px); top:3px; width:4px; height:18px; border-radius:2px; ") +
        $"background:var(--mud-palette-{(correct ? "success" : "error")}); opacity:{(correct ? "0.55" : "1")}";

    public static string ThresholdLineStyle(double threshold, double axisMax) =>
        FormattableString.Invariant($"position:absolute; left:{Math.Clamp(threshold / axisMax, 0, 1) * 100:0.##}%; top:0; bottom:0; width:0; ") +
        "border-left:2px dashed var(--mud-palette-text-primary); pointer-events:none";

    /// <summary>정상 최고 점수와 이상 최저 점수 사이 — 문턱을 어디 둘 수 있는지를 말로</summary>
    public static string? SeparationNote(AnomalyReport r) => r.Separable switch
    {
        true => $"정상 최고 {r.MaxNormalScore:0.000} · 이상 최저 {r.MinAnomalyScore:0.000} — 사이가 벌어져 있어, 그 사이에 문턱을 두면 이 사진들은 전부 맞게 갈립니다.",
        false => $"정상 최고 {r.MaxNormalScore:0.000} · 이상 최저 {r.MinAnomalyScore:0.000} — 겹칩니다. 어떤 문턱으로도 이 사진들을 다 가를 수 없습니다 (놓침과 과검 가운데 무엇을 줄일지 정해야 합니다).",
        _ => null,
    };

    /// <summary>사진 한 장을 한 줄로 — 문턱이 움직이면 판정도 바뀌므로 화면의 문턱으로 다시 본다</summary>
    public static string AnomalyItemText(EvaluationItemDto item, double threshold)
    {
        bool anomalous = AnomalyMetrics.IsAnomalous(item.Score, threshold);
        bool normal = BODA.VMS.MLOps.Core.Export.DatasetExportWriter.IsNormalClass(item.Expected);
        string verdict = anomalous == !normal ? "" : normal ? " — 과검" : " — 놓침";
        return $"정답 {item.Expected} · 점수 {item.Score:0.000} → {(anomalous ? "이상" : "정상")}{verdict}";
    }

    /// <summary>화면의 문턱에서 맞았는지</summary>
    public static bool AnomalyCorrect(EvaluationItemDto item, double threshold) =>
        AnomalyMetrics.IsAnomalous(item.Score, threshold) != BODA.VMS.MLOps.Core.Export.DatasetExportWriter.IsNormalClass(item.Expected);

    /// <summary>채점한 것 하나를 한 줄로 — 분류: "정답 defect → 모델 good (0.67)", OCR: "정답 AB 7 → 읽음 AB 1 (80%)"</summary>
    public static string ItemText(EvaluationItemDto item, TaskType task) => task == TaskType.Ocr
        ? $"정답 {item.Expected} → 읽음 {(item.Predicted.Length == 0 ? "(못 읽음)" : item.Predicted)} ({item.Score * 100:0}%)"
        : $"정답 {item.Expected} → 모델 {item.Predicted} ({item.Score:0.00})";
}
