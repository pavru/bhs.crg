using System.Globalization;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Endpoints.Settings;

internal static class InstanceIdentityEndpoints
{
    internal static void MapInstanceIdentityEndpoints(this IEndpointRouteBuilder app)
    {
        var identity = app.MapGroup("/api/settings/instance-identity")
            .RequireAuthorization(AppPolicies.Permission(CorePermissions.SystemManage));

        identity.MapGet("", async (InstanceIdentityStore store, CancellationToken ct) =>
            Results.Ok(await store.ReadAsync(ct)));

        identity.MapPost("/fork", async (HttpRequest request, InstanceIdentityStore store, CancellationToken ct) =>
        {
            if (RequireVersion(request, out var version) is { } refused) return refused;
            return Results.Ok(await store.ForkAsync(version, ct));
        });
    }

    internal static IResult? RequireVersion(HttpRequest request, out long version)
    {
        version = 0;
        if (!SeenVersion.TryRead(request, out var seen))
            return Results.BadRequest(new { error = SeenVersion.Malformed });
        if (seen is null)
            return Results.BadRequest(new { error = "Укажите версию идентичности экземпляра в заголовке If-Match." });
        return long.TryParse(seen, NumberStyles.None, CultureInfo.InvariantCulture, out version)
            ? null
            : Results.BadRequest(new { error = SeenVersion.Malformed });
    }
}
