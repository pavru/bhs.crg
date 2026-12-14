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
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Onec;

internal static class OnecMatchEndpoints
{
    private const OnecEntityKind Kind = OnecEntityKind.Nomenclature;
    internal sealed record Assignment(Guid LocalPositionId);
    private sealed record Context(OnecSetting Setting, Guid SourceId, Guid GenerationId, Guid RefKey, bool Incomplete);
    private sealed record Detail(Guid SourceId, Guid GenerationId, Guid RefKey, string ExternalStatus,
        bool HasMatch, OnecMatchTargets.Summary? Target, Guid? ChangedBy, DateTimeOffset? ChangedAt, string Version);

    internal static void Map(RouteGroupBuilder read)
    {
        read.MapGet("/match-targets", OnecMatchTargets.SearchAsync);
        read.MapGet("/matches/{sourceId:guid}/missing", MissingAsync);
        const string position = "/matches/{sourceId:guid}/positions/{refKey:guid}";
        read.MapGet(position, GetAsync);
        var write = read.MapGroup("").RequireAuthorization(OnecNomenclatureAccess.MatchPolicies);
        write.MapPut(position, PutAsync);
        write.MapDelete(position, DeleteAsync);
    }

    internal static IResult Conflict(string code) => Results.Conflict(new { code });

    private static async Task<IResult> GetAsync(Guid sourceId, Guid refKey, Guid generationId,
        AppDbContext db, CancellationToken ct)
    {
        if (refKey == Guid.Empty) return Results.BadRequest(new { code = "invalid-key" });
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var setting = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        if (await RefuseContextAsync(db, setting, sourceId, generationId, ct) is { } refusal) return refusal;
        var context = new Context(setting, sourceId, generationId, refKey, await IsIncompleteAsync(db, generationId, ct));
        var node = await NodeAsync(db, context, ct);
        var match = await db.OnecMatches.AsNoTracking().SingleOrDefaultAsync(m =>
            m.SourceId == sourceId && m.Kind == Kind && m.RefKey == refKey, ct);
        if (match?.LocalPositionId is null && (node is null ||
            !context.Incomplete && (node.VisibleIn & OnecSnapshotScope.Stock) == 0))
            return Results.NotFound();
        return Results.Ok(await DescribeAsync(db, context, node, match, ct));
    }

    private static async Task<IResult> MissingAsync(Guid sourceId, Guid generationId, int? offset, int? limit,
        AppDbContext db, CancellationToken ct)
    {
        if (!OnecNomenclatureQueries.PageIsValid(offset, limit)) return OnecNomenclatureQueries.InvalidPage();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var setting = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        if (await RefuseContextAsync(db, setting, sourceId, generationId, ct) is { } refusal) return refusal;
        var incomplete = await IsIncompleteAsync(db, generationId, ct);
        var page = await db.OnecMatches.AsNoTracking()
            .Where(m => m.SourceId == sourceId && m.Kind == Kind && m.LocalPositionId != null &&
                !db.OnecNodes.Any(n => n.GenerationId == generationId && n.Kind == Kind && n.RefKey == m.RefKey &&
                    (incomplete || (n.VisibleIn & OnecSnapshotScope.Stock) != 0)))
            .OrderBy(m => m.RefKey).Skip(offset ?? 0).Take((limit ?? OnecNomenclatureQueries.DefaultPageSize) + 1)
            .ToListAsync(ct);
        var items = OnecNomenclatureQueries.TrimPage(page, offset, limit, out var nextOffset);
        var summaries = await SummariesAsync(db, items, ct);
        var keys = items.Select(match => match.RefKey).ToArray();
        var nodes = await db.OnecNodes.AsNoTracking().Where(node => node.GenerationId == generationId &&
            node.Kind == Kind && keys.Contains(node.RefKey)).ToDictionaryAsync(node => node.RefKey, ct);
        return Results.Ok(new
        {
            sourceId, generationId, nextOffset,
            items = items.Select(m => Describe(new(setting, sourceId, generationId, m.RefKey, incomplete),
                nodes.GetValueOrDefault(m.RefKey), m, summaries))
        });
    }

    private static Task<IResult> PutAsync(Guid sourceId, Guid refKey, Guid generationId, Assignment body,
        HttpRequest request, AppDbContext db, IDomainObjectRepository records, EffectivePermissions effective,
        TimeProvider time, CancellationToken ct) =>
        body.LocalPositionId == Guid.Empty
            ? Task.FromResult<IResult>(Results.BadRequest(new { code = "invalid-target" }))
            : WriteAsync(sourceId, refKey, generationId, body.LocalPositionId, request, db, records, effective, time, ct);

    private static Task<IResult> DeleteAsync(Guid sourceId, Guid refKey, Guid generationId,
        HttpRequest request, AppDbContext db, IDomainObjectRepository records, EffectivePermissions effective,
        TimeProvider time, CancellationToken ct) =>
        WriteAsync(sourceId, refKey, generationId, null, request, db, records, effective, time, ct);

    private static async Task<IResult> WriteAsync(Guid sourceId, Guid refKey, Guid generationId, Guid? targetId,
        HttpRequest request, AppDbContext db, IDomainObjectRepository records, EffectivePermissions effective,
        TimeProvider time, CancellationToken ct)
    {
        if (refKey == Guid.Empty) return Results.BadRequest(new { code = "invalid-key" });
        if (!SeenVersion.TryRead(request, out var seen) || seen is null)
            return Results.BadRequest(new { code = "if-match-required" });
        var author = Guid.Parse(request.HttpContext.User.FindFirstValue(ClaimTypes.NameIdentifier)
            ?? request.HttpContext.User.FindFirstValue("sub")!);

        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.ReadCommitted, ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        if (await RefuseContextAsync(db, setting, sourceId, generationId, ct) is { } refusal) return refusal;
        var context = new Context(setting, sourceId, generationId, refKey, await IsIncompleteAsync(db, generationId, ct));
        var match = await db.OnecMatches.FindAsync([sourceId, Kind, refKey], ct);
        if (!string.Equals(seen, Version(context, match), StringComparison.Ordinal)) return Conflict("match-changed");
        var node = await NodeAsync(db, context, ct);
        await using var targetLock = targetId is { } id ? await records.ReadForUpdateAsync([id], ct) : null;
        if (targetId is { } candidate)
        {
            if (context.Incomplete || node is not { IsFolder: false, DeletionMark: false, ItemType: "Запас" } ||
                (node.VisibleIn & OnecSnapshotScope.Stock) == 0) return Conflict("external-ineligible");
            var targets = await OnecMatchTargets.LoadAsync(db, ct);
            if (await targets.RefuseTargetAsync(candidate, ct) is { } invalid) return invalid;
        }
        else if (match?.LocalPositionId is null) return Conflict("match-absent");

        if (!await OnecNomenclatureAccess.CanMatchAsync(author, effective)) return Results.Forbid();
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

        var result = await DescribeAsync(db, context, node, match, ct);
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

    private static async Task<Detail> DescribeAsync(AppDbContext db, Context context,
        OnecNode? node, OnecMatch? match, CancellationToken ct) =>
        Describe(context, node, match, await SummariesAsync(db, match is null ? [] : [match], ct));

    internal static async Task<Dictionary<Guid, OnecMatchTargets.Summary>> SummariesAsync(
        AppDbContext db, IReadOnlyCollection<OnecMatch> matches, CancellationToken ct)
    {
        var ids = matches.Select(match => match.LocalPositionId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0) return [];
        var targets = await OnecMatchTargets.LoadAsync(db, ct);
        return await targets.SummariesAsync(ids, ct);
    }

    private static Detail Describe(Context c, OnecNode? node, OnecMatch? match,
        Dictionary<Guid, OnecMatchTargets.Summary> summaries) =>
        new(c.SourceId, c.GenerationId, c.RefKey, node switch
        {
            null => c.Incomplete ? "ineligibleType" : "missing",
            { IsFolder: true } => "folder",
            { DeletionMark: true } => "markedForDeletion",
            { VisibleIn: var scope } when (scope & OnecSnapshotScope.Stock) == 0 => "ineligibleType",
            _ => "eligible"
        }, match?.LocalPositionId is not null, OnecMatchTargets.GetSummary(summaries, match?.LocalPositionId),
            match?.ChangedBy, match?.ChangedAt, Version(c, match));

    private static Task<bool> IsIncompleteAsync(AppDbContext db, Guid id, CancellationToken ct) =>
        db.OnecGenerations.AnyAsync(row => row.Id == id && row.Kind == OnecSnapshotKind.Legacy, ct);

    // SeenVersion принимает десятичные токены. Полный хеш сохраняет привязку к контексту.
    private static string Version(Context c, OnecMatch? match)
    {
        var key = $"{c.SourceId:N}/{c.GenerationId:N}/{c.RefKey:N}/{c.Setting.Version:N}/{match?.Revision:N}";
        var hash = SHA256.HashData(Encoding.UTF8.GetBytes(key));
        return new BigInteger(hash, isUnsigned: true, isBigEndian: true).ToString(CultureInfo.InvariantCulture);
    }
}
