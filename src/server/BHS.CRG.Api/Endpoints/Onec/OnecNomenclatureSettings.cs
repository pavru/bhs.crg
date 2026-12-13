using BHS.CRG.Application.Activity;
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
    internal sealed record SettingsRequest(
        string? Operation, bool? Enabled, Guid? SourceId, string? Profile,
        string? BaseUrl, string? Username, string? Password, bool AllowLocalHttp, bool Confirmed);

    internal static async Task<IResult> GetAsync(
        AppDbContext db, OnecSourceResolver resolver, OnecPasswordProtector protector, CancellationToken ct)
        => await ToResultAsync(db, await db.OnecSettings.AsNoTracking().SingleAsync(ct), resolver, protector, ct);

    internal static async Task<IResult> CheckAsync(
        HttpRequest http, AppDbContext db, OnecSourceResolver resolver,
        OnecPasswordProtector protector, OnecNomenclatureReader reader, CancellationToken ct)
    {
        if (await ReadBodyAsync(http, ct) is not { } request)
            return Bad("invalid-source");

        var current = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        try
        {
            if (request.Operation is null && !current.Managed && request.SourceId is { } sourceId
                && request.Profile is { } profile)
            {
                await reader.CheckAsync(resolver.Resolve(sourceId, profile), ct);
            }
            else
            {
                if (!TryReadVersion(http, out var version, out var error)) return error!;
                if (version != current.Version) return Changed();
                var candidate = BuildCandidate(current, request, resolver, protector, checkOnly: true);
                if (!await IsKnownReturnAsync(db, request, candidate, ct)) return Bad("invalid-source");
                await reader.CheckConnectionAsync(candidate.Verification, ct);
            }
            return Results.Ok(new { compatible = true });
        }
        catch (OnecODataException ex)
        {
            return CheckFailure(ex);
        }
    }

    internal static async Task<IResult> PutAsync(
        HttpRequest http, AppDbContext db, OnecSourceResolver resolver, OnecPasswordProtector protector,
        OnecNomenclatureReader reader, IActivityLog journal, CancellationToken ct)
    {
        if (!TryReadVersion(http, out var version, out var error)) return error!;
        if (await ReadBodyAsync(http, ct) is not { } request) return Bad("invalid-source");

        var seen = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        if (seen.Version != version) return Changed();

        var operation = request.Operation;
        var legacy = operation is null;
        if (legacy && (seen.Managed || request.Enabled is null))
            return Bad("invalid-operation");

        var disable = operation == "disable" || legacy && request.Enabled == false;
        OnecSettingsCandidate? candidate = null;
        OnecSourceConnection? oldConnection = null;
        try
        {
            if (disable)
            {
                if (legacy && (request.SourceId is not null || request.Profile is not null))
                    return Bad("invalid-source");
            }
            else if (legacy)
            {
                if (request.SourceId is not { } sourceId || string.IsNullOrWhiteSpace(request.Profile))
                    return Bad("invalid-source");
                oldConnection = resolver.Resolve(sourceId, request.Profile);
                await reader.CheckAsync(oldConnection, ct);
            }
            else
            {
                candidate = BuildCandidate(seen, request, resolver, protector, checkOnly: false);
                if (!await IsKnownReturnAsync(db, request, candidate, ct)) return Bad("invalid-source");
                await reader.CheckConnectionAsync(candidate.Verification, ct);
            }
        }
        catch (OnecODataException ex)
        {
            return CheckFailure(ex);
        }

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var locked = await OnecRefreshState.LockSettingsAsync(db, ct);
        if (locked.Version != version) return Changed();
        db.OnecSettings.Attach(locked);

        var connection = candidate?.Connection ?? oldConnection;
        if (connection is not null)
        {
            var known = await db.OnecSources.FindAsync([connection.SourceId], ct);
            if (known is null)
                db.OnecSources.Add(new OnecSource { Id = connection.SourceId, Profile = connection.Profile });
            else if (!string.Equals(known.Profile, connection.Profile, StringComparison.Ordinal))
                return Results.Conflict(new { code = "source-profile-changed" });

            locked.SourceId = connection.SourceId;
            locked.Profile = connection.Profile;
            locked.Fingerprint = connection.Fingerprint;
        }
        if (candidate is not null)
        {
            locked.Managed = true;
            locked.BaseUrl = candidate.BaseUrl;
            locked.Username = candidate.Username;
            locked.ProtectedPassword = candidate.ProtectedPassword;
            locked.AllowLocalHttp = candidate.AllowLocalHttp;
        }
        locked.Enabled = !disable && operation switch
        {
            "replace" or "return" => false,
            "enable" => true,
            null => request.Enabled == true,
            _ => seen.Enabled,
        };
        locked.Version = Guid.NewGuid();
        await db.SaveChangesAsync(ct);
        var change = operation switch
        {
            "replace" => "Выбрана новая инфобаза",
            "return" => "Выбрана прежняя инфобаза",
            "migrate" => "Перенесены реквизиты OnecOData",
            _ when disable => "Обмен выключен",
            "enable" or null => "Обмен включён",
            _ => "Реквизиты сохранены",
        };
        await journal.RecordAsync(ActivityActions.OnecConnectionChanged, locked.SourceId?.ToString("D"),
            "1С УНФ", after: change, ct: ct);
        await tx.CommitAsync(ct);
        return await ToResultAsync(db, locked, resolver, protector, ct);
    }

    private static OnecSettingsCandidate BuildCandidate(
        OnecSetting current, SettingsRequest request, OnecSourceResolver resolver,
        OnecPasswordProtector protector, bool checkOnly)
    {
        const string profile = OnecSourceResolver.UnfProfile;
        if (request.Profile is not null && request.Profile != profile)
            throw new OnecODataException("unsupported-profile");

        if (request.Operation == "migrate")
        {
            if (current.Managed || current.SourceId is { } id && id != resolver.LegacySourceId
                || current.Profile is { } selectedProfile && selectedProfile != profile)
                throw new OnecODataException("legacy-source-conflict");
            RequireConfirmation(request, checkOnly);
            var (legacy, url, login, password, allowHttp) = resolver.ReadLegacyCredentials();
            if (current.Enabled && current.Fingerprint != legacy.Fingerprint)
                throw new OnecODataException("route-not-confirmed");
            var connection = OnecSourceResolver.CreateManaged(legacy.SourceId, profile, url, login, password, allowHttp);
            return new(connection, url, login, checkOnly ? null : protector.Protect(password), allowHttp,
                connection.RestrictToLegacyRoute(legacy));
        }

        var sourceId = request.Operation switch
        {
            "save" => current.SourceId ?? Guid.NewGuid(),
            "replace" when current.SourceId is not null => Guid.NewGuid(),
            "return" when request.SourceId is { } target && target != Guid.Empty && target != current.SourceId => target,
            "enable" when current.Managed && current.SourceId is { } id => id,
            _ => throw new OnecODataException("invalid-operation"),
        };
        var enable = request.Operation == "enable";
        var allowLocalHttp = enable ? current.AllowLocalHttp : request.AllowLocalHttp;
        var urlToUse = OnecSourceResolver.ParseRoot(enable ? current.BaseUrl : request.BaseUrl, allowLocalHttp).AbsoluteUri;
        var username = enable ? current.Username : request.Username;
        if (string.IsNullOrWhiteSpace(username) || username.Length > 256)
            throw new OnecODataException("credentials-not-configured");

        var sameSource = current.SourceId == sourceId && request.Operation != "return";
        var sameRoot = string.Equals(current.BaseUrl, urlToUse, StringComparison.Ordinal);
        var canKeepPassword = current.Managed && sameSource && sameRoot
            && string.Equals(current.Username, username, StringComparison.Ordinal);
        if (request.Operation is "replace" or "return" || sameSource && !sameRoot)
            RequireConfirmation(request, checkOnly);

        var supplied = enable ? null : request.Password;
        if (supplied?.Length > 4096) throw new OnecODataException("credentials-not-configured");
        var passwordToUse = string.IsNullOrEmpty(supplied)
            ? canKeepPassword ? protector.Unprotect(current.ProtectedPassword) : null
            : supplied;
        if (passwordToUse is null) throw new OnecODataException("password-required");
        var resolved = OnecSourceResolver.CreateManaged(sourceId, profile, urlToUse, username, passwordToUse, allowLocalHttp);
        var protectedPassword = checkOnly || string.IsNullOrEmpty(supplied)
            ? current.ProtectedPassword : protector.Protect(passwordToUse);
        return new(resolved, urlToUse, username, protectedPassword, allowLocalHttp);
    }

    private static Task<bool> IsKnownReturnAsync(
        AppDbContext db, SettingsRequest request, OnecSettingsCandidate candidate, CancellationToken ct)
        => request.Operation != "return" ? Task.FromResult(true) : db.OnecSources.AnyAsync(
            source => source.Id == candidate.Connection.SourceId && source.Profile == candidate.Connection.Profile, ct);

    private static void RequireConfirmation(SettingsRequest request, bool checkOnly)
    {
        if (!request.Confirmed && !checkOnly) throw new OnecODataException("confirmation-required");
    }

    private static bool TryReadVersion(HttpRequest http, out Guid version, out IResult? error)
    {
        var seen = http.Headers.IfMatch.ToString().Trim();
        if (EntityTagHeaderValue.TryParse(seen, out var tag) && !tag.IsWeak)
            seen = tag.Tag.ToString().Trim('"');
        if (Guid.TryParseExact(seen, "D", out version) && version != Guid.Empty)
        {
            error = null;
            return true;
        }

        error = Bad(seen.Length == 0 ? "version-required" : "invalid-version");
        return false;
    }

    private static IResult Changed() => Results.Conflict(new { code = "settings-changed" });

    private static IResult Bad(string code) => Results.BadRequest(new { code });

    private static IResult CheckFailure(OnecODataException ex) => ex.Directions is { } directions
        ? Results.UnprocessableEntity(new { code = ex.Code, directions })
        : Results.UnprocessableEntity(new { code = ex.Code });

    private static async Task<IResult> ToResultAsync(
        AppDbContext db, OnecSetting setting, OnecSourceResolver resolver, OnecPasswordProtector protector,
        CancellationToken ct)
    {
        var sources = await db.OnecSources.AsNoTracking().OrderBy(source => source.Id)
            .Select(source => new
            {
                source.Id, source.Profile,
                PublishedAt = db.OnecGenerations.Where(generation => generation.Id == source.CurrentGenerationId)
                    .Select(generation => (DateTimeOffset?)generation.PublishedAt).FirstOrDefault(),
            }).ToArrayAsync(ct);
        var hasLegacy = !setting.Managed && resolver.HasLegacyConfiguration;
        var legacy = hasLegacy ? resolver.DescribeLegacy() : null;
        return Results.Ok(new
        {
            setting.SourceId, setting.Profile, setting.Enabled, setting.Version, setting.Managed,
            setting.BaseUrl, setting.Username, setting.AllowLocalHttp,
            HasPassword = setting.ProtectedPassword is not null,
            PasswordAvailable = protector.Unprotect(setting.ProtectedPassword) is not null,
            LegacyAvailable = hasLegacy,
            Legacy = legacy is { } info ? new { resolver.LegacySourceId, info.BaseUrl, info.Username } : null,
            LegacyConflict = hasLegacy && setting.SourceId is { } id && id != resolver.LegacySourceId,
            Sources = sources,
        });
    }

    private static async Task<SettingsRequest?> ReadBodyAsync(HttpRequest request, CancellationToken ct)
    {
        if (!request.HasJsonContentType()) return null;
        try { return await request.ReadFromJsonAsync<SettingsRequest>(ct); }
        catch (JsonException) { return null; }
    }

    private sealed record OnecSettingsCandidate(
        OnecSourceConnection Connection, string BaseUrl, string Username, string? ProtectedPassword, bool AllowLocalHttp,
        OnecSourceConnection? LegacyVerification = null)
    {
        internal OnecSourceConnection Verification => LegacyVerification ?? Connection;
    }
}
