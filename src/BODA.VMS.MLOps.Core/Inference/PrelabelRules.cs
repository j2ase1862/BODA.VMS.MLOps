using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Export;
using BODA.VMS.MLOps.Core.Labeling;
using BODA.VMS.MLOps.Core.Sam;

namespace BODA.VMS.MLOps.Core.Inference;

/// <summary>사전 라벨 한 장의 초안 — 붙일 라벨(없을 수 있다)과 그 사진이 얼마나 애매한지 (0~1, 클수록 애매)</summary>
public sealed record PrelabelDraft(IReadOnlyList<LabelAnnotation> Labels, double Uncertainty);

/// <summary>
/// 모델의 답을 라벨 초안으로 바꾸는 규칙 (순수 계산) — 검출이 아닌 유형들.
///
/// <para><b>초안은 라벨이 아니다.</b> 채워진 사진은 '작업 중' 으로 남고, 사람이 확인해 마쳐야 판(스냅샷)에 담긴다.
/// 그래서 규칙은 "사람이 고칠 것이 적게" 가 아니라 <b>"틀린 초안을 그럴듯하게 내지 않게"</b> 쪽으로 잡는다 —
/// 자신 없으면 비워 두고, 그 사진이 라벨링 큐의 앞에 오도록 애매함만 남긴다.</para>
/// </summary>
public static class PrelabelRules
{
    /// <summary>
    /// 분류 — 1위 클래스를 초안으로. 신뢰도가 문턱에 못 미치거나 그 이름이 데이터셋에 없으면 비워 둔다.
    /// </summary>
    public static PrelabelDraft Classification(
        IReadOnlyList<ClassScore> top, IReadOnlyList<string> modelClasses, IReadOnlyCollection<string> datasetClasses, double confidence)
    {
        if (top.Count == 0) return new PrelabelDraft([], 1);
        var best = top[0];
        double uncertainty = Math.Clamp(1 - best.Score, 0, 1);
        string? name = best.ClassIndex >= 0 && best.ClassIndex < modelClasses.Count ? modelClasses[best.ClassIndex] : null;
        if (name is null || best.Score < confidence || !datasetClasses.Contains(name, StringComparer.Ordinal))
            return new PrelabelDraft([], uncertainty);
        return new PrelabelDraft([new LabelAnnotation { Shape = AnnotationShape.Classification, ClassName = name }], uncertainty);
    }

    /// <summary>
    /// 이상탐지 — 점수가 문턱 아래면 데이터셋의 정상 클래스를 초안으로 붙인다. 문턱 이상이면 <b>비워 둔다</b>:
    /// 모델은 "정상과 다르다" 만 알고 어떤 불량인지는 모른다. 불량 클래스가 하나뿐인 데이터셋에서만 그것을 붙인다.
    ///
    /// <para>애매함은 문턱에 가까울수록 크다. 정상이라고 초안을 붙인 사진도 문턱에 가까우면 큐의 앞에 온다 —
    /// 놓친 불량이 정상 초안을 달고 있을 수 있는 자리가 거기다. 이상탐지는 정상 사진만으로 배우므로,
    /// 불량이 정상으로 섞여 들어가면 모델이 그 불량을 정상으로 외운다.</para>
    /// </summary>
    public static PrelabelDraft Anomaly(double score, double threshold, IReadOnlyList<string> datasetClasses)
    {
        double uncertainty = threshold > 0 ? Math.Clamp(1 - Math.Abs(score - threshold) / threshold, 0, 1) : 1;
        string? normal = datasetClasses.FirstOrDefault(DatasetExportWriter.IsNormalClass);
        var defects = datasetClasses.Where(c => !DatasetExportWriter.IsNormalClass(c)).ToList();
        string? name = score < threshold ? normal : defects.Count == 1 ? defects[0] : null;
        return name is null
            ? new PrelabelDraft([], uncertainty)
            : new PrelabelDraft([new LabelAnnotation { Shape = AnnotationShape.Classification, ClassName = name }], uncertainty);
    }

    /// <summary>
    /// OCR — 인식 모델은 글자 줄 하나를 읽는다. 읽을 자리를 모델이 정하지 않으므로 <b>사진 전체를 한 줄로</b> 읽은 것을
    /// 사진 전체 상자의 초안으로 붙인다 (라인 도구의 [Read ROI as One Line] 과 같은 길 — ROI 로 잘라 둔 사진에 맞는다).
    /// 한 글자도 못 읽었거나 신뢰도가 문턱에 못 미치면 비워 둔다: 글자가 화면 한구석에 있는 사진을 통째로 읽으면
    /// 엉뚱한 글자가 나오고, 그것은 대개 신뢰도가 낮다.
    /// </summary>
    public static PrelabelDraft Ocr(OcrLine? line, string className, double confidence)
    {
        if (line is not { } read || read.Text.Trim().Length == 0) return new PrelabelDraft([], 1);
        double uncertainty = Math.Clamp(1 - read.Confidence, 0, 1);
        if (read.Confidence < confidence) return new PrelabelDraft([], uncertainty);
        return new PrelabelDraft([new LabelAnnotation
        {
            Shape = AnnotationShape.Text, ClassName = className, Box = new NormBox(0, 0, 1, 1), Text = read.Text.Trim(),
        }], uncertainty);
    }

    /// <summary>
    /// 인스턴스 분할 — 인스턴스마다 마스크의 바깥 윤곽을 폴리곤 초안으로. 마스크가 여러 조각이면 가장 큰 조각 하나다
    /// (<see cref="MaskContour"/> — SAM 보조와 같은 윤곽 따기). 윤곽을 딸 수 없는 인스턴스는 버린다.
    /// </summary>
    public static PrelabelDraft Segmentation(
        IReadOnlyList<SegInstance> instances, IReadOnlyList<string> modelClasses, IReadOnlyCollection<string> datasetClasses)
    {
        var labels = new List<LabelAnnotation>();
        foreach (var instance in instances)
        {
            if (instance.ClassIndex < 0 || instance.ClassIndex >= modelClasses.Count) continue;
            string name = modelClasses[instance.ClassIndex];
            if (!datasetClasses.Contains(name, StringComparer.Ordinal)) continue;
            if (Outline(instance) is { Count: >= 3 } polygon)
                labels.Add(new LabelAnnotation { Shape = AnnotationShape.Polygon, ClassName = name, Polygon = polygon });
        }
        double uncertainty = instances.Count == 0 ? 1 : Math.Clamp(1 - instances.Min(i => i.Score), 0, 1);
        return new PrelabelDraft(labels, uncertainty);
    }

    /// <summary>인스턴스의 마스크(상자 안의 격자) → 사진 기준 0~1 폴리곤</summary>
    public static IReadOnlyList<NormPoint>? Outline(SegInstance instance)
    {
        var shape = MaskContour.FromMask(instance.Mask, instance.MaskWidth, instance.MaskHeight);
        return shape?.Polygon
            .Select(p => new NormPoint(
                Math.Clamp(instance.Box.X + p.X * instance.Box.Width, 0, 1),
                Math.Clamp(instance.Box.Y + p.Y * instance.Box.Height, 0, 1)))
            .ToList();
    }
}
