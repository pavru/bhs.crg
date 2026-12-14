using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Зависимости сертификатов от сохранённой настройки привязки, без чтения строк источника.</summary>
internal static class MaterialBindingDependencies
{
    public static async Task<HashSet<Guid>> ChangedDocumentSetsAsync(Guid changedType,
        IReadOnlyList<DocumentType> before, IReadOnlyList<DocumentType> after,
        IRepository<DataSetBinding> bindingRepo, IRepository<DataSetSource> sourceRepo,
        IRepository<DomainObject> objectRepo, CancellationToken ct)
    {
        var oldTypes = before.ToDictionary(type => type.Id);
        var newTypes = after.ToDictionary(type => type.Id);
        var lookupTypes = new HashSet<Guid>();
        var targetFields = new Dictionary<Guid, HashSet<string>>();
        foreach (var type in before.Where(type => DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, changedType, oldTypes)))
        {
            var oldIdentity = SchemaTags.OrderedKeysWithTag(type, before, FunctionalTag.Identity);
            var newIdentity = SchemaTags.OrderedKeysWithTag(newTypes[type.Id], after, FunctionalTag.Identity);
            if (!oldIdentity.SequenceEqual(newIdentity))
            {
                // Поиск по базовому каталогу берёт карточки всех его подтипов.
                for (DocumentType? target = type; target is not null && lookupTypes.Add(target.Id);)
                    target = target.ParentId is { } parent ? oldTypes.GetValueOrDefault(parent) : null;
            }
            if (type.Kind != DocumentTypeKind.Document) continue;
            var oldFields = FieldShapes(type.Id, oldTypes);
            var newFields = FieldShapes(type.Id, newTypes);
            var changedFields = oldFields.Keys.Union(newFields.Keys)
                .Where(key => oldFields.GetValueOrDefault(key) != newFields.GetValueOrDefault(key)).ToHashSet();
            if (changedFields.Count > 0) targetFields.Add(type.Id, changedFields);
        }
        if (lookupTypes.Count == 0 && targetFields.Count == 0) return [];

        var bindings = await bindingRepo.GetAllAsync(ct);
        if (bindings.Count == 0) return [];
        var ownerIds = bindings.Select(binding => binding.OwnerId).Distinct().ToArray();
        var documentTypes = before.Where(type => type.Kind == DocumentTypeKind.Document
            && (lookupTypes.Count > 0 || targetFields.ContainsKey(type.Id))).Select(type => type.Id).ToArray();
        var documents = await objectRepo.FindAsync(row => ownerIds.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set
            && row.ScopeId != null && documentTypes.Contains(row.CompositeTypeId), ct);
        var owners = documents.ToDictionary(row => row.Id);
        var documentBindings = bindings.Where(binding => owners.ContainsKey(binding.OwnerId)).ToArray();
        var sourceIds = documentBindings.Select(binding => binding.SourceId).Distinct().ToArray();
        var sources = sourceIds.Length == 0 ? [] : await sourceRepo.FindAsync(source => sourceIds.Contains(source.Id), ct);
        var bySource = sources.ToDictionary(source => source.Id);
        return documentBindings.Where(binding => CanAffectBinding(binding, bySource.GetValueOrDefault(binding.SourceId),
                targetFields.GetValueOrDefault(owners[binding.OwnerId].CompositeTypeId), lookupTypes))
            .Select(binding => owners[binding.OwnerId].ScopeId!.Value).ToHashSet();
    }

    private static Dictionary<string, (string Type, Guid? Target)> FieldShapes(Guid typeId,
        IReadOnlyDictionary<Guid, DocumentType> types) => DocumentTypeSchemaReader.EffectiveFields(typeId, types)
        .ToDictionary(field => field.Key, field => (field.Type, field.TypeId));

    private static bool CanAffectBinding(DataSetBinding binding, DataSetSource? source, IReadOnlySet<string>? targetFields,
        IReadOnlySet<Guid> lookupTypes)
    {
        if (binding.TargetFieldKey is { } target && targetFields?.Contains(target) == true) return true;
        if (lookupTypes.Count == 0 && (binding.TargetFieldKey is not null || targetFields is null)) return false;
        try
        {
            if (source?.MaterializeTypeId is not null && !string.IsNullOrWhiteSpace(source.MaterializeByIdColumn)
                && DataSetMappingValue.IsEmptyMapping(binding.Mapping)) return false;
            var json = DataSetMappingValue.EffectiveMappingJson(binding.Mapping, source?.MaterializeTypeId, source?.MaterializeMapping);
            var mapping = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
            return binding.TargetFieldKey is null && targetFields is not null
                && mapping.Any(pair => !string.IsNullOrEmpty(pair.Value) && targetFields.Contains(pair.Key))
                || lookupTypes.Count > 0 && mapping.Values.Any(UsesChangedLookup);
        }
        catch (JsonException)
        {
            return false; // Некорректный маппинг не подставляет значения и до правки схемы.
        }

        bool UsesChangedLookup(string token) => DataSetMappingValue.ParseRef(token) is { IsIdentity: true } lookup
            && lookupTypes.Contains(lookup.TypeId)
            || DataSetMappingValue.ParseInline(token) is { } inline && inline.Fields.Values.Any(UsesChangedLookup);
    }
}
