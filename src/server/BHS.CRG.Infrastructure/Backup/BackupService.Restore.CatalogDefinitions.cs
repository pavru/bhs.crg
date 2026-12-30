using System.Text.Json;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private static readonly ModuleTypeSpec[] CatalogSpecs =
        [.. CoreRecordTypes.All.SkipWhile(spec => spec != CoreRecordTypes.Unit)];

    private static bool IsCatalogType(string code) =>
        CatalogSpecs.Any(spec => string.Equals(spec.Code, code, StringComparison.OrdinalIgnoreCase));

    private sealed record FactoryDefinition(DocumentType Type, bool Catalog, HashSet<Guid> Targets);

    private sealed record CatalogRestorePlan(
        IReadOnlyList<DocumentType> Before, IReadOnlyDictionary<Guid, FactoryDefinition> Factories)
    {
        public Dictionary<Guid, DocumentType> Removed { get; } = [];
    }

    private async Task<CatalogRestorePlan> PlanCatalogRestoreAsync(CancellationToken ct)
    {
        var before = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        var byId = before.ToDictionary(type => type.Id);
        var byCode = before.ToDictionary(type => type.Code, StringComparer.Ordinal);
        var factories = new Dictionary<Guid, FactoryDefinition>();
        foreach (var spec in CatalogSpecs.Concat(aftercare.ProjectedModuleTypes))
        {
            if (!byCode.TryGetValue(spec.Code, out var type)
                || !ModuleTypeProjectionHandler.IsInitialType(type, spec, before)) continue;
            var targets = DocumentTypeSchemaReader.EffectiveFields(type.Id, byId)
                .Select(field => field.TypeId).OfType<Guid>().ToHashSet();
            factories.TryAdd(type.Id, new(type, CatalogSpecs.Contains(spec), targets));
        }
        return new(before, factories);
    }

    private async Task PreserveCatalogRollbackAsync(CatalogRestorePlan plan, BackupDocumentType[] items,
        CancellationToken ct)
    {
        var copyIds = items.Select(item => item.Id).ToHashSet();
        var merged = await db.DocumentTypes.AsNoTracking().ToListAsync(ct);
        var known = aftercare.PreviousCatalogRollbackConflicts(plan.Before)
            .Concat(aftercare.PreviousCatalogRollbackConflicts(merged.Where(type => copyIds.Contains(type.Id)).ToArray()))
            .ToHashSet();
        var conflicts = NewConflicts(merged);
        if (conflicts.Length == 0) return;

        var units = CoreDirectories.Root(merged, CoreRecordTypes.UnitCode).Type;
        if (units is not null && !copyIds.Contains(units.Id) && plan.Factories.ContainsKey(units.Id))
        {
            await RemoveUnoccupiedCatalogShellsAsync(plan, merged, items, holders, ct, units.Id);
            conflicts = NewConflicts(await db.DocumentTypes.AsNoTracking().ToListAsync(ct));
        }
        if (conflicts is [var first, ..])
            throw new ConflictException(
                $"Копия несовместима с местными типами при откате проекции «{first.Code}». "
                + $"{first.Reason} Восстановите копию на отдельном экземпляре исходной версии до обновления.");

        (string Code, string Reason)[] NewConflicts(IReadOnlyList<DocumentType> types) =>
            aftercare.PreviousCatalogRollbackConflicts(types).Where(conflict => !known.Contains(conflict)).ToArray();
    }

    private HashSet<Guid> CatalogShellsToLock(CatalogRestorePlan plan, BackupDocumentType[] items)
    {
        var shells = CatalogShellsToRemove(plan, plan.Before, items, obsoleteUnitId: null);
        // Старая копия классификатора может потребовать убрать добавленную локально цель единиц.
        // Занимаем её и её зависимости в том же порядке, что определения из копии.
        var affectedCodes = CatalogSpecs.Concat(aftercare.ProjectedModuleTypes
                .Where(spec => spec.Fields.Any(field => field.Target == CoreRecordTypes.UnitCode)))
            .Select(spec => spec.Code).ToHashSet(StringComparer.OrdinalIgnoreCase);
        var incomingIds = items.Select(item => item.Id).ToHashSet();
        if ((items.Any(item => affectedCodes.Contains(item.Code))
                || plan.Before.Any(type => incomingIds.Contains(type.Id) && affectedCodes.Contains(type.Code)))
            && CoreDirectories.Root(plan.Before, CoreRecordTypes.UnitCode).Type is { } unit
            && plan.Factories.ContainsKey(unit.Id))
            shells.UnionWith(CatalogShellsToRemove(plan, plan.Before, items, unit.Id));
        return shells;
    }

    private static bool ImportsNomenclature(BackupDocumentType[] items) =>
        items.Count(item => item.Schema.ValueKind == JsonValueKind.Object
            && item.Schema.TryGetProperty("tags", out var tags) && tags.ValueKind == JsonValueKind.Array
            && tags.EnumerateArray().Any(tag => tag.ValueKind == JsonValueKind.String
                && TagCode.CodeOf(tag.GetString()) == FunctionalTag.RoleNomenclature)) == 1;

    private static HashSet<Guid> CatalogShellsToRemove(CatalogRestorePlan plan, IReadOnlyList<DocumentType> all,
        BackupDocumentType[] items, Guid? obsoleteUnitId)
    {
        var copyIds = items.Select(item => item.Id).ToHashSet();
        // Допустимый вариант регистра сохраняется, если из копии появился точный корень под другим кодом.
        var codes = items.Select(item => item.Code).ToHashSet(StringComparer.Ordinal);
        var codesIgnoringCase = codes.ToHashSet(StringComparer.OrdinalIgnoreCase);
        var replaced = all.Where(type => codes.Contains(type.Code) && !copyIds.Contains(type.Id))
            .Select(type => type.Id).ToHashSet();
        var incomingNomenclature = ImportsNomenclature(items);
        var currentIds = all.Select(type => type.Id).ToHashSet();
        // Совпадение только по регистру сохраняет корень и при проверке роли, и при разборе цепочки.
        var available = plan.Factories.Values.Where(entry => currentIds.Contains(entry.Type.Id) && !copyIds.Contains(entry.Type.Id)
            && !plan.Removed.ContainsKey(entry.Type.Id)
            && (!entry.Catalog || codes.Contains(entry.Type.Code) || !codesIgnoringCase.Contains(entry.Type.Code))).ToArray();
        var removed = available.Where(entry => entry.Catalog && (entry.Type.Id == obsoleteUnitId
            || replaced.Contains(entry.Type.Id) || entry.Targets.Overlaps(replaced)
            || incomingNomenclature && entry.Type.Code == CoreRecordTypes.NomenclatureCode))
            .Select(entry => entry.Type.Id).ToHashSet();
        while (available.FirstOrDefault(entry => !removed.Contains(entry.Type.Id)
            && entry.Targets.Overlaps(removed)) is { } dependent)
            removed.Add(dependent.Type.Id);
        return removed;
    }

    private async Task RemoveUnoccupiedCatalogShellsAsync(CatalogRestorePlan plan, IReadOnlyList<DocumentType> all,
        BackupDocumentType[] items, IRecordHolders recordHolders, CancellationToken ct, Guid? obsoleteUnitId = null)
    {
        var removed = CatalogShellsToRemove(plan, all, items, obsoleteUnitId);
        var copyIds = items.Select(item => item.Id).ToHashSet();
        var codes = items.Select(item => item.Code).ToHashSet(StringComparer.Ordinal);
        if (ImportsNomenclature(items) && all.FirstOrDefault(type => !copyIds.Contains(type.Id)
            && !codes.Contains(type.Code) && !removed.Contains(type.Id)
            && SchemaTags.SchemaHasTypeTag(type.Schema, FunctionalTag.RoleNomenclature)) is { } existing)
            throw new ConflictException("В копии и на этой системе разные справочники номенклатуры. "
                + $"Существующий тип «{existing.Code}» уже несёт эту роль.");

        if (removed.Count == 0) return;
        // Потребность в откате обнаруживается после слияния. Здесь уже есть другие замки,
        // поэтому дополнительное определение можно занять только без ожидания.
        if (obsoleteUnitId is not null)
            foreach (var id in removed)
                await CatalogTypeReplacementLock.EnsureRemovalAsync(db, id, ct);
        var incoming = items.Where(item => Enum.TryParse<DocumentTypeKind>(item.Kind, out _)).ToArray();
        var incomingReferences = incoming.SelectMany(item => TypeOwnershipRules.ReferencedTypeIds(item.Schema)).ToHashSet();
        var incomingSchemas = incoming.Select(item => item.Schema.GetRawText()).ToArray();
        var overwritten = obsoleteUnitId is null ? incoming.Select(item => item.Id).ToArray() : [];
        while (removed.Count > 0)
        {
            var leaf = removed.FirstOrDefault(id => !removed.Any(other => plan.Factories[other].Targets.Contains(id)));
            if (leaf == Guid.Empty)
                throw new ConflictException("Заводские определения ссылаются друг на друга. Восстановление остановлено.");
            var factory = plan.Factories[leaf].Type;
            await RemoveUnusedFactoryTemplateAsync(leaf, ct);
            var leafText = leaf.ToString();
            var schemaHolds = incomingReferences.Contains(leaf)
                || incomingSchemas.Any(schema => schema.Contains(leafText, StringComparison.OrdinalIgnoreCase));
            var holder = incoming.Any(item => item.ParentId == leaf) ? "родитель типа из копии"
                : schemaHolds ? "схема типа из копии" : null;
            if (holder is null)
            {
                if (overwritten.Length > 0)
                {
                    var replacedChildren = db.DocumentTypes.Where(type => type.ParentId == leaf && overwritten.Contains(type.Id));
                    // Если дочерних типов из копии ещё нет в базе, UPDATE не нужен.
                    // Даже без строк он взял бы замок таблицы до проверки держателей.
                    if (await replacedChildren.AnyAsync(ct))
                        await replacedChildren.ExecuteUpdateAsync(setters => setters.SetProperty(type => type.ParentId, (Guid?)null), ct);
                }
                holder = await HolderOfAsync(recordHolders, leaf, ct, overwritten);
            }
            if (holder is not null)
                throw new ConflictException(
                    $"Системный справочник «{factory.Name}» нельзя заменить определением из копии: его держит {holder}.");
            await RemoveUnchangedTypeAsync(factory, ct);
            removed.Remove(leaf);
            plan.Removed.Add(leaf, factory);
        }
    }
}
