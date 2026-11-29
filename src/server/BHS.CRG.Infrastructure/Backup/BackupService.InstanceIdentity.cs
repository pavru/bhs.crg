using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Storage;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private async Task<Guid> CheckContinuationAsync(BackupManifest manifest, long version, CancellationToken ct)
    {
        var current = await _identity.LockAsync(version, ct);
        if (manifest.IncludesProjectData is not true || manifest.ModuleData is null)
            throw new ConflictException("Продолжить экземпляр можно только из полной резервной копии.");
        if (manifest.InstanceId is not { } source || source == Guid.Empty)
            throw new ConflictException("В полной копии нет действительного UUID источника.");
        if (manifest.SchemaVersion != CurrentSchemaVersion)
            throw new ConflictException("Для продолжения экземпляра требуется совместимая полная копия.");
        if (manifest.OmittedModules is { Length: > 0 } omitted)
            throw new ConflictException(
                $"В копию не вошли данные выключенных модулей: {string.Join(", ", omitted)}. Включите их на источнике и снимите копию снова.");
        if (manifest is not
            {
                Constructions: not null, Sections: not null, DocumentSets: not null, Documents: not null,
                DocumentSetPlans: not null, WorkPlanItems: not null, DataSetFiles: not null,
                DataSetSources: not null, DataSetBindings: not null, Reconciliations: not null,
                MaterialQualityLinks: not null, PeriodClosures: not null,
            })
            throw new ConflictException("В полной копии отсутствуют разделы проектных данных.");
        var available = modules.Modules.Select(module => module.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (manifest.ModuleData.Any(section => !available.Contains(section.Module) &&
                section.Tables.Any(table => table.Rows.Length > 0)))
            throw new ConflictException("Для продолжения экземпляра включите модули, данные которых есть в копии.");

        if (source != current.InstanceId)
        {
            if (await periods.HasHistoryForContinuationAsync(ct))
                throw new ConflictException("Продолжить другой экземпляр можно только на чистом назначении.");
            await db.Database.ExecuteSqlRawAsync("""
                LOCK TABLE constructions, sections, document_sets, document_set_plans, work_plan_items,
                    document_facets, generated_files, domain_objects, dataset_files, dataset_sources,
                    dataset_bindings, reconciliations, quality_documents, material_quality_links
                    IN SHARE ROW EXCLUSIVE MODE
                """, ct);
            var occupied = await db.Database.SqlQueryRaw<bool>("""
                SELECT (EXISTS (SELECT 1 FROM constructions)
                     OR EXISTS (SELECT 1 FROM sections)
                     OR EXISTS (SELECT 1 FROM document_sets)
                     OR EXISTS (SELECT 1 FROM work_plan_items)
                     OR EXISTS (SELECT 1 FROM document_facets)
                     OR EXISTS (SELECT 1 FROM dataset_files)
                     OR EXISTS (SELECT 1 FROM dataset_sources)
                     OR EXISTS (SELECT 1 FROM dataset_bindings)
                     OR EXISTS (SELECT 1 FROM reconciliations)
                     OR EXISTS (SELECT 1 FROM material_quality_links)
                     OR EXISTS (SELECT 1 FROM domain_objects WHERE "ScopeLevel" <> 'System')
                     OR EXISTS (SELECT 1 FROM quality_documents WHERE "Scope" <> 'System')) AS "Value"
                """).SingleAsync(ct);
            if (occupied || await HasModuleDataAsync(ct))
                throw new ConflictException("Продолжить другой экземпляр можно только на чистом назначении.");
        }

        return source;
    }

    private async Task<bool> HasModuleDataAsync(CancellationToken ct)
    {
        // Имена от PostgreSQL, экранированные как идентификаторы. Включены и сохранённые отключённые схемы.
        var tables = await db.Database.SqlQueryRaw<string>("""
            SELECT format('%I.%I', ns.nspname, t.relname) AS "Value"
            FROM pg_class t JOIN pg_namespace ns ON ns.oid = t.relnamespace
            WHERE t.relkind IN ('r', 'p') AND ns.nspname <> 'public'
              AND t.relname NOT IN ('__EFMigrationsHistory', 'field_reference_revisions')
              AND EXISTS (
                  SELECT 1 FROM pg_class history
                  WHERE history.relnamespace = ns.oid AND history.relname = '__EFMigrationsHistory'
              )
            ORDER BY ns.nspname, t.relname
            """).ToListAsync(ct);
        foreach (var table in tables)
        {
#pragma warning disable EF1003 // PostgreSQL format(%I) экранирует имена из системного каталога.
            await db.Database.ExecuteSqlRawAsync("LOCK TABLE " + table + " IN SHARE ROW EXCLUSIVE MODE", ct);
            if (await db.Database.SqlQueryRaw<bool>(
                    "SELECT EXISTS (SELECT 1 FROM " + table + ") AS \"Value\"").SingleAsync(ct))
                return true;
#pragma warning restore EF1003
        }
        return false;
    }

    private static BackupModuleSchema[] NormalizeDeviceIdentity(BackupManifest manifest)
    {
        var source = manifest.IncludesProjectData == true && manifest.InstanceId != Guid.Empty
            ? manifest.InstanceId : null;
        return (manifest.ModuleData ?? []).Select(section =>
            section.Schema == "work"
                ? section with { Tables = section.Tables.Select(table => NormalizeDeviceTable(table, source)).ToArray() }
                : section).ToArray();
    }

    private static BackupModuleTable NormalizeDeviceTable(BackupModuleTable table, Guid? source)
    {
        const string column = "InstanceId";
        if (table.Table is not ("device_invitations" or "device_sessions")) return table;
        return table with
        {
            Rows = table.Rows.Select(row =>
            {
                if (source is { } id && row.TryGetProperty(column, out var value) &&
                    value.ValueKind == JsonValueKind.String && value.TryGetGuid(out var actual) && id == actual)
                    return row;

                // Явный null важен и при upsert: старый архив не наследует UUID уже существующей строки.
                var fields = row.EnumerateObject().ToDictionary(field => field.Name, field => field.Value);
                fields[column] = JsonSerializer.SerializeToElement<Guid?>(null);
                return JsonSerializer.SerializeToElement(fields);
            }).ToArray(),
        };
    }
}
