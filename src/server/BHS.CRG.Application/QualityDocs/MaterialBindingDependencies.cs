using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.QualityDocs;

public interface IEffectiveDataSetBindingReader
{
    Task<IReadOnlyList<DataSetBinding>> ReadAsync(CancellationToken ct);
}

internal static class MaterialBindingDependencies
{
    public static async Task<HashSet<Guid>> ChangedDocumentSetsAsync(Guid changedType,
        IReadOnlyList<DocumentType> before, IReadOnlyList<DocumentType> after, IReadOnlyList<string> identityFields,
        string? qualityField, MaterialKeySchema oldSchema, MaterialKeySchema nextSchema, bool referenceMatchingChanged,
        IEffectiveDataSetBindingReader bindingReader, IDocumentReferenceSourceReader documentReader,
        IRepository<DataSetSource> sourceRepo, IRepository<PrimitiveType> primitiveRepo,
        Func<IEnumerable<Guid>, Task<HashSet<Guid>>> readSetsWithProfiles, CancellationToken ct)
    {
        var oldTypes = before.ToDictionary(type => type.Id);
        var newTypes = after.ToDictionary(type => type.Id);
        var oldFields = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
        var newFields = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
        var lookupTypes = new HashSet<Guid>();
        var defaultsByType = new Dictionary<Guid, HashSet<string>>();
        var shapeChanged = false;
        foreach (var type in before.Where(type => DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, changedType, oldTypes)))
        {
            if (!SchemaTags.OrderedKeysWithTag(type, before, FunctionalTag.Identity)
                .SequenceEqual(SchemaTags.OrderedKeysWithTag(newTypes[type.Id], after, FunctionalTag.Identity)))
            {
                // Поиск по базовому каталогу учитывает карточки его подтипов.
                for (DocumentType? target = type; target is not null && lookupTypes.Add(target.Id);)
                    target = target.ParentId is { } parent ? oldTypes.GetValueOrDefault(parent) : null;
            }
            var old = FieldsOf(type.Id, oldTypes, oldFields);
            var next = FieldsOf(type.Id, newTypes, newFields);
            shapeChanged |= old.Keys.Union(next.Keys).Any(key => ShapeOf(old.GetValueOrDefault(key)) != ShapeOf(next.GetValueOrDefault(key)));
            var defaults = identityFields.Where(key => DefaultKeyValue(old.GetValueOrDefault(key))
                != DefaultKeyValue(next.GetValueOrDefault(key))).ToHashSet();
            if (qualityField is not null && HasQualityDefault(old.GetValueOrDefault(qualityField))
                != HasQualityDefault(next.GetValueOrDefault(qualityField))) defaults.Add(qualityField);
            if (defaults.Count > 0) defaultsByType.Add(type.Id, defaults);
        }
        if (!shapeChanged && !referenceMatchingChanged && lookupTypes.Count == 0 && defaultsByType.Count == 0) return [];

        var bindings = await bindingReader.ReadAsync(ct);
        if (bindings.Count == 0) return [];
        var ownerIds = bindings.Select(binding => binding.OwnerId).Distinct().ToArray();
        var owners = (await documentReader.ReadDocumentReferenceSourcesAsync(ownerIds, ct))
            .Where(row => row.ScopeId is not null).ToDictionary(row => row.Id);
        var documentBindings = bindings.Where(binding => owners.ContainsKey(binding.OwnerId)).ToArray();
        if (documentBindings.Length == 0) return [];
        var sourceIds = documentBindings.Select(binding => binding.SourceId).Distinct().ToArray();
        var sources = (await sourceRepo.FindAsync(source => sourceIds.Contains(source.Id), ct)).ToDictionary(source => source.Id);
        IReadOnlyDictionary<Guid, PrimitiveType> primitives = shapeChanged
            ? (await primitiveRepo.GetAllAsync(ct)).ToDictionary(type => type.Id) : new Dictionary<Guid, PrimitiveType>();
        var mappings = documentBindings.ToDictionary(binding => binding.Id, binding =>
            sources.TryGetValue(binding.SourceId, out var source) ? ReadMapping(binding, source) : null);
        var orderedByOwner = documentBindings.ToLookup(binding => binding.OwnerId);
        var profileSets = shapeChanged ? await readSetsWithProfiles(documentBindings
            .Where(binding => binding.TargetFieldKey is null && mappings[binding.Id]?.Pairs.Keys
                .Contains(LevelProfiles.ContextKey, StringComparer.OrdinalIgnoreCase) == true)
            .Select(binding => owners[binding.OwnerId].ScopeId!.Value)) : [];
        var comparers = new Dictionary<Guid, (GenerationContext.SchemaKeyComparer Before, GenerationContext.SchemaKeyComparer After)>();
        var keys = identityFields.ToHashSet();
        return documentBindings.Where(CanAffectBinding).Select(binding => owners[binding.OwnerId].ScopeId!.Value).ToHashSet();

        bool CanAffectBinding(DataSetBinding binding)
        {
            if (!sources.ContainsKey(binding.SourceId)) return false;
            var owner = owners[binding.OwnerId];
            var ownerType = owner.CompositeTypeId;
            var mapping = mappings[binding.Id];
            if (binding.TargetFieldKey is not { } fieldKey)
                return mapping is not null && ScalarMappingChanged(binding, owner, mapping);
            var old = FieldsOf(ownerType, oldTypes, oldFields).GetValueOrDefault(fieldKey);
            var next = FieldsOf(ownerType, newTypes, newFields).GetValueOrDefault(fieldKey);
            if (ShapeOf(old).Type != ShapeOf(next).Type) return true;
            if (old is null || next is null) return false;
            if (mapping is not { } config) return old.TypeId != next.TypeId;
            var rowType = config.MaterializeType ?? old.TypeId;
            if (rowType != (config.MaterializeType ?? next.TypeId)) return true;
            if (lookupTypes.Count > 0 && config.Pairs.Values.Any(UsesChangedLookup)) return true;

            var rowDepth = DocumentTypeSchemaReader.IsSingleComposite(old.Type) ? 0 : 1;
            return (shapeChanged || referenceMatchingChanged)
                    && UsesChangedValues(config.Pairs, (rowType, rowType), (rowType, rowType), rowDepth)
                || rowType is { } id && !config.Discriminated && defaultsByType.TryGetValue(id, out var defaults)
                    && defaults.Any(field => !config.Pairs.ContainsKey(field));
        }

        bool ScalarMappingChanged(DataSetBinding binding, DomainObject owner, Mapping mapping)
        {
            var ownerType = owner.CompositeTypeId;
            var old = FieldsOf(ownerType, oldTypes, oldFields);
            var next = FieldsOf(ownerType, newTypes, newFields);
            foreach (var (key, token) in mapping.Pairs)
            {
                if (string.IsNullOrEmpty(token)) continue;
                var oldField = old.GetValueOrDefault(key);
                var nextField = next.GetValueOrDefault(key);
                if (oldField is null && nextField is null) continue;
                if (lookupTypes.Count > 0 && UsesChangedLookup(token)) return true;

                var oldMode = DataSetColumnCoercion.ModeOf(oldField, primitives);
                var nextMode = DataSetColumnCoercion.ModeOf(nextField, primitives);
                if (oldField is null || nextField is null)
                {
                    if (CanWriteObject(oldField ?? nextField!, token) || HasEarlierValue(binding, owner, mapping, key, old, next))
                        return true;
                    continue;
                }

                if (DataSetMappingValue.ParseInline(token) is { } inline)
                {
                    var oldMatching = oldSchema.ContextFieldType(ownerType, key) ?? oldSchema.MappedTypeOf(inline.TypeId);
                    var nextMatching = nextSchema.ContextFieldType(ownerType, key) ?? nextSchema.MappedTypeOf(inline.TypeId);
                    if ((shapeChanged || referenceMatchingChanged)
                        && (UsesChangedValues(inline.Fields, (oldField.TypeId, oldMatching), (nextField.TypeId, nextMatching),
                                materialDepth: 0, coercionDepth: 1)
                            || shapeChanged && UsesChangedValues(inline.Fields, (oldField.TypeId, oldMatching),
                                (nextField.TypeId, nextMatching), materialDepth: 0, coercionDepth: 1, identityOnly: false)
                            && HasEarlierValue(binding, owner, mapping, key, old, next))) return true;
                }
                else if (oldMode != nextMode && !DataSetMappingValue.IsRef(token) && !DataSetMappingValue.IsFile(token)
                    && (oldMode == DataSetColumnMode.DocumentReference || nextMode == DataSetColumnMode.DocumentReference
                        || HasEarlierValue(binding, owner, mapping, key, old, next))) return true;
            }
            return false;
        }

        bool HasEarlierValue(DataSetBinding binding, DomainObject owner, Mapping mapping, string key,
            IReadOnlyDictionary<string, SchemaFieldInfo> old, IReadOnlyDictionary<string, SchemaFieldInfo> next)
        {
            if (!comparers.TryGetValue(owner.CompositeTypeId, out var pair))
                comparers[owner.CompositeTypeId] = pair = (new(old.Keys), new(next.Keys));
            return CanRevealEarlierValue(old, pair.Before) || CanRevealEarlierValue(next, pair.After);

            bool CanRevealEarlierValue(IReadOnlyDictionary<string, SchemaFieldInfo> fields, IEqualityComparer<string> comparer)
            {
                if (!fields.ContainsKey(key)) return false;
                // Профили заменяют одноимённые реквизиты и плагин до записи привязок.
                if (comparer.Equals(key, LevelProfiles.ContextKey))
                {
                    if (profileSets.Contains(owner.ScopeId!.Value)) return true;
                }
                else
                {
                    var kind = ContextValueKind(owner.Facet?.PluginData.RootElement ?? default, key, comparer)
                        ?? ContextValueKind(owner.Data.RootElement, key, comparer);
                    if (kind is JsonValueKind.Object or JsonValueKind.Array
                        || kind is null && BaseRefReader.GetBaseRefId(owner.Data.RootElement) is not null) return true;
                }

                // Проверка поля в маппинге точная, перезапись соблюдает правила регистра контекста.
                return mapping is { Discriminated: false } && HasMappedObject(mapping.Pairs.TakeWhile(entry => entry.Key != key))
                    || orderedByOwner[binding.OwnerId].TakeWhile(prior => prior.Id != binding.Id).Any(prior =>
                        prior.TargetFieldKey is { } target
                            ? comparer.Equals(target, key) && fields.ContainsKey(target)
                            : mappings[prior.Id] is { } earlier && HasMappedObject(earlier.Pairs));

                bool HasMappedObject(IEnumerable<KeyValuePair<string, string>> pairs) => pairs.Any(entry =>
                    comparer.Equals(entry.Key, key) && fields.TryGetValue(entry.Key, out var field)
                    && CanWriteObject(field, entry.Value));
            }
        }

        bool CanWriteObject(SchemaFieldInfo field, string token) => !string.IsNullOrEmpty(token)
            && (DataSetMappingValue.ParseInline(token) is not null || DataSetMappingValue.ParseRef(token) is not null
                || DataSetColumnCoercion.ModeOf(field, primitives) == DataSetColumnMode.DocumentReference);

        // Глубокий @@ref может заполнить «Качество» у материала выше по дереву.
        bool UsesChangedLookup(string token) =>
            DataSetMappingValue.ParseRef(token) is { IsIdentity: true } lookup && lookupTypes.Contains(lookup.TypeId)
            || DataSetMappingValue.ParseInline(token) is { } inline && inline.Fields.Values.Any(UsesChangedLookup);

        bool UsesChangedValues(IReadOnlyDictionary<string, string> mapping,
            (Guid? Declared, Guid? Matching) oldType, (Guid? Declared, Guid? Matching) newType,
            int materialDepth, int coercionDepth = 0, bool identityOnly = true)
        {
            if (materialDepth >= MaterialKeySchema.MaxDepth) return false;
            var old = FieldsOf(oldType.Declared, oldTypes, oldFields);
            var next = FieldsOf(newType.Declared, newTypes, newFields);
            var oldReferences = oldSchema.ReferenceFields(oldType.Matching);
            var newReferences = nextSchema.ReferenceFields(newType.Matching);
            foreach (var (key, token) in mapping)
            {
                if (string.IsNullOrEmpty(token)) continue;
                if ((oldReferences?.Contains(key) == true) != (newReferences?.Contains(key) == true))
                    return true;

                var onlyKeyFields = identityOnly && key != qualityField;
                var oldField = old.GetValueOrDefault(key);
                var newField = next.GetValueOrDefault(key);
                if (DataSetMappingValue.ParseInline(token) is { } inline)
                {
                    // Подбор видит тип из @@inline, а приведение ячеек использует только объявленную схему.
                    var oldMatching = oldSchema.FieldType(oldType.Matching, key) ?? oldSchema.MappedTypeOf(inline.TypeId);
                    var newMatching = nextSchema.FieldType(newType.Matching, key) ?? nextSchema.MappedTypeOf(inline.TypeId);
                    if (UsesChangedValues(inline.Fields, (oldField?.TypeId, oldMatching), (newField?.TypeId, newMatching),
                            materialDepth + 1, coercionDepth + 1, onlyKeyFields)) return true;
                }
                else if (shapeChanged && coercionDepth < DataSetColumnCoercion.MaxInlineDepth)
                {
                    var oldMode = DataSetColumnCoercion.ModeOf(oldField, primitives);
                    var newMode = DataSetColumnCoercion.ModeOf(newField, primitives);
                    // Документ из колонки может содержать строки материалов под неключевым полем.
                    var documentLink = oldMode == DataSetColumnMode.DocumentReference || newMode == DataSetColumnMode.DocumentReference;
                    if (oldMode != newMode && (documentLink || !onlyKeyFields || keys.Contains(key))
                        && DataSetMappingValue.ParseRef(token) is null && DataSetMappingValue.ParseFile(token) is null)
                        return true;
                }
            }
            return false;
        }
    }

    private static JsonValueKind? ContextValueKind(JsonElement obj, string key, IEqualityComparer<string> comparer)
    {
        JsonValueKind? kind = null;
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var property in obj.EnumerateObject())
                if (comparer.Equals(property.Name, key)) kind = property.Value.ValueKind;
        return kind;
    }

    private sealed record Mapping(Dictionary<string, string> Pairs, Guid? MaterializeType, bool Discriminated);

    private static Mapping? ReadMapping(DataSetBinding binding, DataSetSource source)
    {
        try
        {
            var fromSource = DataSetMappingValue.UsesSourceMapping(binding.Mapping, source.MaterializeTypeId);
            if (fromSource && !string.IsNullOrWhiteSpace(source.MaterializeByIdColumn)) return null;
            var json = DataSetMappingValue.EffectiveMappingJson(binding.Mapping, source.MaterializeTypeId, source.MaterializeMapping);
            if (source.MaterializeTypeId is not null && DataSetMappingValue.IsEmptyMapping(json)) return null;
            var pairs = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
            var discriminator = fromSource ? MaterializeDiscriminatorConfig.Parse(source.MaterializeDiscriminator) : null;
            if (discriminator is not null)
                pairs = pairs.Where(pair => discriminator.Rules.GetValueOrDefault(pair.Key) is { Count: > 0 }).ToDictionary();
            return new(pairs, fromSource ? source.MaterializeTypeId : null, discriminator is not null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static readonly IReadOnlyDictionary<string, SchemaFieldInfo> EmptyFields = new Dictionary<string, SchemaFieldInfo>();

    private static IReadOnlyDictionary<string, SchemaFieldInfo> FieldsOf(Guid? typeId, IReadOnlyDictionary<Guid, DocumentType> types,
        Dictionary<Guid, Dictionary<string, SchemaFieldInfo>> cache)
    {
        if (typeId is not { } id || !types.ContainsKey(id)) return EmptyFields;
        if (!cache.TryGetValue(id, out var fields))
            cache[id] = fields = DocumentTypeSchemaReader.EffectiveFields(id, types).ToDictionary(field => field.Key);
        return fields;
    }

    internal static (string? Type, Guid? Target) ShapeOf(SchemaFieldInfo? field) =>
        (field?.Type == "text" ? "string" : field?.Type, field?.TypeId);

    private static string DefaultKeyValue(SchemaFieldInfo? field) =>
        field is { DefaultValue: { ValueKind: JsonValueKind.String } value } && SchemaFieldKinds.IsScalar(field.Type)
            ? MatchKeyNormalizer.Normalize(value.GetString()) : "";

    private static bool HasQualityDefault(SchemaFieldInfo? field) =>
        field is { DefaultValue: { } value } && SchemaFieldKinds.IsScalar(field.Type) && MaterialIdentity.HasQualityValue(value);
}
