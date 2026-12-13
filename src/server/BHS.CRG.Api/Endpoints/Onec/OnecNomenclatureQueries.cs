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
        DateTimeOffset? FinishedAt, string? ErrorCode, int? NomenclatureCount, int? CategoryCount, int? UnitCount);

    private static IQueryable<AttemptDto> NewestFirst(IQueryable<OnecAttempt> attempts)
        => attempts.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id)
            .Select(row => new AttemptDto(row.Id, row.Status, row.CreatedAt, row.StartedAt,
                row.FinishedAt, row.ErrorCode, row.NomenclatureCount, row.CategoryCount, null));

    internal static async Task<IResult> StatusAsync(AppDbContext db, ClaimsPrincipal user,
        IAuthorizationService authorization, CancellationToken ct)
    {
        var canReadHistory = (await authorization.AuthorizeAsync(user,
            AppPolicies.Permission(CorePermissions.OnecHistoryRead))).Succeeded;
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var setting = await db.OnecSettings.AsNoTracking().SingleAsync(ct);
        var generation = await CurrentGenerationAsync(db, setting.SourceId, ct);
        var attempts = db.OnecAttempts.AsNoTracking().Where(row => row.SourceId == setting.SourceId);
        var latestAttempt = await NewestFirst(attempts).FirstOrDefaultAsync(ct);
        var success = generation is null || !canReadHistory ? null :
            await NewestFirst(attempts.Where(row => row.Status == OnecAttemptStatus.Succeeded)).FirstOrDefaultAsync(ct);

        return Results.Ok(new
        {
            setting.SourceId, setting.Profile, setting.Enabled,
            generationId = generation?.Id,
            lastSucceededAt = generation?.PublishedAt,
            lastAttempt = latestAttempt,
            lastSuccess = success
        });
    }

    internal static async Task<IResult> AttemptsAsync(
        int? offset, int? limit, AppDbContext db, CancellationToken ct)
    {
        if (!PageIsValid(offset, limit)) return InvalidPage();
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var sourceId = await db.OnecSettings.Select(row => row.SourceId).SingleAsync(ct);
        var page = await NewestFirst(db.OnecAttempts.AsNoTracking().Where(row => row.SourceId == sourceId))
            .Skip(offset ?? 0).Take((limit ?? DefaultPageSize) + 1).ToListAsync(ct);
        return Results.Ok(new { sourceId, items = TrimPage(page, offset, limit, out var nextOffset), nextOffset });
    }

    internal static async Task<IResult> SnapshotAsync(
        Guid? generationId, OnecEntityKind? kind, int? offset, int? limit, AppDbContext db, CancellationToken ct)
    {
        if (!PageIsValid(offset, limit) || kind is { } selected && !Enum.IsDefined(selected))
            return InvalidPage();
        if (offset > 0 && generationId is null)
            return Results.BadRequest(new { code = "generation-required" });

        // Закрепляем поколение и его строки в одной версии базы, включая одновременную уборку.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var sourceId = await db.OnecSettings.Select(row => row.SourceId).SingleAsync(ct);
        var generation = generationId is { } id
            ? await db.OnecGenerations.AsNoTracking().SingleOrDefaultAsync(
                row => row.Id == id && row.SourceId == sourceId, ct)
            : await CurrentGenerationAsync(db, sourceId, ct);
        if (generation is null && generationId is not null)
            return Results.Conflict(new { code = "generation-unavailable" });

        var items = Array.Empty<NodeDto>();
        int? nextOffset = null;
        if (generation is not null)
        {
            var generationNodes = db.OnecNodes.AsNoTracking().Where(row => row.GenerationId == generation.Id);
            // Единицы здесь отображаются лишь как зависимости позиций номенклатуры.
            var nodes = generationNodes.Where(row =>
                row.Kind == OnecEntityKind.Nomenclature || row.Kind == OnecEntityKind.Category ||
                (row.Kind == OnecEntityKind.Unit && generationNodes.Any(position =>
                    position.Kind == OnecEntityKind.Nomenclature && position.UnitKey == row.RefKey)));
            if (kind is { } requestedKind) nodes = nodes.Where(row => row.Kind == requestedKind);
            var page = await nodes.OrderBy(row => row.Kind).ThenBy(row => row.RefKey)
                .Skip(offset ?? 0).Take((limit ?? DefaultPageSize) + 1)
                .Select(row => new NodeDto(row.Kind, row.RefKey, row.ParentKey, row.UnitKey, row.CategoryKey,
                    row.Code, row.Description, row.Article, row.DataVersion, row.IsFolder, row.DeletionMark, false, null))
                .ToListAsync(ct);
            items = TrimPage(page, offset, limit, out nextOffset);
            var keys = items.Where(row => row.Kind == OnecEntityKind.Nomenclature).Select(row => row.RefKey).ToArray();
            if (keys.Length > 0)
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
            items, nextOffset
        });
    }

    internal static Task<OnecGeneration?> CurrentGenerationAsync(AppDbContext db, Guid? sourceId, CancellationToken ct)
        => (from source in db.OnecSources.AsNoTracking()
            join generation in db.OnecGenerations.AsNoTracking() on source.CurrentGenerationId equals generation.Id
            where source.Id == sourceId && generation.SourceId == source.Id
            select generation).SingleOrDefaultAsync(ct);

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
        bool IsFolder, bool DeletionMark, bool HasMatch, OnecMatchTargets.Summary? Match);
}
