using BHS.CRG.Modules.Plan.PositionProgress;
using BHS.CRG.Modules.Ports;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BHS.CRG.Modules.Plan.Endpoints;

internal static class PositionProgressEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        const string allocation = "/api/plan/constructions/{constructionId:guid}/position-progress/allocations/{key}";
        endpoints.MapGet("/api/plan/revisions/{id:guid}/position-progress", ReadAsync)
            .RequireAuthorization(AppPolicies.Permission(PlanModule.EstimateRead));
        endpoints.MapGet(allocation, AllocationAsync)
            .RequireAuthorization(AppPolicies.Permission(PlanModule.EstimateRead));
        endpoints.MapPut(allocation, SaveAsync)
            .RequireAuthorization(AppPolicies.Permission(PlanModule.EstimateRead),
                AppPolicies.Permission(PlanModule.EstimateEdit), AppPolicies.Module("work"));
    }

    private static async Task<IResult> ReadAsync(Guid id, string? cursor, int? limit,
        PositionProgressDesk desk, CancellationToken ct) => Results.Ok(await desk.ReadAsync(id, cursor, limit, ct));

    private static async Task<IResult> AllocationAsync(Guid constructionId, string key,
        PositionProgressDesk desk, CancellationToken ct) => Results.Ok(await desk.AllocationAsync(constructionId, key, ct));

    private static async Task<IResult> SaveAsync(Guid constructionId, string key, PositionFactWrite input,
        HttpRequest request, PositionProgressDesk desk, CancellationToken ct)
    {
        await desk.SaveAsync(constructionId, key, input, request, ct);
        return Results.NoContent();
    }
}
