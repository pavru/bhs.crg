using System.Data;
using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Api.Endpoints.Onec;

internal static class OnecNomenclatureQueries
{
    internal const int DefaultPageSize = 100;
    private const int MaximumPageSize = 500;

    internal sealed record AttemptDto(
        Guid Id, OnecAttemptStatus Status, DateTimeOffset CreatedAt, DateTimeOffset? StartedAt,
        DateTimeOffset? FinishedAt, string? ErrorCode, int? NomenclatureCount, int? CategoryCount, int? UnitCount,
        int? ProjectCount, int? UnknownTypeCount);

    private static IQueryable<AttemptDto> NewestFirst(IQueryable<OnecAttempt> attempts, bool canReadHistory)
        => OnecRefreshState.NewestAttempts(attempts)
            .Select(row => new AttemptDto(row.Id,
                row.Status == OnecAttemptStatus.Failed && row.NomenclatureCount != null
                    ? OnecAttemptStatus.Succeeded : row.Status,
                row.CreatedAt, row.StartedAt, row.FinishedAt,
                row.NomenclatureCount != null ? null : row.NomenclatureError ?? row.ErrorCode,
                row.NomenclatureCount, row.CategoryCount, null, null, canReadHistory ? row.UnknownTypeCount : null));

    internal static async Task<IResult> StatusAsync(string? direction, AppDbContext db, ClaimsPrincipal user,
        IAuthorizationService authorization, CancellationToken ct)
    {
        var scope = ParseDirection(direction);
        if (scope == OnecSnapshotScope.None) return Results.BadRequest(new { code = "invalid-direction" });
        if (!await OnecNomenclatureAccess.CanReadScopeAsync(scope, authorization, user)) return Results.Forbid();
        var canReadHistory = (await authorization.AuthorizeAsync(user,
            AppPolicies.Permission(CorePermissions.OnecHistoryRead))).Succeeded;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var setting = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        var generation = await CurrentGenerationAsync(db, setting.SourceId, scope, ct);
        var attempts = db.OnecAttempts.AsNoTracking().Where(row =>
            row.SourceId == setting.SourceId && (row.Scope & scope) != 0);
        var projected = scope == OnecSnapshotScope.Stock ? NewestFirst(attempts, canReadHistory)
            : OtherDirectionAttempts(attempts, scope, canReadHistory);
        var latestAttempt = await projected.FirstOrDefaultAsync(ct);
        AttemptDto? success = null;
        if (generation is not null && canReadHistory)
        {
            var successful = attempts.Where(row => row.Status == OnecAttemptStatus.Succeeded ||
                (scope == OnecSnapshotScope.Projects ? row.ProjectCount :
                    scope == OnecSnapshotScope.Units ? row.UnitCount : row.NomenclatureCount) != null);
            success = scope == OnecSnapshotScope.Stock ? await NewestFirst(successful, canReadHistory).FirstOrDefaultAsync(ct)
                : await OtherDirectionAttempts(successful, scope, canReadHistory).FirstOrDefaultAsync(ct);
        }

        return Results.Ok(new
        {
            setting.SourceId, setting.Profile, setting.Enabled,
            generationId = generation?.Id,
            lastSucceededAt = generation?.PublishedAt,
            coverage = Coverage(generation),
            lastAttempt = latestAttempt,
            lastSuccess = success
        });
    }

    private static IQueryable<AttemptDto> OtherDirectionAttempts(IQueryable<OnecAttempt> attempts,
        OnecSnapshotScope scope, bool canReadHistory) =>
        OnecRefreshState.NewestAttempts(attempts).Select(row => new AttemptDto(row.Id,
            (scope == OnecSnapshotScope.Units ? row.UnitCount :
                scope == OnecSnapshotScope.Projects ? row.ProjectCount : row.NomenclatureCount) != null
                ? OnecAttemptStatus.Succeeded : row.Status,
            row.CreatedAt, row.StartedAt, row.FinishedAt,
            row.Status == OnecAttemptStatus.Failed
                ? scope == OnecSnapshotScope.Units ? row.UnitsError ?? (row.UnitCount == null ? row.ErrorCode : null)
                : scope == OnecSnapshotScope.Projects ? row.ProjectsError ?? (row.ProjectCount == null ? row.ErrorCode : null)
                : row.NomenclatureError ?? (row.NomenclatureCount == null ? row.ErrorCode : null)
                : row.ErrorCode,
            null, null,
            scope == OnecSnapshotScope.Units ? row.UnitCount : null,
            scope == OnecSnapshotScope.Projects ? row.ProjectCount : null,
            scope == OnecSnapshotScope.WorkTypes && canReadHistory ? row.UnknownTypeCount : null));

    internal static async Task<IResult> AttemptsAsync(
        int? offset, int? limit, AppDbContext db, CancellationToken ct)
    {
        if (!PageIsValid(offset, limit)) return InvalidPage();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var sourceId = await db.OnecSettings.Select(row => row.SourceId).SingleAsync(ct);
        var page = await NewestFirst(StockAttempts(db, sourceId), canReadHistory: true)
            .Skip(offset ?? 0).Take((limit ?? DefaultPageSize) + 1).ToListAsync(ct);
        return Results.Ok(new { sourceId, items = TrimPage(page, offset, limit, out var nextOffset), nextOffset });
    }

    private static IQueryable<OnecAttempt> StockAttempts(AppDbContext db, Guid? sourceId) =>
        db.OnecAttempts.AsNoTracking().Where(row =>
            row.SourceId == sourceId && (row.Scope & OnecSnapshotScope.Stock) != 0);

    internal static async Task<IResult> SnapshotAsync(
        Guid? generationId, OnecEntityKind? kind, int? offset, int? limit, string? direction, AppDbContext db,
        ClaimsPrincipal user, IAuthorizationService authorization, CancellationToken ct)
    {
        if (!PageIsValid(offset, limit) || kind is { } selected && !Enum.IsDefined(selected))
            return InvalidPage();
        var scope = ParseDirection(direction);
        if (scope == OnecSnapshotScope.None)
            return Results.BadRequest(new { code = "invalid-direction" });
        if (!await OnecNomenclatureAccess.CanReadScopeAsync(scope, authorization, user)) return Results.Forbid();
        if (offset > 0 && generationId is null)
            return Results.BadRequest(new { code = "generation-required" });

        // Закрепляем поколение и его строки в одной версии базы, включая одновременную уборку.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var sourceId = await db.OnecSettings.Select(row => row.SourceId).SingleAsync(ct);
        var generation = generationId is { } id
            ? await db.OnecGenerations.AsNoTracking().SingleOrDefaultAsync(
                row => row.Id == id && row.SourceId == sourceId && (row.PublishedScope & scope) != 0, ct)
            : await CurrentGenerationAsync(db, sourceId, scope, ct);
        if (generation is null && generationId is not null)
            return Results.Conflict(new { code = "generation-unavailable" });

        var items = Array.Empty<NodeDto>();
        int? nextOffset = null;
        if (generation is not null)
        {
            var generationNodes = db.OnecNodes.AsNoTracking().Where(row => row.GenerationId == generation.Id);
            var nodes = generationNodes;
            if (generation.Kind == OnecSnapshotKind.Legacy)
            {
                nodes = nodes.Where(row => row.Kind != OnecEntityKind.Unit || generationNodes.Any(position =>
                    position.Kind == OnecEntityKind.Nomenclature && position.UnitKey == row.RefKey));
            }
            else if (generation.Kind == OnecSnapshotKind.Nomenclature)
            {
                nodes = nodes.Where(row => (row.VisibleIn & scope) != 0);
            }
            if (kind is { } requestedKind) nodes = nodes.Where(row => row.Kind == requestedKind);
            var page = await nodes.OrderBy(row => row.Kind).ThenBy(row => row.RefKey)
                .Skip(offset ?? 0).Take((limit ?? DefaultPageSize) + 1)
                .Select(row => new NodeDto(row.Kind, row.RefKey, row.ParentKey, row.UnitKey, row.CategoryKey,
                    row.Code, row.Description, row.Article, row.DataVersion, row.IsFolder, row.DeletionMark, false, null,
                    row.ItemType, row.FullDescription, row.InternationalAbbreviation))
                .ToListAsync(ct);
            items = TrimPage(page, offset, limit, out nextOffset);
            var keys = items.Where(row => row.Kind == OnecEntityKind.Nomenclature).Select(row => row.RefKey).ToArray();
            if (scope == OnecSnapshotScope.Stock && keys.Length > 0)
            {
                var matches = await db.OnecMatches.AsNoTracking().Where(row => row.SourceId == sourceId &&
                    row.Kind == OnecEntityKind.Nomenclature && row.LocalPositionId != null &&
                    keys.Contains(row.RefKey)).ToListAsync(ct);
                var targets = await OnecMatchEndpoints.SummariesAsync(db, matches, ct);
                var byKey = matches.ToDictionary(match => match.RefKey, match => match.LocalPositionId);
                items = [.. items.Select(row => row.Kind == OnecEntityKind.Nomenclature &&
                    byKey.TryGetValue(row.RefKey, out var positionId)
                    ? row with { HasMatch = true, Match = OnecMatchTargets.GetSummary(targets, positionId) }
                    : row)];
            }
        }
        return Results.Ok(new
        {
            sourceId, generationId = generation?.Id,
            lastSucceededAt = generation?.PublishedAt,
            coverage = Coverage(generation),
            items, nextOffset
        });
    }

    internal static OnecSnapshotScope ParseDirection(string? direction) => direction switch
    {
        null or "stock" => OnecSnapshotScope.Stock,
        "work-types" => OnecSnapshotScope.WorkTypes,
        "projects" => OnecSnapshotScope.Projects,
        "units" => OnecSnapshotScope.Units,
        _ => OnecSnapshotScope.None
    };

    internal static Task<OnecGeneration?> CurrentGenerationAsync(AppDbContext db, Guid? sourceId, CancellationToken ct)
        => CurrentGenerationAsync(db, sourceId, OnecSnapshotScope.Stock, ct);

    private static Task<OnecGeneration?> CurrentGenerationAsync(
        AppDbContext db, Guid? sourceId, OnecSnapshotScope scope, CancellationToken ct)
        => (from source in db.OnecSources.AsNoTracking()
            let id = scope == OnecSnapshotScope.WorkTypes ? source.WorkTypesGenerationId
                : scope == OnecSnapshotScope.Projects ? source.ProjectsGenerationId
                : scope == OnecSnapshotScope.Units ? source.UnitsGenerationId : source.CurrentGenerationId
            join generation in db.OnecGenerations.AsNoTracking() on id equals generation.Id
            where source.Id == sourceId && generation.SourceId == source.Id
            select generation).SingleOrDefaultAsync(ct);

    private static string? Coverage(OnecGeneration? generation) => generation?.Kind switch
    {
        null => null,
        OnecSnapshotKind.Legacy => "incomplete",
        _ => "complete"
    };

    internal static bool PageIsValid(int? offset, int? limit)
        => (offset is null or >= 0 and <= int.MaxValue - MaximumPageSize) &&
           (limit is null or >= 1 and <= MaximumPageSize);

    internal static IResult InvalidPage() => Results.BadRequest(new { code = "invalid-page" });

    internal static T[] TrimPage<T>(List<T> items, int? offset, int? limit, out int? nextOffset)
    {
        var size = limit ?? DefaultPageSize;
        nextOffset = items.Count > size ? (offset ?? 0) + size : null;
        if (nextOffset is not null) items.RemoveAt(size);
        return items.ToArray();
    }

    private sealed record NodeDto(OnecEntityKind Kind, Guid RefKey, Guid? ParentKey, Guid? UnitKey,
        Guid? CategoryKey, string? Code, string? Description, string? Article, string? DataVersion,
        bool IsFolder, bool DeletionMark, bool HasMatch, OnecMatchTargets.Summary? Match,
        string? ItemType, string? FullDescription, string? InternationalAbbreviation);
}
