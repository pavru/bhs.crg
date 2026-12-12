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
                      where source.CurrentGenerationId == generation.Id
                      select generation;
        var generations = await current.ToDictionaryAsync(g => g.SourceId, ct);
        var currentIds = current.Select(g => g.Id);
        var nodes = (await db.OnecNodes.AsNoTracking().Where(n => currentIds.Contains(n.GenerationId))
            .OrderBy(n => n.Kind).ThenBy(n => n.RefKey).ToListAsync(ct))
            .ToLookup(n => n.GenerationId, n => new BackupOnecNode(n.Kind.ToString(), n.RefKey,
                n.ParentKey, n.UnitKey, n.CategoryKey, n.Code, n.Description, n.Article,
                n.DataVersion, n.IsFolder, n.DeletionMark));
        var attempts = await db.OnecAttempts.AsNoTracking()
            .Where(a => a.FinishedAt != null && a.Status != OnecAttemptStatus.Queued && a.Status != OnecAttemptStatus.Running)
            .OrderBy(a => a.CreatedAt).ThenBy(a => a.Id).ToListAsync(ct);

        var matches = await db.OnecMatches.AsNoTracking().OrderBy(row => row.SourceId).ThenBy(row => row.RefKey)
            .Select(row => new BackupOnecMatch(row.SourceId, row.Kind.ToString(), row.RefKey,
                row.LocalPositionId, row.Revision, row.ChangedBy, row.ChangedAt)).ToArrayAsync(ct);

        return new BackupOnecNomenclature(selected, sources.Select(s =>
        {
            var snapshot = generations.GetValueOrDefault(s.Id);
            return new BackupOnecSource(s.Id, s.Profile, snapshot is null ? null :
                new BackupOnecGeneration(snapshot.Id, snapshot.PublishedAt, nodes[snapshot.Id].ToArray()));
        }).ToArray(), attempts.Select(a => new BackupOnecAttempt(a.Id, a.SourceId, a.SettingsVersion,
            a.Status.ToString(), a.CreatedAt, a.StartedAt, a.FinishedAt!.Value, a.ErrorCode,
            a.NomenclatureCount, a.CategoryCount, a.UnitCount)).ToArray(), matches);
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
        }));
        foreach (var source in section.Sources)
        {
            if (source.Current is not { } generation) continue;
            if (generation.Id == Guid.Empty)
                throw new ConflictException("Копия содержит пустой идентификатор поколения 1С.");
            db.OnecGenerations.Add(new OnecGeneration
            {
                Id = generation.Id, SourceId = source.Id, PublishedAt = generation.PublishedAt,
            });
        }
        db.OnecAttempts.AddRange(section.Attempts.Select(RestoreOnecAttempt));
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();

        var nodes = section.Sources.Select(s => s.Current).OfType<BackupOnecGeneration>()
            .SelectMany(g => g.Nodes.Select(n => (GenerationId: g.Id, Node: n)));
        foreach (var batch in nodes.Chunk(OnecRestoreBatchSize))
        {
            db.OnecNodes.AddRange(batch.Select(row => new OnecNode
            {
                GenerationId = row.GenerationId, Kind = ParseOnecEnum<OnecEntityKind>(row.Node.Kind),
                RefKey = row.Node.RefKey, ParentKey = row.Node.ParentKey, UnitKey = row.Node.UnitKey,
                CategoryKey = row.Node.CategoryKey, Code = row.Node.Code, Description = row.Node.Description,
                Article = row.Node.Article, DataVersion = row.Node.DataVersion, IsFolder = row.Node.IsFolder,
                DeletionMark = row.Node.DeletionMark,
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

    private static HashSet<Guid> ValidateOnecSourceSection(BackupOnecNomenclature section)
    {
        var sourceIds = section.Sources.Select(s => s.Id).ToHashSet();
        if (sourceIds.Count != section.Sources.Length || sourceIds.Contains(Guid.Empty)
            || section.Sources.Any(s => string.IsNullOrWhiteSpace(s.Profile))
            || section.SelectedSourceId is { } selected && !sourceIds.Contains(selected)
            || section.Attempts.Any(a => !sourceIds.Contains(a.SourceId)))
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
            UnitCount = attempt.UnitCount,
        };
    }

    private static T ParseOnecEnum<T>(string text) where T : struct, Enum =>
        Enum.TryParse<T>(text, out var value) && Enum.IsDefined(value) && text == value.ToString()
            ? value
            : throw new ConflictException("Копия содержит неизвестный вид записи или статус попытки 1С.");
}
