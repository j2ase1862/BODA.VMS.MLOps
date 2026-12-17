using System.Text.Json;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Core.Domain;
using BODA.VMS.MLOps.Server.Data;
using Microsoft.EntityFrameworkCore;

namespace BODA.VMS.MLOps.Server.Services;

/// <summary>
/// 배포 현황 — 라인이 실제로 어느 모델 버전을 받아 갔는가.
///
/// <para><b>사람이 적는 기록이 아니다.</b> 예전의 [레시피 바인딩] 화면은 "이 레시피 도구가 이 모델을 쓰기로 했다" 를 손으로 적는 곳이었는데,
/// 라인은 그 표를 읽지 않는다 — 레시피에 저장된 <c>model://</c> 참조를 따른다. 그래서 거기서 연결하거나 롤백해도 라인은 그대로였고,
/// 화면은 실제와 다른 것을 말할 수 있었다. 여기는 라인이 참조를 풀고 파일을 받을 때 남는 배포 기록(감사 로그
/// <see cref="AuditService.Delivery"/>)을 읽어 편다. 감사 로그는 덧붙이기만 하므로 여기서는 읽기만 한다.</para>
///
/// <para><b>무엇을 답하나.</b> 라인 × 모델 참조마다: 마지막으로 받아 간 버전, 그 참조가 지금 가리키는 버전, 그리고 둘의 차이.
/// 라인은 레시피를 열 때만 참조를 다시 풀기 때문에 승격이 곧바로 라인에 닿지 않는다 — "승격했는데 라인이 따라왔나" 가 이 화면의 쓸모다.
/// 판단 규칙은 <see cref="DeploymentStatus"/> 한 곳에 있다.</para>
///
/// <para><b>무엇을 못 하나.</b> 레시피·도구 단위로는 모른다 — 라인이 서버에 말하는 것은 "어느 모델의 어느 참조" 까지다.
/// 그리고 라인이 캐시로 검사를 잇는 동안(서버에 닿지 못할 때)은 기록이 없으므로, 마지막 요청이 오래된 줄은
/// "그 뒤로 묻지 않았다" 로 읽어야 한다.</para>
/// </summary>
public sealed class DeploymentStatusService(MlopsDbContext db, TimeProvider clock)
{
    /// <summary>이보다 오래된 배포 기록은 보지 않는다. 석 달 넘게 묻지 않은 라인은 지금 쓰는 라인이 아니다.</summary>
    public const int WindowDays = 90;

    /// <summary>한 번에 읽는 배포 기록 수 상한 (최근 것부터)</summary>
    public const int MaxEvents = 20000;

    private sealed record Event(DateTime At, string Action, string Line, Guid ModelId, string? Asked, Guid? VersionId);

    public async Task<DeploymentReportDto> GetReportAsync(CancellationToken ct)
    {
        var now = clock.GetUtcNow().UtcDateTime;
        var since = now.AddDays(-WindowDays);

        var logs = await db.AuditLogs.AsNoTracking()
            .Where(a => a.Category == AuditService.Delivery && a.At >= since)
            .OrderByDescending(a => a.At).Take(MaxEvents)
            .Select(a => new { a.At, a.Action, a.Actor, a.DetailsJson })
            .ToListAsync(ct);

        var events = new List<Event>(logs.Count);
        foreach (var log in logs)
            if (Parse(log.At, log.Action, log.Actor, log.DetailsJson) is { } e) events.Add(e);

        var modelIds = events.Select(e => e.ModelId).Distinct().ToList();
        var models = await db.Models.AsNoTracking().Where(m => modelIds.Contains(m.Id))
            .ToDictionaryAsync(m => m.Id, m => new { m.Name, m.TaskType }, ct);
        var versions = await db.ModelVersions.AsNoTracking().Where(v => modelIds.Contains(v.ModelId))
            .Select(v => new { v.Id, v.ModelId, v.Number, v.Stage }).ToListAsync(ct);
        var versionById = versions.ToDictionary(v => v.Id);

        // 파일을 실제로 받아 간 때 — 라인 · 버전별 가장 최근
        var downloaded = events.Where(e => e.Action == "Downloaded" && e.VersionId is not null)
            .GroupBy(e => (e.Line, e.VersionId!.Value))
            .ToDictionary(g => g.Key, g => g.Max(e => e.At));

        var rows = new List<DeploymentRowDto>();
        foreach (var group in events.Where(e => e.Asked is not null && e.Action is "Resolved" or "Refused")
                     .GroupBy(e => (e.Line, e.ModelId, Asked: e.Asked!.ToLowerInvariant())))
        {
            if (!models.TryGetValue(group.Key.ModelId, out var model)) continue;   // 계열이 지워졌다 — 보여 줄 것이 없다

            var latest = group.MaxBy(e => e.At)!;
            var lastResolved = group.Where(e => e.Action == "Resolved").MaxBy(e => e.At);
            bool refused = latest.Action == "Refused";

            var delivered = lastResolved?.VersionId is { } id ? versionById.GetValueOrDefault(id) : null;
            var (stage, number) = DeploymentStatus.ParseAsked(group.Key.Asked);
            var target = number is not null
                ? versions.FirstOrDefault(v => v.ModelId == group.Key.ModelId && v.Number == number)
                : stage is not null
                    ? versions.Where(v => v.ModelId == group.Key.ModelId && v.Stage == stage).MaxBy(v => v.Number)
                    : null;

            var state = DeploymentStatus.Evaluate(refused, delivered?.Id, target?.Id, target?.Stage);
            DateTime? downloadedAt = delivered is not null && downloaded.TryGetValue((group.Key.Line, delivered.Id), out var at) ? at : null;
            rows.Add(new DeploymentRowDto(
                group.Key.Line, group.Key.ModelId, model.Name, model.TaskType, group.Key.Asked,
                delivered?.Id, delivered?.Number, delivered?.Stage,
                lastResolved?.At, downloadedAt,
                target?.Id, target?.Number, target?.Stage,
                state, refused ? latest.At : null,
                Describe(state, group.Key.Asked, delivered?.Number, target?.Number, target?.Stage)));
        }

        // 손봐야 할 것부터: 거절 → 곧 거절될 것 → 뒤처진 것 → 최신. 그 안에서는 라인 · 모델 순
        return new DeploymentReportDto(now, since, rows
            .OrderBy(r => r.State switch
            {
                DeploymentState.Refused => 0,
                DeploymentState.WillBeRefused => 1,
                DeploymentState.Behind => 2,
                _ => 3,
            })
            .ThenBy(r => r.LineId, StringComparer.OrdinalIgnoreCase).ThenBy(r => r.ModelName, StringComparer.OrdinalIgnoreCase)
            .ThenBy(r => r.Asked, StringComparer.Ordinal)
            .ToList());
    }

    /// <summary>사람에게 보여 줄 한 줄. 무엇이 어긋났는지와 무엇을 하면 되는지를 함께 말한다.</summary>
    public static string Describe(DeploymentState state, string asked, int? delivered, int? target, ModelStage? targetStage)
    {
        var (stage, number) = DeploymentStatus.ParseAsked(asked);
        bool pinned = number is not null;
        return state switch
        {
            DeploymentState.UpToDate => $"v{delivered} 을(를) 쓰고 있습니다.",
            DeploymentState.Behind => delivered is null
                ? $"v{target} 이(가) 있는데 아직 받아 가지 않았습니다. 라인에서 레시피를 다시 열면 받습니다."
                : $"라인은 v{delivered}, 지금 그 단계는 v{target} 입니다. 라인에서 레시피를 다시 열면 v{target} 을(를) 받습니다.",
            DeploymentState.WillBeRefused when pinned && target is null =>
                $"고정한 v{number} 이(가) 지워졌습니다. 라인이 다음에 레시피를 열면 모델을 받지 못합니다 — VisionSetup 에서 레시피가 가리키는 버전을 바꾸세요.",
            DeploymentState.WillBeRefused when pinned =>
                $"고정한 v{number} 이(가) {StageText(targetStage)} 단계입니다. 라인이 다음에 레시피를 열면 모델을 받지 못합니다 — 스테이징으로 올리거나 레시피가 가리키는 버전을 바꾸세요.",
            DeploymentState.WillBeRefused =>
                $"{StageText(stage)} 단계에 버전이 없습니다. 라인이 다음에 레시피를 열면 모델을 받지 못합니다 — 버전을 그 단계로 승격하세요.",
            _ => pinned
                ? target is null
                    ? $"고정한 v{number} 이(가) 없어 내주지 않았습니다. VisionSetup 에서 레시피가 가리키는 버전을 바꾸세요."
                    : targetStage is { } s && s.IsDeployable()
                        ? $"마지막 요청은 거절했지만 지금은 v{number} 이(가) {StageText(s)} 단계라 받을 수 있습니다. 라인에서 레시피를 다시 열면 받습니다."
                        : $"고정한 v{number} 이(가) {StageText(targetStage)} 단계라 내주지 않았습니다. 스테이징으로 올리거나 레시피가 가리키는 버전을 바꾸세요."
                : stage is { } followed && !followed.IsDeployable()
                    ? $"{StageText(followed)} 단계는 라인이 따라갈 수 없어 내주지 않았습니다. 레시피의 참조를 @staging 또는 @production 으로 바꾸세요."
                    : target is null
                        ? $"{StageText(stage)} 단계에 버전이 없어 내주지 않았습니다. 버전을 그 단계로 승격하세요."
                        : $"마지막 요청은 거절했지만 지금은 v{target} 이(가) 그 단계에 있습니다. 라인에서 레시피를 다시 열면 받습니다.",
        };
    }

    private static string StageText(ModelStage? stage) => stage switch
    {
        ModelStage.Candidate => "후보",
        ModelStage.Staging => "스테이징",
        ModelStage.Production => "운영",
        ModelStage.Retired => "폐기",
        _ => "알 수 없는",
    };

    /// <summary>배포 기록 한 줄을 읽는다. 깨졌거나 옛 형식이라 모델을 알 수 없으면 건너뛴다 — 한 줄 때문에 화면 전체가 비면 안 된다.</summary>
    private static Event? Parse(DateTime at, string action, string actor, string? detailsJson)
    {
        if (string.IsNullOrEmpty(detailsJson)) return null;
        try
        {
            using var doc = JsonDocument.Parse(detailsJson);
            var root = doc.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            if (!root.TryGetProperty("modelId", out var m) || !Guid.TryParse(m.GetString(), out var modelId)) return null;

            string? Text(string name) => root.TryGetProperty(name, out var p) && p.ValueKind == JsonValueKind.String ? p.GetString() : null;
            var line = Text("lineId");
            Guid? versionId = Guid.TryParse(Text("versionId"), out var v) ? v : null;
            return new Event(at, action, string.IsNullOrWhiteSpace(line) ? actor : line!, modelId, Text("asked"), versionId);
        }
        catch (Exception ex) when (ex is JsonException or InvalidOperationException)
        {
            return null;
        }
    }
}
