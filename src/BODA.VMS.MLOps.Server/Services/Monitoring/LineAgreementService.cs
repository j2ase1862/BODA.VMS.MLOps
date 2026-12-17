using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Core.Export;
using BODA.VMS.MLOps.Core.Monitoring;
using BODA.VMS.MLOps.Server.Data;
using Microsoft.EntityFrameworkCore;
using VMS.Core.Services;

namespace BODA.VMS.MLOps.Server.Services.Monitoring;

/// <summary>
/// 라인 판정과 사람 판정 견주기 — 라인이 올린 사진의 <c>verdict:</c> 태그와, 그 사진을 사람이 라벨링해 낸 판정.
///
/// <para>운영 웹에서 당겨 오는 모니터링(<see cref="ModelMonitorService"/>)과 달리 <b>우리 DB 만 본다.</b>
/// 운영 웹에 닿지 못해도 이 줄은 나온다.</para>
///
/// <para><b>사람 판정은 분류 · 이상탐지 데이터셋의 라벨에서만 읽는다.</b> 거기서는 라벨이 곧 판정이다 (정상 클래스면 양품).
/// 검출 · 분할 · OCR 은 "상자가 있다" 가 불량인지 양품인지를 라벨만으로 알 수 없다 — 결함을 찾는 모델에서는 불량이고
/// 부품이 있는지를 보는 모델에서는 양품이다. 그럴듯한 숫자를 내느니 세지 않는다.</para>
///
/// <para>라인 사진을 ROI 로 잘라 라벨링했으면 그 라벨을 원본 사진의 판정으로 읽는다 (분류 · 이상탐지는 보통 그렇게 한다).
/// 어느 모델 버전이 판정했는지는 사진의 <c>mv:</c> 태그에서 읽고, 없으면 "모델 모름" 으로 묶는다
/// (그 태그를 싣기 전의 VMS 가 올린 사진이거나, 레지스트리 모델을 쓰지 않는 도구다).</para>
///
/// <para>판단 규칙은 <see cref="LineAgreement"/> 한 곳이다. <b>이 값으로 모델을 내리거나 학습을 걸지 않는다.</b></para>
/// </summary>
public sealed class LineAgreementService(MlopsDbContext db, TimeProvider clock)
{
    /// <summary>며칠 치 사진을 보는가 — 오래된 사진의 판정은 지금 라인의 모델과 멀다</summary>
    public const int Days = 90;

    /// <summary>한 번에 읽는 사진 수 상한 (최근 것부터)</summary>
    public const int MaxPhotos = 50_000;

    public const string VerdictOkTag = "verdict:ok";
    public const string VerdictNgTag = "verdict:ng";

    public async Task<LineAgreementReportDto> GetReportAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-Days);

        // 라인이 올린 원본 사진 — 잘라 만든 사진은 라벨을 나르는 쪽이지 세는 단위가 아니다
        var uploaded = await db.Images.AsNoTracking()
            .Where(i => i.Source == ImageSource.LineNg && i.SourceImageId == null && i.CreatedAt >= since && i.TagsJson.Contains("verdict:"))
            .OrderByDescending(i => i.CreatedAt).Take(MaxPhotos)
            .Select(i => new { i.Id, i.TagsJson }).ToListAsync(ct);

        var photos = new Dictionary<Guid, (bool LineOk, Guid? VersionId)>(uploaded.Count);
        foreach (var image in uploaded)
        {
            var tags = Mapping.Json(image.TagsJson, Array.Empty<string>());
            bool? lineOk = tags.Contains(VerdictOkTag, StringComparer.OrdinalIgnoreCase) ? true
                : tags.Contains(VerdictNgTag, StringComparer.OrdinalIgnoreCase) ? false : null;
            if (lineOk is null) continue;
            photos[image.Id] = (lineOk.Value, tags.Select(DlModelIdentity.TryReadVersionId).FirstOrDefault(id => id is not null));
        }

        // 사람이 마친 라벨 (분류 · 이상탐지 데이터셋) — 사진 자신의 것과 그 사진을 잘라 만든 사진의 것
        var labels = await (
            from a in db.Annotations.AsNoTracking()
            join s in db.ImageLabelStates.AsNoTracking() on new { a.DatasetId, a.ImageId } equals new { s.DatasetId, s.ImageId }
            join d in db.Datasets.AsNoTracking() on a.DatasetId equals d.Id
            join i in db.Images.AsNoTracking() on a.ImageId equals i.Id
            where a.Shape == AnnotationShape.Classification
                  && (s.Status == LabelStatus.Labeled || s.Status == LabelStatus.Reviewed)
                  && (d.TaskType == TaskType.Classification || d.TaskType == TaskType.Anomaly)
            select new { a.ImageId, i.SourceImageId, a.ClassName }).ToListAsync(ct);

        // 한 사진에 라벨이 여럿이면(여러 데이터셋 · 여러 조각) 하나라도 불량이면 불량이다 — 놓친 불량을 양품으로 덮지 않는다
        var human = new Dictionary<Guid, bool>();
        foreach (var label in labels)
        {
            var target = label.SourceImageId is { } source && photos.ContainsKey(source) ? source : label.ImageId;
            if (!photos.ContainsKey(target)) continue;
            bool ok = DatasetExportWriter.IsNormalClass(label.ClassName);
            human[target] = human.TryGetValue(target, out bool before) ? before && ok : ok;
        }

        var versionIds = photos.Values.Select(p => p.VersionId).OfType<Guid>().Distinct().ToList();
        var versions = await db.ModelVersions.AsNoTracking().Include(v => v.Model)
            .Where(v => versionIds.Contains(v.Id)).ToDictionaryAsync(v => v.Id, ct);

        var rows = photos
            // 지워진 버전의 사진은 "모델 모름" 과 섞지 않고 버린다 — 어느 쪽의 숫자도 흐리지 않게
            .Where(p => p.Value.VersionId is null || versions.ContainsKey(p.Value.VersionId.Value))
            .GroupBy(p => p.Value.VersionId)
            .Select(g =>
            {
                var result = LineAgreement.Evaluate(g.Select(p => new LinePhoto(p.Value.LineOk, human.TryGetValue(p.Key, out bool ok) ? ok : null)));
                var version = g.Key is { } id ? versions[id] : null;
                return new LineAgreementRowDto(g.Key, version?.ModelId, version?.Model.Name, version?.Number, version?.Stage,
                    result.NgPhotos, result.NgLabeled, result.Overkill, result.OverkillRate,
                    result.OkPhotos, result.OkLabeled, result.Escaped, result.EscapeRate, result.EscapeUpperBound,
                    result.Escape != EscapeKnowledge.Unknown,
                    LineAgreement.DescribeOverkill(result), LineAgreement.DescribeEscape(result));
            })
            // 운영 버전이 위, 그다음 사람이 많이 본 것. 모델을 모르는 묶음은 맨 아래
            .OrderBy(r => r.ModelVersionId is null)
            .ThenByDescending(r => r.Stage == ModelStage.Production)
            .ThenByDescending(r => r.NgLabeled + r.OkLabeled)
            .ToList();

        return new LineAgreementReportDto(now, Days, LineAgreement.MinOkSample, rows);
    }
}
