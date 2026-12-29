using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Domain.Storage;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private const string OccupiedContinuationTarget = "Продолжить другой экземпляр можно только на чистом назначении.";
    private sealed record InstanceContinuation(Guid Source, bool ChangesInstance);

    private InstanceContinuation ValidateContinuation(BackupManifest manifest, InstanceIdentityState current)
    {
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

        return new(source, source != current.InstanceId);
    }

    private async Task EnsureEmptyContinuationTargetAsync(bool lockTables, CancellationToken ct)
    {
        // До ожидания типов проверяем видимые данные. После захвата типов повторяем проверку
        // под блокировками записи, чтобы учесть данные, добавленные за время ожидания.
        var hasHistory = lockTables
            ? await periods.HasHistoryForContinuationAsync(ct)
            : await db.PeriodClosures.AnyAsync(ct);
        if (hasHistory) throw new ConflictException(OccupiedContinuationTarget);

        if (lockTables)
        {
            await db.Database.ExecuteSqlRawAsync("""
                LOCK TABLE constructions, sections, document_sets, document_set_plans, work_plan_items,
                    document_facets, generated_files, domain_objects, dataset_files, dataset_sources,
                    dataset_bindings, reconciliations, quality_documents, material_quality_links
                    IN SHARE ROW EXCLUSIVE MODE
                """, ct);
        }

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
        if (occupied || await HasModuleDataAsync(lockTables, ct))
            throw new ConflictException(OccupiedContinuationTarget);
    }

    private static void RequireRestoredProjects(BackupManifest manifest, RestoreStats stats)
    {
        // При переносе на чистое назначение все проектные записи должны вернуться из копии.
        // Сверяем счётчики операций, чтобы обычные предупреждения импорта оставались объяснением отказа.
        (string Label, int Expected)[] expected =
        [
            ("Стройки", manifest.Constructions!.Length),
            ("Разделы", manifest.Sections!.Length),
            ("Комплекты", manifest.DocumentSets!.Length),
            ("Строки плана", manifest.DocumentSetPlans!.Length),
            ("Позиции перечня работ", manifest.WorkPlanItems!.Length),
            ("Документы комплектов", manifest.Documents!.Length),
            ("Выпущенные файлы", manifest.Documents.Sum(document => document.GeneratedFiles.Length)),
            ("Наборы данных", manifest.DataSetFiles!.Length),
            ("Источники данных", manifest.DataSetSources!.Length),
            ("Привязки наборов", manifest.DataSetBindings!.Length),
            ("Сверки", manifest.Reconciliations!.Length),
            ("Связки с материалами", manifest.MaterialQualityLinks!.Length),
            ("Закрытия периода", manifest.PeriodClosures!.Length),
        ];
        var restored = (stats.ProjectSections() ?? []).ToDictionary(row => row.Label, row => row.Created + row.Updated);
        var incomplete = expected.Where(row => restored.GetValueOrDefault(row.Label) != row.Expected)
            .Select(row => row.Label).ToList();
        if (stats.QualityDocumentsCreated + stats.QualityDocumentsUpdated != (manifest.QualityDocuments?.Length ?? 0))
            incomplete.Add("Документы качества");
        if (stats.CommonDataEntriesCreated + stats.CommonDataEntriesUpdated != manifest.CommonDataEntries.Length)
            incomplete.Add("Общие данные");
        if (incomplete.Count > 0)
            throw new ConflictException($"Не все записи полной копии восстановлены: {string.Join(", ", incomplete)}.");
    }

    private async Task<bool> HasModuleDataAsync(bool lockTables, CancellationToken ct)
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
            if (lockTables)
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
