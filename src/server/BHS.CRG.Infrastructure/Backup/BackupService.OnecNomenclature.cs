using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Onec;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private const int OnecRestoreBatchSize = 2_000;

    // BuildManifestAsync acquires a repeatable-read snapshot before reading the setting or pointers.
    private async Task<BackupOnecNomenclature> ExportOnecNomenclatureAsync(CancellationToken ct)
    {
        var selected = await db.OnecSettings.Select(s => s.SourceId).SingleAsync(ct);
        var sources = await db.OnecSources.AsNoTracking().OrderBy(s => s.Id).ToListAsync(ct);
        var current = from generation in db.OnecGenerations.AsNoTracking()
                      join source in db.OnecSources on generation.SourceId equals source.Id
                      where source.CurrentGenerationId == generation.Id || source.WorkTypesGenerationId == generation.Id
                         || source.ProjectsGenerationId == generation.Id || source.UnitsGenerationId == generation.Id
                      select generation;
        var generations = (await current.OrderBy(g => g.Id).ToListAsync(ct)).ToLookup(g => g.SourceId);
        var currentIds = current.Select(g => g.Id);
        var nodes = (await db.OnecNodes.AsNoTracking().Where(n => currentIds.Contains(n.GenerationId))
            .OrderBy(n => n.Kind).ThenBy(n => n.RefKey).ToListAsync(ct))
            .ToLookup(n => n.GenerationId, n => new BackupOnecNode(n.Kind.ToString(), n.RefKey,
                n.ParentKey, n.UnitKey, n.CategoryKey, n.Code, n.Description, n.Article,
                n.DataVersion, n.IsFolder, n.DeletionMark, n.ItemType, n.FullDescription, n.InternationalAbbreviation,
                (int)n.VisibleIn));
        var attempts = await db.OnecAttempts.AsNoTracking()
            .Where(a => a.FinishedAt != null && a.Status != OnecAttemptStatus.Queued && a.Status != OnecAttemptStatus.Running)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id)
            .Select(a => new BackupOnecAttempt(a.Id, a.SourceId, a.SettingsVersion,
                a.Status.ToString(), a.CreatedAt, a.StartedAt, a.FinishedAt!.Value, a.ErrorCode,
                a.NomenclatureCount, a.CategoryCount, a.UnitCount, a.ProjectCount, (int)a.Scope,
                a.NomenclatureError, a.ProjectsError, a.UnitsError, a.UnknownTypeCount, (int)a.RevokedScope))
            .ToArrayAsync(ct);
        var stockAttempts = attempts.Where(a => (a.Scope & (int)OnecSnapshotScope.Stock) != 0)
            .Select(ExportStockAttempt).ToArray();
        var directionalAttempts = attempts.SequenceEqual(stockAttempts) ? null : attempts;

        var matches = await db.OnecMatches.AsNoTracking().OrderBy(row => row.SourceId).ThenBy(row => row.RefKey)
            .Select(row => new BackupOnecMatch(row.SourceId, row.Kind.ToString(), row.RefKey,
                row.LocalPositionId, row.Revision, row.ChangedBy, row.ChangedAt)).ToArrayAsync(ct);

        return new BackupOnecNomenclature(selected, sources.Select(s =>
        {
            var snapshots = generations[s.Id].Select(g =>
                new BackupOnecGeneration(g.Id, g.PublishedAt, nodes[g.Id].ToArray(), g.Kind.ToString(),
                    (int)g.PublishedScope)).ToArray();
            var stock = snapshots.SingleOrDefault(g => g.Id == s.CurrentGenerationId);
            BackupOnecNode[]? otherNodes = null;
            if (stock is { Kind: nameof(OnecSnapshotKind.Nomenclature) })
            {
                // Старый импорт читает Current.Nodes без фильтра по типу и области.
                otherNodes = [.. stock.Nodes.Where(n => (n.VisibleIn & (int)OnecSnapshotScope.Stock) == 0)];
                stock = stock with { Nodes = [.. stock.Nodes.Where(n => (n.VisibleIn & (int)OnecSnapshotScope.Stock) != 0)] };
            }
            return new BackupOnecSource(s.Id, s.Profile, stock,
                s.WorkTypesGenerationId, s.ProjectsGenerationId, s.UnitsGenerationId,
                [.. snapshots.Where(g => g.Id != s.CurrentGenerationId)], otherNodes);
        }).ToArray(), stockAttempts, matches, directionalAttempts);
    }

    // Прежний импорт считает все записи Attempts историей номенклатуры.
    private static BackupOnecAttempt ExportStockAttempt(BackupOnecAttempt attempt)
    {
        const int stock = (int)OnecSnapshotScope.Stock;
        var revoked = (attempt.RevokedScope & stock) != 0;
        var published = attempt.NomenclatureCount is not null;
        return attempt with
        {
            Status = revoked ? nameof(OnecAttemptStatus.Failed) : published ? nameof(OnecAttemptStatus.Succeeded) : attempt.Status,
            ErrorCode = revoked ? OnecRefreshState.AccessRevoked : published ? null : attempt.NomenclatureError ?? attempt.ErrorCode,
            NomenclatureCount = revoked ? null : attempt.NomenclatureCount,
            CategoryCount = revoked ? null : attempt.CategoryCount,
            UnitCount = attempt.Scope == stock ? attempt.UnitCount : null,
            ProjectCount = null,
            Scope = stock,
            ProjectsError = null,
            UnitsError = null,
            RevokedScope = attempt.RevokedScope & stock,
        };
    }

    // Только полная секция заменяет локальные данные. Транзакцией владеет вызывающий.
    private async Task RestoreOnecNomenclatureAsync(BackupOnecNomenclature section, OnecMatch[]? legacyMatches,
        RestoreStats stats, CancellationToken ct)
    {
        var matches = section.Matches is { } supplied
            ? await ReadArchivedOnecMatchesAsync(supplied, ValidateOnecSourceSection(section), ct)
            : legacyMatches ?? throw new ConflictException("Проверка сопоставлений старой копии 1С не была завершена.");

        // Updating the singleton invalidates old attempts and versions. The caller has already
        // locked it before restoring local records, in the same order as a match writer.
        // Clear its source until the replacement sources exist, including when a source has an FK.
        var version = Guid.NewGuid();
        await db.OnecSettings.ExecuteUpdateAsync(set => set
            .SetProperty(s => s.Enabled, false).SetProperty(s => s.Version, version)
            .SetProperty(s => s.Fingerprint, (string?)null).SetProperty(s => s.SourceId, (Guid?)null)
            .SetProperty(s => s.Profile, (string?)null)
            .SetProperty(s => s.Managed, true).SetProperty(s => s.AllowLocalHttp, false)
            .SetProperty(s => s.BaseUrl, (string?)null).SetProperty(s => s.Username, (string?)null)
            .SetProperty(s => s.ProtectedPassword, (string?)null), ct);
        await db.OnecMatches.ExecuteDeleteAsync(ct);
        await db.OnecAttempts.ExecuteDeleteAsync(ct);
        await db.OnecNodes.ExecuteDeleteAsync(ct);
        await db.OnecGenerations.ExecuteDeleteAsync(ct);
        await db.OnecSources.ExecuteDeleteAsync(ct);

        db.OnecSources.AddRange(section.Sources.Select(s => new OnecSource
        {
            Id = s.Id, Profile = s.Profile, CurrentGenerationId = s.Current?.Id,
            WorkTypesGenerationId = s.WorkTypesGenerationId, ProjectsGenerationId = s.ProjectsGenerationId,
            UnitsGenerationId = s.UnitsGenerationId,
        }));
        var snapshots = new List<BackupOnecGeneration>();
        foreach (var source in section.Sources)
        {
            var generations = ReadOnecGenerations(source);
            snapshots.AddRange(generations);
            foreach (var generation in generations)
            {
                db.OnecGenerations.Add(new OnecGeneration
                {
                    Id = generation.Id, SourceId = source.Id, PublishedAt = generation.PublishedAt,
                    Kind = ParseOnecEnum<OnecSnapshotKind>(generation.Kind),
                    PublishedScope = (OnecSnapshotScope)generation.PublishedScope,
                });
            }
        }
        db.OnecAttempts.AddRange((section.DirectionalAttempts ?? section.Attempts).Select(RestoreOnecAttempt));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var nodes = snapshots.SelectMany(g => g.Nodes.Select(n => (GenerationId: g.Id, Node: n)));
        foreach (var batch in nodes.Chunk(OnecRestoreBatchSize))
        {
            db.OnecNodes.AddRange(batch.Select(row => new OnecNode
            {
                GenerationId = row.GenerationId, Kind = ParseOnecEnum<OnecEntityKind>(row.Node.Kind),
                RefKey = row.Node.RefKey, ParentKey = row.Node.ParentKey, UnitKey = row.Node.UnitKey,
                CategoryKey = row.Node.CategoryKey, Code = row.Node.Code, Description = row.Node.Description,
                Article = row.Node.Article, DataVersion = row.Node.DataVersion, IsFolder = row.Node.IsFolder,
                DeletionMark = row.Node.DeletionMark,
                ItemType = row.Node.ItemType, FullDescription = row.Node.FullDescription,
                InternationalAbbreviation = row.Node.InternationalAbbreviation,
                VisibleIn = (OnecSnapshotScope)row.Node.VisibleIn,
            }));
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        foreach (var batch in matches.Chunk(OnecRestoreBatchSize))
        {
            db.OnecMatches.AddRange(batch);
            await db.SaveChangesAsync(ct);
            db.ChangeTracker.Clear();
        }

        var selection = section.Sources.SingleOrDefault(s => s.Id == section.SelectedSourceId);
        if (selection is not null)
            await db.OnecSettings.ExecuteUpdateAsync(set => set
                .SetProperty(s => s.SourceId, selection.Id).SetProperty(s => s.Profile, selection.Profile), ct);

        stats.Count("Источники номенклатуры 1С", section.Sources.Length, 0);
    }

    private static BackupOnecGeneration[] ReadOnecGenerations(BackupOnecSource source)
    {
        var current = source.Current;
        if (source.CurrentAdditionalNodes is { Length: > 0 } otherNodes)
        {
            if (current is not { Kind: nameof(OnecSnapshotKind.Nomenclature) })
                throw new ConflictException("Копия содержит узлы без основного поколения снимка 1С.");
            current = current with { Nodes = [.. current.Nodes, .. otherNodes] };
        }
        BackupOnecGeneration[] generations =
            [.. new[] { current }.OfType<BackupOnecGeneration>(), .. source.AdditionalGenerations ?? []];
        var ids = generations.Select(g => g.Id).ToHashSet();
        if (ids.Count != generations.Length || ids.Contains(Guid.Empty) ||
            source.Current is { Kind: not ("Legacy" or "Nomenclature") } ||
            !MatchesKind(source.WorkTypesGenerationId, OnecSnapshotKind.Nomenclature) ||
            !MatchesKind(source.ProjectsGenerationId, OnecSnapshotKind.Projects) ||
            !MatchesKind(source.UnitsGenerationId, OnecSnapshotKind.Units))
            throw new ConflictException("Копия содержит несогласованные поколения снимка 1С.");
        return generations;

        bool MatchesKind(Guid? id, OnecSnapshotKind kind) =>
            id is null || generations.Any(g => g.Id == id && g.Kind == kind.ToString());
    }

    private static HashSet<Guid> ValidateOnecSourceSection(BackupOnecNomenclature section)
    {
        var sourceIds = section.Sources.Select(s => s.Id).ToHashSet();
        if (sourceIds.Count != section.Sources.Length || sourceIds.Contains(Guid.Empty)
            || section.Sources.Any(s => string.IsNullOrWhiteSpace(s.Profile))
            || section.SelectedSourceId is { } selected && !sourceIds.Contains(selected)
            || (section.DirectionalAttempts ?? section.Attempts).Any(a => !sourceIds.Contains(a.SourceId)))
            throw new ConflictException("Копия содержит несогласованные идентификаторы источников 1С.");
        return sourceIds;
    }

    private async Task<OnecMatch[]> PreserveLegacyOnecMatchesAsync(BackupOnecNomenclature section, CancellationToken ct)
    {
        ValidateOnecSourceSection(section);
        var profiles = section.Sources.ToDictionary(source => source.Id, source => source.Profile);
        var original = await (from match in db.OnecMatches.AsNoTracking()
            join source in db.OnecSources.AsNoTracking() on match.SourceId equals source.Id
            select new { Match = match, source.Profile }).ToListAsync(ct);
        if (original.Any(row => row.Match.LocalPositionId is not null &&
            profiles.GetValueOrDefault(row.Match.SourceId) != row.Profile))
            throw new ConflictException(
                "Копия 1С не содержит источник действующего сопоставления с прежним профилем.");
        return [.. original.Where(row => profiles.GetValueOrDefault(row.Match.SourceId) == row.Profile)
            .Select(row => row.Match)];
    }

    private async Task<OnecMatch[]> ReadArchivedOnecMatchesAsync(BackupOnecMatch[] supplied,
        HashSet<Guid> sourceIds, CancellationToken ct)
    {
        if (supplied.Any(row => row is null || !sourceIds.Contains(row.SourceId) ||
                row.Kind != nameof(OnecEntityKind.Nomenclature) || row.RefKey == Guid.Empty ||
                row.Revision == Guid.Empty || row.ChangedBy == Guid.Empty || row.ChangedAt == default ||
                row.LocalPositionId == Guid.Empty) ||
            supplied.Select(row => (row.SourceId, row.Kind, row.RefKey)).Distinct().Count() != supplied.Length)
            throw new ConflictException("Копия содержит несогласованные сопоставления номенклатуры 1С.");

        var targets = supplied.Select(row => row.LocalPositionId).OfType<Guid>().Distinct().ToArray();
        foreach (var batch in targets.Chunk(OnecRestoreBatchSize))
        {
            var found = await db.DomainObjects.CountAsync(row => batch.Contains(row.Id), ct);
            if (found != batch.Length)
                throw new ConflictException("В копии отсутствует локальная цель сопоставления номенклатуры 1С.");
        }

        return [.. supplied.Select(row => new OnecMatch
        {
            SourceId = row.SourceId, RefKey = row.RefKey, LocalPositionId = row.LocalPositionId,
            Revision = row.Revision, ChangedBy = row.ChangedBy, ChangedAt = row.ChangedAt.ToUniversalTime()
        })];
    }

    private static OnecAttempt RestoreOnecAttempt(BackupOnecAttempt attempt)
    {
        var status = ParseOnecEnum<OnecAttemptStatus>(attempt.Status);
        if (status is OnecAttemptStatus.Queued or OnecAttemptStatus.Running)
            throw new ConflictException("В секции снимка 1С допустимы только завершённые попытки.");
        return new OnecAttempt
        {
            Id = attempt.Id, SourceId = attempt.SourceId, SettingsVersion = attempt.SettingsVersion,
            Status = status, CreatedAt = attempt.CreatedAt, StartedAt = attempt.StartedAt,
            FinishedAt = attempt.FinishedAt, ErrorCode = attempt.ErrorCode,
            NomenclatureCount = attempt.NomenclatureCount, CategoryCount = attempt.CategoryCount,
            UnitCount = attempt.UnitCount, ProjectCount = attempt.ProjectCount, Scope = (OnecSnapshotScope)attempt.Scope,
            NomenclatureError = attempt.NomenclatureError, ProjectsError = attempt.ProjectsError,
            UnitsError = attempt.UnitsError, UnknownTypeCount = attempt.UnknownTypeCount,
            RevokedScope = (OnecSnapshotScope)attempt.RevokedScope,
        };
    }

    private static T ParseOnecEnum<T>(string text) where T : struct, Enum =>
        Enum.TryParse<T>(text, out var value) && Enum.IsDefined(value) && text == value.ToString()
            ? value
            : throw new ConflictException("Копия содержит неизвестный вид записи или статус попытки 1С.");
}
