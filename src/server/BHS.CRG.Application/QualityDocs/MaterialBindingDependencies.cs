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
        IReadOnlyList<string> identityFields, MaterialKeySchema oldSchema, IReadOnlySet<string> untypedFields,
        IRepository<DataSetBinding> bindingRepo, IRepository<DataSetSource> sourceRepo,
        IRepository<DomainObject> objectRepo, CancellationToken ct)
    {
        var oldTypes = before.ToDictionary(type => type.Id);
        var newTypes = after.ToDictionary(type => type.Id);
        var lookupTypes = new HashSet<Guid>();
        var targetFields = new Dictionary<Guid, HashSet<string>>();
        var rowFields = new Dictionary<Guid, (HashSet<string> Converted, HashSet<string> Defaults)>();
        var oldFieldsByType = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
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
            var oldFields = OldFields(type.Id);
            var newFields = FieldsOf(type.Id, newTypes);
            var converted = identityFields.Where(key => ShapeOf(oldFields.GetValueOrDefault(key))
                != ShapeOf(newFields.GetValueOrDefault(key))).ToHashSet();
            var defaults = identityFields.Where(key => DefaultKeyValue(oldFields.GetValueOrDefault(key))
                != DefaultKeyValue(newFields.GetValueOrDefault(key))).ToHashSet();
            if (converted.Count > 0 || defaults.Count > 0) rowFields.Add(type.Id, (converted, defaults));

            if (type.Kind == DocumentTypeKind.Document)
            {
                var changedFields = oldFields.Keys.Union(newFields.Keys).Where(key => ShapeOf(oldFields.GetValueOrDefault(key))
                    != ShapeOf(newFields.GetValueOrDefault(key))).ToHashSet();
                if (changedFields.Count > 0) targetFields.Add(type.Id, changedFields);
            }
        }
        var anyOwner = untypedFields.Count > 0 || lookupTypes.Count > 0 || rowFields.Count > 0;
        if (!anyOwner && targetFields.Count == 0) return [];

        var bindings = await bindingRepo.GetAllAsync(ct);
        if (bindings.Count == 0) return [];
        var ownerIds = bindings.Select(binding => binding.OwnerId).Distinct().ToArray();
        var documentTypes = before.Where(type => type.Kind == DocumentTypeKind.Document
            && (anyOwner || targetFields.ContainsKey(type.Id))).Select(type => type.Id).ToArray();
        var documents = await objectRepo.FindAsync(row => ownerIds.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set
            && row.ScopeId != null && documentTypes.Contains(row.CompositeTypeId), ct);
        var owners = documents.ToDictionary(row => row.Id);
        var documentBindings = bindings.Where(binding => owners.ContainsKey(binding.OwnerId)).ToArray();
        var sourceIds = documentBindings.Select(binding => binding.SourceId).Distinct().ToArray();
        var sources = sourceIds.Length == 0 ? [] : await sourceRepo.FindAsync(source => sourceIds.Contains(source.Id), ct);
        var bySource = sources.ToDictionary(source => source.Id);
        return documentBindings.Where(CanAffectBinding)
            .Select(binding => owners[binding.OwnerId].ScopeId!.Value).ToHashSet();

        Dictionary<string, SchemaFieldInfo> OldFields(Guid id)
        {
            if (!oldFieldsByType.TryGetValue(id, out var fields))
                oldFieldsByType[id] = fields = FieldsOf(id, oldTypes);
            return fields;
        }

        bool CanAffectBinding(DataSetBinding binding)
        {
            var ownerType = owners[binding.OwnerId].CompositeTypeId;
            var changedTargets = targetFields.GetValueOrDefault(ownerType);
            if (binding.TargetFieldKey is { } target && changedTargets?.Contains(target) == true) return true;
            var targetField = binding.TargetFieldKey is { } key ? OldFields(ownerType).GetValueOrDefault(key) : null;
            if (binding.TargetFieldKey is not null && targetField is null) return false;

            var source = bySource.GetValueOrDefault(binding.SourceId);
            try
            {
                var fromSource = DataSetMappingValue.UsesSourceMapping(binding.Mapping, source?.MaterializeTypeId);
                if (fromSource && !string.IsNullOrWhiteSpace(source?.MaterializeByIdColumn)) return false;
                var json = fromSource ? source?.MaterializeMapping ?? "{}" : binding.Mapping;
                var mapping = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
                if (lookupTypes.Count > 0 && mapping.Values.Any(UsesChangedLookup)) return true;
                if (targetField is null)
                    return changedTargets is not null && mapping.Any(pair => !string.IsNullOrEmpty(pair.Value)
                        && changedTargets.Contains(pair.Key)) || UsesChangedUntypedField(mapping, ownerType);

                // Тот же приоритет, что в генерации: собственный маппинг использует тип поля,
                // материализованный — тип источника. Умолчания дополняют только незамапленные поля.
                var rowType = fromSource ? source?.MaterializeTypeId : targetField.TypeId;
                if (UsesChangedUntypedField(mapping, rowType)) return true;
                if (rowType is not { } id || !rowFields.TryGetValue(id, out var changed)) return false;
                return changed.Converted.Any(field => !string.IsNullOrEmpty(mapping.GetValueOrDefault(field)))
                    || changed.Defaults.Any(field => !mapping.ContainsKey(field))
                        && (!fromSource || MaterializeDiscriminatorConfig.Parse(source?.MaterializeDiscriminator) is null);
            }
            catch (JsonException)
            {
                return false; // Некорректный маппинг не подставляет значения и до правки схемы.
            }
        }

        bool UsesChangedLookup(string token) => DataSetMappingValue.ParseRef(token) is { IsIdentity: true } lookup
            && lookupTypes.Contains(lookup.TypeId)
            || DataSetMappingValue.ParseInline(token) is { } inline && inline.Fields.Values.Any(UsesChangedLookup);

        bool UsesChangedUntypedField(IReadOnlyDictionary<string, string> mapping, Guid? type)
        {
            if (untypedFields.Count == 0) return false;
            if (type is null && untypedFields.Any(field => !string.IsNullOrEmpty(mapping.GetValueOrDefault(field))))
                return true;
            return mapping.Any(pair => DataSetMappingValue.ParseInline(pair.Value) is { } inline
                && UsesChangedUntypedField(inline.Fields, oldSchema.FieldType(type, pair.Key)));
        }
    }

    private static Dictionary<string, SchemaFieldInfo> FieldsOf(Guid typeId, IReadOnlyDictionary<Guid, DocumentType> types) =>
        DocumentTypeSchemaReader.EffectiveFields(typeId, types).ToDictionary(field => field.Key);

    private static (string? Type, Guid? Target) ShapeOf(SchemaFieldInfo? field) => (field?.Type, field?.TypeId);

    private static string DefaultKeyValue(SchemaFieldInfo? field) =>
        field is { DefaultValue: { ValueKind: JsonValueKind.String } value } && SchemaFieldKinds.IsScalar(field.Type)
            ? MatchKeyNormalizer.Normalize(value.GetString()) : "";
}
