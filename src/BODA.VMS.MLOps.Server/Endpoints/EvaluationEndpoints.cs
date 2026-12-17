using System.Security.Claims;
using BODA.VMS.MLOps.Contracts.Models;
using BODA.VMS.MLOps.Server.Auth;
using BODA.VMS.MLOps.Server.Services;

namespace BODA.VMS.MLOps.Server.Endpoints;

/// <summary>
/// 평가 — 모델 버전을 굳은 데이터셋 판에 돌려 정답과 견준다. 승격을 정하는 Engineer 이상이 돌리고 본다.
/// 서버 안의 대기열로 한 번에 하나씩 돌므로, 만드는 호출은 곧바로 돌아오고 진행은 목록을 다시 불러 본다.
/// </summary>
public static class EvaluationEndpoints
{
    public static RouteGroupBuilder MapEvaluationEndpoints(this RouteGroupBuilder api)
    {
        api.MapPost("/model-versions/{id:guid}/evaluations", async (Guid id, CreateEvaluationRequest req, EvaluationService svc,
            ClaimsPrincipal p, CancellationToken ct) =>
        {
            var dto = await svc.CreateAsync(id, req, CurrentUser.From(p), ct);
            return Results.Accepted($"/api/evaluations/{dto.Id}", dto);
        }).WithTags("Evaluations").RequireAuthorization(Policies.Engineer);

        api.MapGet("/model-versions/{id:guid}/evaluations", async (Guid id, EvaluationService svc, CancellationToken ct) =>
            Results.Ok(await svc.ListAsync(id, ct))).WithTags("Evaluations").RequireAuthorization(Policies.Engineer);

        api.MapGet("/evaluations/{id:guid}", async (Guid id, EvaluationService svc, CancellationToken ct) =>
            Results.Ok(await svc.GetAsync(id, ct))).WithTags("Evaluations").RequireAuthorization(Policies.Engineer);

        api.MapDelete("/evaluations/{id:guid}", async (Guid id, EvaluationService svc, ClaimsPrincipal p, CancellationToken ct) =>
        {
            await svc.DeleteAsync(id, CurrentUser.From(p), ct);
            return Results.NoContent();
        }).WithTags("Evaluations").RequireAuthorization(Policies.Engineer);

        return api;
    }
}
