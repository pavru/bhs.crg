using BHS.CRG.Application.Branding;
using BHS.CRG.Application.Updates;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.Net.Http.Headers;

namespace BHS.CRG.Api.Endpoints.Field;

internal static class FieldEndpoints
{
    internal static void MapFieldEndpoints(this IEndpointRouteBuilder app)
    {
        var modules = app.ServiceProvider.GetRequiredService<ModuleRegistry>();
        if (modules.Enabled.OfType<IFieldReportExchange>().SingleOrDefault() is not { } exchange) return;

        var field = app.MapGroup("/api/field");
        var (release, _) = AppVersion.SplitInformational(AppVersion.InformationalOf(typeof(FieldEndpoints).Assembly));
        var androidReleaseVersionCode = AndroidReleaseVersion.VersionCode(release);
        exchange.MapReports(field.MapGroup("/v1"));
        field.MapGet("/info", async (IBrandingService branding, InstanceIdentityStore identity, IConfiguration configuration,
            HttpResponse response, CancellationToken ct) =>
        {
            var info = await branding.GetAsync(ct);
            var instance = await identity.ReadAsync(ct);
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new
            {
                organizationName = info.ProductName,
                logoUrl = info.HasLogo ? "/api/field/info/logo" : null,
                protocolVersions = new[] { 1 },
                minimumSenderVersionCode = exchange.GetMinimumSenderVersionCode(response.HttpContext.RequestServices),
                androidReleaseVersionCode,
                dailyAssignmentEntry = true,
                extraSiteAssignments = true,
                nonProjectReports = true,
                instanceId = instance.InstanceId,
                officeNetworkOnly = configuration.GetValue<bool>("Field:OfficeNetworkOnly"),
            });
        }).AllowAnonymous().RequireRateLimiting("field-info");

        field.MapGet("/info/logo", async (IBrandingService branding, HttpResponse response, CancellationToken ct) =>
        {
            var logo = await branding.GetLogoAsync(ct);
            if (logo is null) return Results.NotFound(new { reason = "logo-unavailable" });
            response.Headers.CacheControl = "no-cache";
            return Results.File(logo.Content, logo.MimeType, entityTag: EntityTagHeaderValue.Parse(logo.ETag));
        }).AllowAnonymous().RequireRateLimiting("field-info");

        field.MapGet("/ping", (HttpResponse response) =>
        {
            response.Headers.CacheControl = "no-store";
            return Results.Ok(new { ok = true });
        }).AllowAnonymous();
    }
}
