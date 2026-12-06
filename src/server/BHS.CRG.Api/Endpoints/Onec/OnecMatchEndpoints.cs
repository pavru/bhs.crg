using System.Data;
using System.Globalization;
using System.Numerics;
using System.Security.Claims;
using System.Security.Cryptography;
using System.Text;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Onec;

internal static class OnecMatchEndpoints
{
    private const OnecEntityKind Kind = OnecEntityKind.Nomenclature;
    private static readonly string CatalogReadPolicy = AppPolicies.Permission(CorePermissions.CatalogRead);
    internal sealed record Assignment(Guid LocalPositionId);
    private sealed record Context(OnecSetting Setting, Guid SourceId, Guid GenerationId, Guid RefKey);
    private sealed record Detail(Guid SourceId, Guid GenerationId, Guid RefKey, string ExternalStatus,
        bool HasMatch, OnecMatchTargets.Summary? Target, Guid? ChangedBy, DateTimeOffset? ChangedAt, string Version);

    internal static void Map(RouteGroupBuilder read)
    {
        read.MapGet("/match-targets", OnecMatchTargets.SearchAsync).RequireAuthorization(CatalogReadPolicy);
        read.MapGet("/matches/{sourceId:guid}/missing", MissingAsync);
        const string position = "/matches/{sourceId:guid}/positions/{refKey:guid}";
        read.MapGet(position, GetAsync);
        var write = read.MapGroup("").RequireAuthorization(AppPolicies.Permission(CorePermissions.OnecNomenclatureMatch));
        write.MapPut(position, PutAsync).RequireAuthorization(CatalogReadPolicy);
        write.MapDelete(position, DeleteAsync);
    }

    internal static IResult Conflict(string code) => Results.Conflict(new { code });

    private static async Task<IResult> GetAsync(Guid sourceId, Guid refKey, Guid generationId,
        AppDbContext db, ClaimsPrincipal user, IAuthorizationService authorization, CancellationToken ct)
    {
        if (refKey == Guid.Empty) return Results.BadRequest(new { code = "invalid-key" });
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var setting = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        if (await RefuseContextAsync(db, setting, sourceId, generationId, ct) is { } refusal) return refusal;
        var context = new Context(setting, sourceId, generationId, refKey);
        var node = await NodeAsync(db, context, ct);
        var match = await db.OnecMatches.AsNoTracking().SingleOrDefaultAsync(m =>
            m.SourceId == sourceId && m.Kind == Kind && m.RefKey == refKey, ct);
        if (node is null && match?.LocalPositionId is null) return Results.NotFound();
        var canReadTargets = await CanReadTargetsAsync(user, authorization);
        return Results.Ok(await DescribeAsync(db, context, node, match, canReadTargets, ct));
    }

    private static async Task<IResult> MissingAsync(Guid sourceId, Guid generationId, int? offset, int? limit,
        AppDbContext db, ClaimsPrincipal user, IAuthorizationService authorization, CancellationToken ct)
    {
        if (!OnecNomenclatureQueries.PageIsValid(offset, limit)) return OnecNomenclatureQueries.InvalidPage();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var setting = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        if (await RefuseContextAsync(db, setting, sourceId, generationId, ct) is { } refusal) return refusal;
        var page = await db.OnecMatches.AsNoTracking()
            .Where(m => m.SourceId == sourceId && m.Kind == Kind && m.LocalPositionId != null &&
                !db.OnecNodes.Any(n => n.GenerationId == generationId && n.Kind == Kind && n.RefKey == m.RefKey))
            .OrderBy(m => m.RefKey).Skip(offset ?? 0).Take((limit ?? OnecNomenclatureQueries.DefaultPageSize) + 1)
            .ToListAsync(ct);
        var items = OnecNomenclatureQueries.TrimPage(page, offset, limit, out var nextOffset);
        var canReadTargets = await CanReadTargetsAsync(user, authorization);
        var summaries = await SummariesAsync(db, items, canReadTargets, ct);
        return Results.Ok(new
        {
            sourceId, generationId, nextOffset,
            items = items.Select(m => Describe(new(setting, sourceId, generationId, m.RefKey), null, m, summaries))
        });
    }

    private static Task<IResult> PutAsync(Guid sourceId, Guid refKey, Guid generationId, Assignment body,
        HttpRequest request, AppDbContext db, IDomainObjectRepository records, TimeProvider time, CancellationToken ct) =>
        body.LocalPositionId == Guid.Empty
            ? Task.FromResult<IResult>(Results.BadRequest(new { code = "invalid-target" }))
            : WriteAsync(sourceId, refKey, generationId, body.LocalPositionId, request, db, records, time, ct);

    private static Task<IResult> DeleteAsync(Guid sourceId, Guid refKey, Guid generationId,
        HttpRequest request, AppDbContext db, IDomainObjectRepository records, TimeProvider time, CancellationToken ct) =>
        WriteAsync(sourceId, refKey, generationId, null, request, db, records, time, ct);

    private static async Task<IResult> WriteAsync(Guid sourceId, Guid refKey, Guid generationId, Guid? targetId,
        HttpRequest request, AppDbContext db, IDomainObjectRepository records, TimeProvider time, CancellationToken ct)
    {
        if (refKey == Guid.Empty) return Results.BadRequest(new { code = "invalid-key" });
        if (!SeenVersion.TryRead(request, out var seen) || seen is null)
            return Results.BadRequest(new { code = "if-match-required" });
        var author = Guid.Parse(request.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? request.HttpContext.User.FindFirstValue("sub")!);

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        if (await RefuseContextAsync(db, setting, sourceId, generationId, ct) is { } refusal) return refusal;
        var context = new Context(setting, sourceId, generationId, refKey);
        var match = await db.OnecMatches.FindAsync([sourceId, Kind, refKey], ct);
        if (!string.Equals(seen, Version(context, match), StringComparison.Ordinal)) return Conflict("match-changed");
        var node = await NodeAsync(db, context, ct);
        await using var targetLock = targetId is { } id ? await records.ReadForUpdateAsync([id], ct) : null;
        if (targetId is { } candidate)
        {
            if (node is not { IsFolder: false, DeletionMark: false }) return Conflict("external-ineligible");
            var targets = await OnecMatchTargets.LoadAsync(db, ct);
            if (await targets.RefuseTargetAsync(candidate, ct) is { } invalid) return invalid;
        }
        else if (match?.LocalPositionId is null) return Conflict("match-absent");

        if (match?.LocalPositionId != targetId)
        {
            if (match is null)
            {
                match = new OnecMatch { SourceId = sourceId, RefKey = refKey };
                db.OnecMatches.Add(match);
            }
            match.LocalPositionId = targetId;
            match.Revision = Guid.NewGuid();
            match.ChangedBy = author;
            match.ChangedAt = time.GetUtcNow();
            try { await db.SaveChangesAsync(ct); }
            catch (DbUpdateException ex) when (DbFailure.IsUniqueViolationOf(ex, OnecMatch.PrimaryKey))
            {
                return Conflict("match-changed");
            }
        }

        // PUT уже прошёл ворота каталога. У успешного DELETE цель пуста.
        var result = await DescribeAsync(db, context, node, match, targetId.HasValue, ct);
        await tx.CommitAsync(ct);
        return Results.Ok(result);
    }

    private static async Task<IResult?> RefuseContextAsync(AppDbContext db, OnecSetting setting,
        Guid sourceId, Guid generationId, CancellationToken ct)
    {
        if (setting.SourceId != sourceId) return Conflict("source-changed");
        var generation = await OnecNomenclatureQueries.CurrentGenerationAsync(db, sourceId, ct);
        return generation?.Id == generationId ? null : Conflict("generation-changed");
    }

    private static Task<OnecNode?> NodeAsync(AppDbContext db, Context context, CancellationToken ct) =>
        db.OnecNodes.AsNoTracking().SingleOrDefaultAsync(n =>
            n.GenerationId == context.GenerationId && n.Kind == Kind && n.RefKey == context.RefKey, ct);

    internal static async Task<bool> CanReadTargetsAsync(ClaimsPrincipal user, IAuthorizationService authorization) =>
        (await authorization.AuthorizeAsync(user, CatalogReadPolicy)).Succeeded;

    private static async Task<Detail> DescribeAsync(AppDbContext db, Context context,
        OnecNode? node, OnecMatch? match, bool canReadTargets, CancellationToken ct) =>
        Describe(context, node, match, await SummariesAsync(db, match is null ? [] : [match], canReadTargets, ct));

    internal static async Task<Dictionary<Guid, OnecMatchTargets.Summary>?> SummariesAsync(
        AppDbContext db, IReadOnlyCollection<OnecMatch> matches, bool canReadTargets, CancellationToken ct)
    {
        if (!canReadTargets) return null;
        var ids = matches.Select(match => match.LocalPositionId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return [];
        var targets = await OnecMatchTargets.LoadAsync(db, ct);
        return await targets.SummariesAsync(ids, ct);
    }

    private static Detail Describe(Context c, OnecNode? node, OnecMatch? match,
        Dictionary<Guid, OnecMatchTargets.Summary>? summaries) =>
        new(c.SourceId, c.GenerationId, c.RefKey, node switch
        {
            null => "missing",
            { IsFolder: true } => "folder",
            { DeletionMark: true } => "markedForDeletion",
            _ => "eligible"
        }, match?.LocalPositionId is not null, OnecMatchTargets.GetSummary(summaries, match?.LocalPositionId),
            match?.ChangedBy, match?.ChangedAt, Version(c, match));

    // SeenVersion принимает десятичные токены. Полный хеш сохраняет привязку к контексту.
    private static string Version(Context c, OnecMatch? match)
    {
        var key = $"{c.SourceId:N}/{c.GenerationId:N}/{c.RefKey:N}/{c.Setting.Version:N}/{match?.Revision:N}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new BigInteger(hash, isUnsigned: true, isBigEndian: true).ToString(CultureInfo.InvariantCulture);
    }
}
