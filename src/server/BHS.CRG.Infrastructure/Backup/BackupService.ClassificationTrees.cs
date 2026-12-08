using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Backup;

public partial class BackupService
{
    private const int TypedGroupsFormat = 2;

    private async Task<IReadOnlyDictionary<string, string>> RestoreEnumTypesAsync(
        BackupEnumType[] items, RestoreStats stats, CancellationToken ct)
    {
        var classification = items.Where(item => FieldTypeDeclarations.ClassificationTree.MatchesIdentity(item.Id, item.Code)).ToArray();
        if (classification.Length > 1)
            throw new ConflictException("Копия содержит повторное объявление перечисления «Дерево групп».");
        var treeCodes = classification.Length == 1
            ? await RestoreClassificationEnumAsync(classification[0], stats, ct)
            : new Dictionary<string, string>(StringComparer.Ordinal);

        var local = await db.EnumTypes.ToListAsync(ct);
        foreach (var item in items.Except(classification))
        {
            var existing = local.SingleOrDefault(type => type.Id == item.Id);
            var spec = FindDeclaration(_fieldTypes.Enumerations, item.Id, item.Code);
            var entity = EnumType.Restore(item.Id, item.Name, item.Code, item.Description,
                JsonDocument.Parse(item.Values.GetRawText()), item.CreatedAt, item.UpdatedAt, item.Group);
            if (spec is not null)
            {
                EnsureNoOtherOwnerOfCode(local, item.Id, item.Code);
                FieldTypePolicy.ValidateMetadata(spec, item.Module, item.EditLevel, item.IsSystemManaged);
                var incoming = FieldTypePolicy.Validate(entity, spec);
                if (existing is not null)
                {
                    FieldTypeProjector.EnsureManaged(existing, spec);
                    var saved = FieldTypePolicy.Validate(existing, spec);
                    var known = saved.ToDictionary(value => value.Code, StringComparer.OrdinalIgnoreCase);
                    if (incoming.Any(value => known.TryGetValue(value.Code, out var savedValue) && value.Code != savedValue.Code))
                        throw FieldTypePolicy.Collision(spec);
                    var added = incoming.Where(value => !known.ContainsKey(value.Code)).ToArray();
                    if (added.Length == 0) continue;
                    existing.Update(existing.Name, existing.Code, existing.Description,
                        FieldTypePolicy.ValuesJson(saved.Concat(added)));
                    stats.EnumTypesUpdated++;
                    continue;
                }
                entity.ConfirmDeclaration(spec.Module, spec.EditLevel, spec.Values.Select(value => value.Code).ToArray());
            }
            else
            {
                FieldTypePolicy.ValidateUserMetadata(item.Module, item.EditLevel, item.IsSystemManaged);
                EnsureNoManagedCollision(local, item.Id, item.Code);
            }

            if (existing is not null)
            {
                var tracked = db.Entry(existing);
                var version = existing.RowVersion;
                tracked.CurrentValues.SetValues(entity);
                tracked.Property(type => type.RowVersion).CurrentValue = version;
                stats.EnumTypesUpdated++;
            }
            else
            {
                db.EnumTypes.Add(entity);
                stats.EnumTypesCreated++;
            }
        }
        await db.SaveChangesAsync(ct);
        db.ChangeTracker.Clear();
        return treeCodes;
    }

    private static bool IsTypedClassificationSection(int? format, string section, List<string> warnings)
    {
        if (format == TypedGroupsFormat) return true;
        if (format is not null) throw new ConflictException($"«{section}»: неизвестный формат классификации.");
        warnings.Add($"«{section}»: пропущены группы и назначения прежнего формата.");
        return false;
    }

    private async Task<Dictionary<string, string>> RestoreClassificationEnumAsync(
        BackupEnumType item, RestoreStats stats, CancellationToken ct)
    {
        FieldTypePolicy.ValidateMetadata(FieldTypeDeclarations.ClassificationTree, item.Module, item.EditLevel, item.IsSystemManaged);
        using var values = JsonDocument.Parse(item.Values.GetRawText());
        var incoming = EnumType.Restore(item.Id, item.Name, item.Code, item.Description, values,
            item.CreatedAt, item.UpdatedAt, item.Group);
        var options = ClassificationTreeEnum.ReadValidatedOptions(incoming);
        await ClassificationTreeEnum.ProjectAsync(db, ct);
        var local = await db.EnumTypes.SingleAsync(row => row.Id == ClassificationTrees.EnumId, ct);
        var existing = ClassificationTreeEnum.ReadValidatedOptions(local);
        var known = existing.ToDictionary(option => option.Code, StringComparer.OrdinalIgnoreCase);
        var added = new List<ClassificationTrees.Option>();
        var treeCodes = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var option in options)
        {
            if (!known.TryGetValue(option.Code, out var saved))
                added.Add(option);
            else if (option.Code != saved.Code)
                treeCodes.Add(option.Code, saved.Code);
        }
        if (added.Count > 0)
        {
            local.Update(local.Name, local.Code, local.Description, ClassificationTrees.OptionsJson(existing.Concat(added)));
            await db.SaveChangesAsync(ct);
            stats.EnumTypesUpdated++;
        }
        return treeCodes;
    }

    private static BackupManifest UseLocalClassificationCodes(
        BackupManifest manifest, IReadOnlyDictionary<string, string> treeCodes)
    {
        if (treeCodes.Count == 0) return manifest;

        return manifest with { CommonDataEntries = [.. manifest.CommonDataEntries.Select(RemapTree)] };

        BackupCommonDataEntry RemapTree(BackupCommonDataEntry entry)
        {
            if (entry.CompositeTypeId != ClassificationTrees.GroupTypeId) return entry;
            var code = ValidateGroupData(entry.Data);
            if (!treeCodes.TryGetValue(code, out var localCode)) return entry;
            var data = JsonNode.Parse(entry.Data.GetRawText())!.AsObject();
            data[ClassificationTrees.TreeKey] = localCode;
            return entry with { Data = JsonSerializer.SerializeToElement(data) };
        }
    }

    private async Task ValidateClassificationImportAsync(BackupManifest manifest, CancellationToken ct)
    {
        ValidateClassificationDefinition(manifest.DocumentTypes);
        var groups = manifest.CommonDataEntries.Where(entry => entry.CompositeTypeId == ClassificationTrees.GroupTypeId).ToArray();
        if (groups.Length > 0 && (manifest.IncludesProjectData != true || manifest.KnowsRecordArchive != true
                || !manifest.DocumentTypes.Any(type => type.Id == ClassificationTrees.GroupTypeId)
                || manifest.EnumTypes?.Any(item => item.Id == ClassificationTrees.EnumId) != true))
            throw new ConflictException("Типизированные группы требуют полной копии с определениями классификации и состоянием архива.");

        var incomingIds = groups.Select(group => group.Id).ToHashSet();
        if (incomingIds.Count != groups.Length || incomingIds.Contains(Guid.Empty)
            || manifest.CommonDataEntries.Any(entry => entry.CompositeTypeId != ClassificationTrees.GroupTypeId && incomingIds.Contains(entry.Id))
            || manifest.Documents?.Any(document => document.CompositeTypeId == ClassificationTrees.GroupTypeId
                || incomingIds.Contains(document.Id)) == true)
            throw new ConflictException("Идентификатор группы повторяется среди записей или документов копии.");

        var current = await db.DomainObjects.AsNoTracking().Include(row => row.Facet)
            .Where(row => row.CompositeTypeId == ClassificationTrees.GroupTypeId
            || incomingIds.Contains(row.Id)).ToDictionaryAsync(row => row.Id, ct);
        if (manifest.CommonDataEntries.Any(entry => entry.CompositeTypeId != ClassificationTrees.GroupTypeId && current.ContainsKey(entry.Id))
            || manifest.Documents?.Any(document => current.ContainsKey(document.Id)) == true)
            throw new ConflictException("Идентификатор действующей группы занят другой записью в копии.");

        foreach (var group in groups)
        {
            if (group.Scope != nameof(CatalogScope.System) || group.ScopeId is not null || group.Aliases is { Length: > 0 })
                throw new ConflictException("Узел классификации должен быть системной записью.");
            var tree = ValidateGroupData(group.Data);
            if (tree == ClassificationTrees.WorkType && manifest.WorkTypeGroups?.Format != TypedGroupsFormat
                || tree == ClassificationTrees.Nomenclature && manifest.NomenclatureGroups?.Format != TypedGroupsFormat)
                throw new ConflictException("Для системного дерева в копии нужна типизированная секция назначений.");
            if (current.TryGetValue(group.Id, out var saved) && (!IsClassificationRow(saved)
                || ClassificationTrees.GroupTree(saved) != tree))
                throw new ConflictException("Копия пытается поменять тип, область или дерево существующей группы.");
        }
    }

    private static void ValidateClassificationDefinition(BackupDocumentType[] definitions)
    {
        foreach (var other in definitions.Where(type => type.Id != ClassificationTrees.GroupTypeId))
        {
            using var schema = JsonDocument.Parse(other.Schema.GetRawText());
            if (other.ParentId == ClassificationTrees.GroupTypeId
                || SchemaTags.SchemaHasTypeTag(schema, FunctionalTag.TypeClassificationGroup))
                throw new ConflictException("Копия пытается создать производный или второй тип группы классификации.");
        }
        var relevant = definitions.Where(type => type.Id == ClassificationTrees.GroupTypeId
            || ClassificationTrees.IsGroupCode(type.Code)).ToArray();
        if (relevant.Length == 0) return;
        using var expected = ModuleTypeProjectionHandler.ClassificationSchema();
        if (relevant.Length != 1 || relevant.Any(type => type.Id != ClassificationTrees.GroupTypeId
                || type.Code != ClassificationTrees.GroupTypeCode || type.Name != CoreRecordTypes.ClassificationGroup.Name
                || type.Kind != nameof(DocumentTypeKind.Composite) || type.ParentId is not null
                || type.Module != TypeOwner.Core || type.AllowsProxy || type.IsAbstract
                || type.Storage != nameof(TypeStorage.SharedObject) || type.Visibility != nameof(TypeVisibility.Shared)
                || type.EditLevel != nameof(SchemaEditLevel.Closed) || type.ReadChannels is { Length: > 0 }
                || !JsonElement.DeepEquals(type.Schema, expected.RootElement)))
            throw new ConflictException("Определение типа «Группа» в копии должно совпадать с объявлением ядра.");
    }

    private async Task ValidateClassificationGraphAsync(CancellationToken ct)
    {
        var all = await db.DomainObjects.AsNoTracking().Include(row => row.Facet)
            .Where(row => row.CompositeTypeId == ClassificationTrees.GroupTypeId).ToListAsync(ct);
        if (all.Count > 0)
        {
            var definition = await db.EnumTypes.AsNoTracking().SingleAsync(item => item.Id == ClassificationTrees.EnumId, ct);
            var known = ClassificationTreeEnum.ReadValidatedOptions(definition).Select(option => option.Code).ToHashSet();
            foreach (var tree in all.ToLookup(node => ValidateGroupData(node.Data.RootElement)))
            {
                if (!known.Contains(tree.Key)) throw new ConflictException($"Неизвестный код дерева «{tree.Key}».");
                ValidateTree(tree.ToDictionary(node => node.Id));
            }
        }

        await EnsureActiveGroupsAsync(ClassificationTrees.WorkType,
            await db.WorkTypeGroupMemberships.Select(pair => pair.GroupId).Distinct().ToListAsync(ct), ct);
        await EnsureActiveGroupsAsync(ClassificationTrees.Nomenclature,
            await db.NomenclatureGroupMemberships.Select(pair => pair.GroupId).Distinct().ToListAsync(ct), ct);
    }

    private static bool IsClassificationRow(DomainObject row) => row.CompositeTypeId == ClassificationTrees.GroupTypeId
        && row.ScopeLevel == CatalogScope.System && row.ScopeId is null && row.Facet is null;

    private static string ValidateGroupData(JsonElement data)
    {
        if (data.ValueKind != JsonValueKind.Object || !data.TryGetProperty(ClassificationTrees.TreeKey, out var tree)
            || tree.ValueKind != JsonValueKind.String || tree.GetString() is not { Length: > 0 } code
            || data.EnumerateObject().Any(prop => prop.Name is not (ClassificationTrees.TreeKey or ClassificationTrees.ParentKey))
            || data.TryGetProperty(ClassificationTrees.ParentKey, out var parent) && CatalogRefs.EntryId(parent) is null)
            throw new ConflictException("Копия содержит узел с недопустимым кодом дерева или ссылкой на родителя.");
        return code;
    }

    private static void ValidateTree(IReadOnlyDictionary<Guid, DomainObject> groups)
    {
        var names = new HashSet<(Guid?, string)>();
        var visited = new HashSet<Guid>();
        foreach (var group in groups.Values)
        {
            if (!IsClassificationRow(group) || ClassificationTrees.NormalizedGroupName(group.DisplayName) is not { } name)
                throw new ConflictException("Некорректная запись группы классификации.");
            if (!group.IsArchived && !names.Add((ClassificationTrees.ParentId(group), name.ToUpperInvariant())))
                throw new ConflictException("В одной ветке совпадают названия действующих групп.");

            var trail = new HashSet<Guid>();
            for (var node = group; !visited.Contains(node.Id);)
            {
                if (!trail.Add(node.Id)) throw new ConflictException("В дереве классификации есть цикл.");
                if (ClassificationTrees.ParentId(node) is not { } parentId) break;
                if (!groups.TryGetValue(parentId, out var parent) || !node.IsArchived && parent.IsArchived)
                    throw new ConflictException("Родитель отсутствует, находится в другом дереве или в архиве.");
                node = parent;
            }
            visited.UnionWith(trail);
        }
    }

    private async Task EnsureActiveGroupsAsync(string tree, IEnumerable<Guid> groupIds, CancellationToken ct)
    {
        var ids = groupIds.Distinct().ToArray();
        if (ids.Length > 0 && await db.InTree(tree).CountAsync(group => group.ArchivedAt == null && ids.Contains(group.Id), ct) != ids.Length)
            throw new ConflictException("Назначение указывает на отсутствующую, архивную или чужую группу.");
    }
}
