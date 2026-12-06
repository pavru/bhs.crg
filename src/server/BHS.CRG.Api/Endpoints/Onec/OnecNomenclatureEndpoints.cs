using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Common;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Endpoints.Onec;

internal static class OnecNomenclatureEndpoints
{
    private const string Root = "/api/onec/nomenclature";

    internal static void MapOnecNomenclatureEndpoints(this IEndpointRouteBuilder app)
    {
        var routes = app.MapGroup(Root);
        var admin = routes.MapGroup("/settings").RequireAuthorization(AppPolicies.Permission(CorePermissions.SystemManage));
        admin.MapGet("", (AppDbContext db, CancellationToken ct) => OnecNomenclatureSettings.GetAsync(db, ct));
        admin.MapPut("", OnecNomenclatureSettings.PutAsync);
        admin.MapPost("/check", OnecNomenclatureSettings.CheckAsync);

        var read = routes.MapGroup("").RequireAuthorization(AppPolicies.Permission(CorePermissions.OnecNomenclatureRead));
        read.MapGet("/status", OnecNomenclatureQueries.StatusAsync);
        read.MapGet("/attempts", OnecNomenclatureQueries.AttemptsAsync);
        read.MapGet("/snapshot", OnecNomenclatureQueries.SnapshotAsync);
        OnecMatchEndpoints.Map(read);

        routes.MapPost("/refresh", RefreshAsync).RequireAuthorization(
            AppPolicies.Permission(CorePermissions.OnecNomenclatureRefresh),
            AppPolicies.Permission(CorePermissions.OnecNomenclatureRead));
    }

    private static async Task<IResult> RefreshAsync(
        OnecRefreshService service, ClaimsPrincipal user, CancellationToken ct)
    {
        var userId = Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
        try
        {
            var attemptId = await service.EnqueueAsync(userId, ct);
            return Results.Accepted(Root + "/status", new { attemptId, statusUrl = Root + "/status" });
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
