using System.Text.Json;
using System.Text.Json.Serialization;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Net.Http.Headers;

namespace BHS.CRG.Api.Endpoints.Onec;

internal static class OnecNomenclatureSettings
{
    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record SourceRequest(Guid SourceId, string Profile);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    internal sealed record SettingsRequest([property: JsonRequired] bool Enabled, Guid? SourceId, string? Profile);

    internal static async Task<IResult> GetAsync(AppDbContext db, CancellationToken ct)
        => ToResult(await db.OnecSettings.AsNoTracking().SingleAsync(ct));

    internal static async Task<IResult> CheckAsync(
        HttpRequest http, OnecSourceResolver resolver, OnecNomenclatureReader reader, CancellationToken ct)
    {
        var request = await ReadBodyAsync<SourceRequest>(http, ct);
        if (request is null || request.SourceId == Guid.Empty || string.IsNullOrWhiteSpace(request.Profile))
            return Results.BadRequest(new { code = "invalid-source" });

        try
        {
            await reader.CheckAsync(resolver.Resolve(request.SourceId, request.Profile), ct);
            return Results.Ok(new { compatible = true });
        }
        catch (OnecODataException ex)
        {
            return Results.UnprocessableEntity(new { code = ex.Code });
        }
    }

    internal static async Task<IResult> PutAsync(
        HttpRequest http, AppDbContext db, OnecSourceResolver resolver,
        OnecNomenclatureReader reader, CancellationToken ct)
    {
        var seen = http.Headers.IfMatch.ToString().Trim();
        if (seen.Length == 0) return Results.BadRequest(new { code = "version-required" });
        if (EntityTagHeaderValue.TryParse(seen, out var tag))
            seen = tag.Tag.ToString().Trim('"');
        if (!Guid.TryParseExact(seen, "D", out var version) || version == Guid.Empty)
            return Results.BadRequest(new { code = "invalid-version" });
        var request = await ReadBodyAsync<SettingsRequest>(http, ct);
        if (request is null) return Results.BadRequest(new { code = "invalid-source" });
        if (!await db.OnecSettings.AnyAsync(settings => settings.Version == version, ct))
            return Changed();

        OnecSourceConnection? checkedSource = null;
        if (request.Enabled)
        {
            if (request.SourceId is not { } sourceId || sourceId == Guid.Empty || string.IsNullOrWhiteSpace(request.Profile))
                return Results.BadRequest(new { code = "invalid-source" });
            try
            {
                checkedSource = resolver.Resolve(sourceId, request.Profile);
                await reader.CheckAsync(checkedSource, ct);
            }
            catch (OnecODataException ex)
            {
                return Results.UnprocessableEntity(new { code = ex.Code });
            }
        }
        else if (request.SourceId is not null || request.Profile is not null)
        {
            return Results.BadRequest(new { code = "invalid-source" });
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Смена настройки, публикация и восстановление архива используют этот слот.
        await db.Database.ExecuteSqlAsync(
            $"SELECT id FROM onec_nomenclature_settings WHERE id = {OnecSetting.Slot} FOR UPDATE", ct);
        var current = await db.OnecSettings.SingleAsync(ct);
        if (current.Version != version) return Changed();

        if (checkedSource is not null)
        {
            var known = await db.OnecSources.FindAsync([checkedSource.SourceId], ct);
            if (known is null)
                db.OnecSources.Add(new OnecSource { Id = checkedSource.SourceId, Profile = checkedSource.Profile });
            else if (!string.Equals(known.Profile, checkedSource.Profile, StringComparison.Ordinal))
                return Results.Conflict(new { code = "source-profile-changed" });

            current.SourceId = checkedSource.SourceId;
            current.Profile = checkedSource.Profile;
            current.Fingerprint = checkedSource.Fingerprint;
        }
        else
        {
            current.Fingerprint = null;
        }
        current.Enabled = request.Enabled;
        current.Version = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return ToResult(current);
    }

    private static IResult Changed() => Results.Conflict(new { code = "settings-changed" });

    private static IResult ToResult(OnecSetting setting)
        => Results.Ok(new { setting.SourceId, setting.Profile, setting.Enabled, setting.Version });

    private static async Task<T?> ReadBodyAsync<T>(HttpRequest request, CancellationToken ct) where T : class
    {
        if (!request.HasJsonContentType()) return null;
        try { return await request.ReadFromJsonAsync<T>(ct); }
        catch (JsonException) { return null; }
    }
}
