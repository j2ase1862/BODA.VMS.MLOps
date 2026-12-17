using System.Globalization;
using BODA.VMS.MLOps.Contracts.Models;

namespace BODA.VMS.MLOps.Client.Shared;

/// <summary>
/// 돌려 보기에서 분류 · 이상탐지 · 인스턴스 분할 결과를 판정하고 겹쳐 그리는 규칙 (검출은 <see cref="DetectionOverlay"/>).
/// 판정은 라인 검사 도구(VMS)와 같은 식이다 — 화면에서 정한 문턱을 그대로 도구에 넣으면 같은 판정이 나와야 한다.
/// </summary>
public static class TryOverlay
{
    /// <summary>한 장의 판정. <see cref="Pass"/> 가 null 이면 돌리지 못한 것이다.</summary>
    public sealed record Verdict(bool? Pass, string Text);

    /// <summary>
    /// 양품 클래스의 처음 값 — 이름이 OK · good · 양품 · normal 인 클래스. 없으면 비워 둔다
    /// (그러면 VMS 처럼 신뢰도만 본다).
    /// </summary>
    public static HashSet<string> DefaultOkClasses(IEnumerable<string> classes) =>
        classes.Where(c => c.Trim().ToLowerInvariant() is "ok" or "good" or "양품" or "정상" or "normal" or "pass")
            .ToHashSet(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// 분류 — VMS ClassifyTool: 합격 = 1위 확률 ≥ 신뢰도 이고 (양품 클래스를 골랐으면) 1위가 양품 클래스.
    /// 확신 없는 양품도 불합격으로 보낸다.
    /// </summary>
    public static Verdict Classify(TryImageResultDto r, double confidence, IReadOnlySet<string> okClasses)
    {
        if (r.Error is not null) return new(null, $"돌리지 못함 — {r.Error}");
        if (r.TopClasses is not { Count: > 0 } top) return new(null, "결과 없음");
        var best = top[0];
        bool confident = best.Score >= confidence;
        bool okClass = okClasses.Count == 0 || okClasses.Contains(best.ClassName);
        bool pass = confident && okClass;
        string why = !okClass ? " — 불량 클래스" : !confident ? " — 확신 부족" : "";
        return new(pass, $"{(pass ? "합격" : "불합격")} · {best.ClassName} {best.Score:0.000}{why}");
    }

    /// <summary>이상탐지 — VMS AnomalyTool: 정상 = 이상 점수 &lt; 문턱</summary>
    public static Verdict Anomaly(TryImageResultDto r, double threshold)
    {
        if (r.Error is not null) return new(null, $"돌리지 못함 — {r.Error}");
        if (r.MaxScore is not { } score) return new(null, "결과 없음");
        bool normal = score < threshold;
        return new(normal, $"{(normal ? "정상" : "이상")} · 점수 {score:0.000}");
    }

    /// <summary>인스턴스 분할 — VMS RfdetrSegTool: 신뢰도를 넘은 것만. 겹침 거르기(NMS)는 없다.</summary>
    public static List<TryDetectionDto> Instances(IEnumerable<TryDetectionDto> found, double confidence) =>
        found.Where(d => d.Score >= confidence).OrderByDescending(d => d.Score).ToList();

    public static string InstancesText(TryImageResultDto r, IReadOnlyList<TryDetectionDto> visible, double scoreFloor)
    {
        if (r.Error is not null) return $"돌리지 못함 — {r.Error}";
        if (visible.Count > 0)
            return $"인스턴스 {visible.Count}개 · 최고 {visible[0].Score:0.00} · " +
                   string.Join(", ", visible.GroupBy(b => b.ClassName).Select(g => $"{g.Key} {g.Count()}"));
        return r.MaxScore is { } max
            ? $"인스턴스 없음 (최고 {max:0.00} — 신뢰도를 낮추면 보입니다)"
            : $"인스턴스 없음 (모두 {scoreFloor:0.00} 미만)";
    }

    /// <summary>마스크 — 서버가 보낸 흰색 + 알파 PNG 를 상자 크기로 늘려 클래스 색으로 칠한다 (VMS 오버레이 불투명도 0.4)</summary>
    public static string MaskStyle(TryDetectionDto d)
    {
        var url = $"url('{d.Mask}')";
        return FormattableString.Invariant(
            $"position:absolute; left:{d.X * 100:0.###}%; top:{d.Y * 100:0.###}%; width:{d.W * 100:0.###}%; height:{d.H * 100:0.###}%; ") +
            $"background:{ClassPalette.ColorOf(d.ClassIndex)}; opacity:0.4; pointer-events:none; " +
            $"-webkit-mask-image:{url}; mask-image:{url}; -webkit-mask-size:100% 100%; mask-size:100% 100%";
    }

    /// <summary>이상 맵 — 사진 전체에 늘려 겹친다 (모델 입력이 늘려 맞춘 리사이즈라 그대로 맞는다)</summary>
    public static string HeatmapStyle(double opacity) =>
        string.Create(CultureInfo.InvariantCulture,
            $"position:absolute; left:0; top:0; width:100%; height:100%; opacity:{opacity:0.##}; pointer-events:none");

    /// <summary>
    /// OCR — VMS OCRTool: 합격 = 읽은 줄들의 평균 신뢰도 ≥ 문턱 (도구의 Confidence Threshold/100).
    /// 라벨이 있는 줄은 글자가 <b>그대로</b> 같아야 한다(한 글자 차이가 곧 불량이라 너그럽게 맞추지 않는다) —
    /// 라인에서는 사람이 정답을 주지 않지만, 여기서는 모델이 맞게 읽는지를 보려는 것이라 정답과 다르면 불합격으로 보여 준다.
    /// </summary>
    public static Verdict Ocr(TryImageResultDto r, double confidence)
    {
        if (r.Error is not null) return new(null, $"돌리지 못함 — {r.Error}");
        if (r.Texts is not { Count: > 0 } lines) return new(null, "결과 없음");

        var read = lines.Where(l => l.Text.Length > 0).ToList();
        if (read.Count == 0) return new(false, "불합격 · 한 글자도 읽지 못함");

        double mean = read.Average(l => l.Confidence);
        bool confident = mean >= confidence;
        var labeled = lines.Where(l => l.Expected is not null).ToList();
        int wrong = labeled.Count(l => !OcrMatches(l));
        bool pass = confident && wrong == 0;

        string texts = string.Join(" / ", lines.Select(l => l.Text.Length == 0 ? "(못 읽음)" : l.Text));
        string match = labeled.Count == 0 ? "" : $" · 라벨과 일치 {labeled.Count - wrong}/{labeled.Count}";
        string why = wrong > 0 ? " — 글자가 다름" : !confident ? " — 확신 부족" : "";
        return new(pass, $"{(pass ? "합격" : "불합격")} · {texts} · 신뢰도 {mean:0.000}{match}{why}");
    }

    /// <summary>읽은 글자가 라벨과 같은가 — 앞뒤 공백만 떼고 글자 그대로 견준다 (서버의 <c>OcrRecognition.Matches</c> 와 같은 규칙)</summary>
    public static bool OcrMatches(TryTextDto line) =>
        line.Expected is not null && string.Equals(line.Text.Trim(), line.Expected.Trim(), StringComparison.Ordinal);

    /// <summary>글자 상자 — 라벨과 같으면 초록, 다르면 빨강, 라벨이 없으면 파랑</summary>
    public static string TextBoxStyle(TryTextDto t) =>
        FormattableString.Invariant(
            $"position:absolute; left:{t.X * 100:0.###}%; top:{t.Y * 100:0.###}%; width:{t.W * 100:0.###}%; height:{t.H * 100:0.###}%; ") +
        $"border:2px solid {TextColor(t)}; box-sizing:border-box; pointer-events:none";

    public static string TextTagStyle(TryTextDto t) =>
        $"position:absolute; left:-2px; top:-20px; line-height:18px; padding:0 4px; font-size:12px; white-space:nowrap; color:#fff; background:{TextColor(t)}";

    private static string TextColor(TryTextDto t) =>
        t.Expected is null ? "#1e88e5" : OcrMatches(t) ? "#43a047" : "#e53935";

    /// <summary>판정 테두리 — 합격 · 정상 초록, 불합격 · 이상 빨강, 못 돌림 회색</summary>
    public static string FrameStyle(bool? pass) =>
        $"position:absolute; inset:0; border:3px solid {(pass is null ? "#9e9e9e" : pass.Value ? "#43a047" : "#e53935")}; pointer-events:none";
}
