using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Endpoints.Onec;

internal static class OnecNomenclatureEndpoints
{
    private const string Root = "/api/onec/nomenclature";

    internal static void MapOnecNomenclatureEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup(Root);
        var admin = routes.MapGroup("/settings").RequireAuthorization(AppPolicies.Permission(CorePermissions.SystemManage));
        admin.MapGet("", OnecNomenclatureSettings.GetAsync);
        admin.MapPut("", OnecNomenclatureSettings.PutAsync);
        admin.MapPost("/check", OnecNomenclatureSettings.CheckAsync);

        var directions = routes.MapGroup("").RequireAuthorization(OnecNomenclatureAccess.ReadOperationPolicy);
        directions.MapGet("/status", OnecNomenclatureQueries.StatusAsync);
        directions.MapGet("/snapshot", OnecNomenclatureQueries.SnapshotAsync);

        var read = routes.MapGroup("").RequireAuthorization(OnecNomenclatureAccess.ReadPolicies);
        read.MapGet("/attempts", OnecNomenclatureQueries.AttemptsAsync)
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.OnecHistoryRead));
        OnecMatchEndpoints.Map(read);

        routes.MapPost("/refresh", RefreshAsync).RequireAuthorization(OnecNomenclatureAccess.RefreshOperationPolicy);
    }

    private static async Task<IResult> RefreshAsync(
        string? direction, OnecRefreshService service, IOnecRefreshAccess access, ClaimsPrincipal user, CancellationToken ct)
    {
        var userId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
        try
        {
            var scope = await access.RefreshScopeAsync(userId);
            if (direction is not null)
            {
                var requested = OnecNomenclatureQueries.ParseDirection(direction);
                if (requested == OnecSnapshotScope.None) return Results.BadRequest(new { code = "invalid-direction" });
                scope &= requested;
            }
            if (scope == OnecSnapshotScope.None) return Results.Forbid();
            var attemptId = await service.EnqueueAsync(userId, ct, scope);
            direction ??= (scope & OnecSnapshotScope.Stock) != 0 ? null
                : (scope & OnecSnapshotScope.WorkTypes) != 0 ? "work-types"
                : (scope & OnecSnapshotScope.Projects) != 0 ? "projects" : "units";
            var statusUrl = direction is null ? Root + "/status" : Root + "/status?direction=" + direction;
            return Results.Accepted(statusUrl, new { attemptId, statusUrl });
        }
        catch (ConflictException)
        {
            return Results.Conflict(new { code = "source-not-active" });
        }
        catch (OnecODataException ex)
        {
            return Results.Conflict(new { code = ex.Code });
        }
    }
}
