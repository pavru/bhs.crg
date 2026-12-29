using System.Data;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.DataSets;

public partial class DataSetSourceService
{
    private sealed record SourceTypeSnapshot(DataSetSource Source, Guid FileId, DataSetSourceTypeSettings Settings,
        IReadOnlySet<DataSetSourceTypeSettings.Target> Broken, Dictionary<Guid, DocumentType>? Types);

    private async Task<SourceTypeSnapshot?> ReadTypeSnapshotAsync(
        Guid sourceId, bool readDefinitions, string? ifMatch, CancellationToken ct)
    {
        // Исходная настройка и существование её целей относятся к одному снимку до ожидания замков.
        await using var read = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var source = await db.DataSetSources.Include(s => s.File).SingleOrDefaultAsync(s => s.Id == sourceId, ct);
        if (source is null) return null;
        await db.Entry(source).ReloadAsync(ct);
        await db.Entry(source.File).ReloadAsync(ct);
        EnsureMaterializationCurrent(source, ifMatch);
        var settings = DataSetSourceTypeSettings.Of(source, source.File.IsSystem);
        var references = settings.Targets().ToArray();
        var previousIds = references.Select(reference => reference.TypeId).Distinct().ToArray();
        var definitions = readDefinitions
            ? await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id, ct)
            : null;
        var existing = definitions is not null
            ? definitions.Keys.ToHashSet()
            : await db.DocumentTypes.Where(type => previousIds.Contains(type.Id)).Select(type => type.Id).ToHashSetAsync(ct);
        var broken = references.Where(reference => !existing.Contains(reference.TypeId)).ToHashSet();
        await read.CommitAsync(ct);
        return new SourceTypeSnapshot(source, source.FileId, settings, broken, definitions);
    }

    private async Task LockTypeTargetsAsync(DataSetSourceTypeSettings settings,
        IReadOnlySet<DataSetSourceTypeSettings.Target>? previousBroken, CancellationToken ct)
    {
        foreach (var targets in settings.Targets().GroupBy(target => target.TypeId).OrderBy(group => group.Key))
        {
            var allowMissing = previousBroken is not null && targets.All(previousBroken.Contains);
            await CatalogTypeReplacementLock.EnsureReferenceAsync(db, targets.Key, ct, allowMissing);
        }
    }

    private async Task LockSourceSnapshotAsync(SourceTypeSnapshot snapshot, bool copying, CancellationToken ct)
    {
        // Порядок импорта: типы, набор, источник. Копия обновляет время набора и дополняет его источники.
        if (copying)
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM dataset_files WHERE \"Id\" = {snapshot.FileId} FOR NO KEY UPDATE", ct);
        else
            await db.Database.ExecuteSqlInterpolatedAsync(
                $"SELECT 1 FROM dataset_files WHERE \"Id\" = {snapshot.FileId} FOR SHARE", ct);

        var source = snapshot.Source;
        var file = source.File;
        await db.Entry(file).ReloadAsync(ct);
        await LockSourceRowAsync(source, ct);
        if (db.Entry(source).State == EntityState.Detached || source.FileId != snapshot.FileId
            || DataSetSourceTypeSettings.Of(source, file.IsSystem) != snapshot.Settings)
            throw SourceMoved($"Источник «{source.Name}» не сохранён");
    }

    private Task<DataSetSource> SaveNewSourceWithTypeReferencesAsync(
        DataSetSourceTypeSettings settings, Func<DataSetSource> build, CancellationToken ct) =>
        SaveNewSourceWithTypeReferencesAsync(settings, _ => Task.FromResult(build()), null, ct);

    private async Task<DataSetSource> SaveNewSourceWithTypeReferencesAsync(DataSetSourceTypeSettings settings,
        Func<CancellationToken, Task<DataSetSource>> build, SourceTypeSnapshot? original, CancellationToken ct)
    {
        await using var own = (original is not null || settings.Targets().Any()) && db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(ct)
            : null;
        await LockTypeTargetsAsync(settings, original?.Broken, ct);
        if (original is not null) await LockSourceSnapshotAsync(original, copying: true, ct);
        var source = await build(ct);
        db.DataSetSources.Add(source);
        await db.SaveChangesAsync(ct);
        if (own is not null) await own.CommitAsync(ct);
        return source;
    }

    // Копия получает ту же конфигурацию и тэги, но имеет независимую обработку и место в конце списка.
    public async Task<DataSetSourceDto?> DuplicateSourceAsync(Guid sourceId, string? name, CancellationToken ct)
    {
        if (await ReadTypeSnapshotAsync(sourceId, readDefinitions: false, ifMatch: null, ct) is not { } snapshot)
            return null;

        async Task<DataSetSource> CopyUnderLockAsync(CancellationToken token)
        {
            var source = snapshot.Source;
            var copyName = string.IsNullOrWhiteSpace(name)
                ? SourceNaming.Next(await SiblingNamesAsync(source.FileId, null, token), source.Name)
                : name.Trim();
            await EnsureNameFreeAsync(source.FileId, copyName, null, token);
            await db.Entry(source.File).Collection(file => file.Sources).Query().LoadAsync(token);
            var copy = CopySource(source, copyName);
            copy.SetProcessing(source.RowFilter, source.ComputedColumns, source.SortSpec);
            copy.SetTags(source.Tags);
            copy.SetMaterialization(source.MaterializeTypeId, source.MaterializeMapping, source.MaterializeDiscriminator,
                source.MaterializeByIdColumn);
            return copy;
        }

        var result = await SaveNewSourceWithTypeReferencesAsync(snapshot.Settings, CopyUnderLockAsync, snapshot, ct);
        return DataSetDtoMapper.MapSource(result);
    }
}
