using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Infrastructure.DataSets;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private async Task CheckDataSetSourceTargetsAsync(
        TypeReplacementPlan replaced, HashSet<Guid> copiedSources, CancellationToken ct)
    {
        var catalogTypes = replaced.Catalogs?.Removed;
        if (replaced.Namesakes.Count == 0 && (catalogTypes is null || catalogTypes.Count == 0)) return;

        // Включает источники из копии. Прежние оборванные ссылки вне заменяемых типов допустимы.
        var configured = db.DataSetSources
            .Where(source => source.File.Format == DataSetFormat.System || source.MaterializeTypeId != null
                || source.MaterializeMapping != null || source.MaterializeDiscriminator != null)
            .Select(source => new
            {
                source.Id, source.Name,
                Settings = new DataSetSourceTypeSettings(source.SheetOrPath, source.File.Format == DataSetFormat.System,
                    source.MaterializeTypeId, source.MaterializeMapping, source.MaterializeDiscriminator,
                    source.MaterializeByIdColumn),
            });

        await foreach (var source in configured.AsAsyncEnumerable().WithCancellation(ct))
            foreach (var target in source.Settings.Targets())
            {
                var namesake = replaced.Namesakes.GetValueOrDefault(target.TypeId);
                var type = namesake?.Local ?? catalogTypes?.GetValueOrDefault(target.TypeId);
                if (type is not null)
                {
                    var location = $"public.dataset_sources.{target.Location}";
                    if (copiedSources.Contains(source.Id))
                        throw new ConflictException($"Источник данных «{source.Name}» ({source.Id}) из копии ссылается " +
                            $"на заменяемый тип «{type.Name}» ({target.TypeId}) в {location}. " +
                            "Исправьте ссылку в источнике данных и создайте новую резервную копию.");
                    throw new ConflictException(namesake is not null
                        ? Occupied(namesake.Copy, $"источник данных «{source.Name}» ({source.Id}), {location}")
                        : $"Справочник «{type.Name}» нельзя заменить: его держит источник данных «{source.Name}», {location}.");
                }
            }
    }

    private static BackupDataSetSource StructuralTableSource(BackupDataSetSource source, HashSet<Guid> systemFileIds)
    {
        if (!systemFileIds.Contains(source.FileId) || !TableSourceMetadata.IsTableMarker(source.SheetOrPath))
            return source;

        return source with
        {
            CachedSchema = TableSourceMetadata.StructuralSchema(source.CachedSchema),
            CachedRowCount = DataSetSource.UnstoredRowCount,
            CachedData = null,
        };
    }

    private async Task<HashSet<Guid>> RestoreDataSetSourcesAsync(
        BackupDataSetSource[] items, RestoreStats stats, List<string> warnings, CancellationToken ct)
    {
        if (items.Length == 0) return [];
        var existing = await db.DataSetSources.Select(x => x.Id).ToHashSetAsync(ct);
        var files = await db.DataSetFiles.ToDictionaryAsync(x => x.Id, x => x.Format, ct);
        var systemFileIds = files.Where(p => p.Value == DataSetFormat.System).Select(p => p.Key).ToHashSet();

        var (ok, orphans) = Split(items, i => files.ContainsKey(i.FileId));
        Warn(warnings, orphans.Count, "источников данных", "их набора нет ни в копии, ни в системе");

        var (c, u) = await UpsertAsync(ok.Select(i => StructuralTableSource(i, systemFileIds))
            .Select(i => (i.Id, DataSetSource.Restore(
                i.Id, i.FileId, i.Name, i.SheetOrPath, i.ColumnExpressions, i.CachedSchema,
                i.CachedRowCount, i.CachedData, i.Tags, i.RowFilter, i.ComputedColumns, i.SortSpec,
                // Неизвестная причина устаревания — не повод терять источник: это подсказка человеку.
                i.StaleReason is not null && Enum.TryParse<DataSetStaleReason>(i.StaleReason, out var reason)
                    ? reason : null,
                i.MaterializeTypeId, i.MaterializeMapping, i.MaterializeDiscriminator,
                i.MaterializeByIdColumn, i.CreatedAt, i.UpdatedAt))), existing, ct);
        stats.Count("Источники данных", c, u);
        return ok.Select(source => source.Id).ToHashSet();
    }
}
