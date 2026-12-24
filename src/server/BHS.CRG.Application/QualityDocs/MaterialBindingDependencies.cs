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
        IReadOnlyDictionary<Guid, JsonElement> replacements, MaterialDocumentFields.Sources fields,
        IEffectiveDataSetBindingReader bindingReader, IDocumentReferenceSourceReader documentReader,
        IRepository<DataSetSource> sourceRepo, IRepository<PrimitiveType> primitiveRepo,
        Func<Guid, ValueTask<ScopeAncestry>> readScope,
        Func<IEnumerable<Guid>, Task<HashSet<Guid>>> readSetsWithProfiles, CancellationToken ct)
    {
        var oldTypes = before.ToDictionary(type => type.Id);
        var newTypes = after.ToDictionary(type => type.Id);
        var oldFields = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
        var newFields = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
        var lookupTypes = new HashSet<Guid>();
        var defaultsByType = new Dictionary<Guid, HashSet<string>>();
        var objectDefaultsByDocument = new Dictionary<Guid, HashSet<string>>();
        var comparers = new Dictionary<Guid, (GenerationContext.SchemaKeyComparer Before, GenerationContext.SchemaKeyComparer After)>();
        var defaultMaterialFields = identityFields.ToHashSet(StringComparer.Ordinal);
        if (qualityField is not null) defaultMaterialFields.Add(qualityField);
        var shapeChanged = false;
        var caseRulesChanged = false;
        var changedTypes = before.Where(type => DocumentTypeSchemaReader.IsSameOrDescendant(type.Id, changedType, oldTypes)).ToArray();
        foreach (var type in changedTypes)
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
            if (type.Kind == DocumentTypeKind.Document)
            {
                var names = ComparersOf(type.Id, old, next);
                caseRulesChanged |= !names.Before.HasSameCaseRules(names.After);
            }
            var fieldKeys = old.Keys.Union(next.Keys);
            shapeChanged |= fieldKeys.Any(key => ShapeOf(old.GetValueOrDefault(key)) != ShapeOf(next.GetValueOrDefault(key)));
            var defaults = identityFields.Where(key => DefaultKeyValue(old.GetValueOrDefault(key))
                != DefaultKeyValue(next.GetValueOrDefault(key))).ToHashSet();
            if (qualityField is not null && HasQualityDefault(old.GetValueOrDefault(qualityField))
                != HasQualityDefault(next.GetValueOrDefault(qualityField))) defaults.Add(qualityField);
            if (defaults.Count > 0) defaultsByType.Add(type.Id, defaults);
        }
        // Умолчание может зависеть от реквизитов другого документа и от схемы сопоставления ключей.
        var compareDefaultReferences = replacements.Count > 0 || caseRulesChanged || referenceMatchingChanged;
        foreach (var type in (compareDefaultReferences ? before : changedTypes).Where(type => type.Kind == DocumentTypeKind.Document))
        {
            var old = FieldsOf(type.Id, oldTypes, oldFields);
            var next = FieldsOf(type.Id, newTypes, newFields);
            var names = ComparersOf(type.Id, old, next);
            var changedDefaults = old.Keys.Union(next.Keys).Where(key =>
            {
                var saved = ObjectDefault(old.GetValueOrDefault(key));
                var draft = ObjectDefault(next.GetValueOrDefault(key));
                if (saved is null && draft is null) return false;
                return replacements.Count > 0 || DefaultsDiffer(saved, draft)
                    || names.Before.AllowsCaseAlias(key) != names.After.AllowsCaseAlias(key)
                    || compareDefaultReferences && saved is { } value
                        && MaterialDocumentFields.ContainsReference(value, defaultMaterialFields);
            }).ToHashSet();
            if (changedDefaults.Count > 0) objectDefaultsByDocument.Add(type.Id, changedDefaults);
        }
        var mappingImpact = shapeChanged || referenceMatchingChanged || lookupTypes.Count > 0 || defaultsByType.Count > 0;
        if (!mappingImpact && objectDefaultsByDocument.Count == 0) return [];

        var bindings = await bindingReader.ReadAsync(ct);
        var candidates = mappingImpact ? bindings : bindings.Where(binding => binding.TargetFieldKey is null).ToArray();
        var ownerIds = candidates.Select(binding => binding.OwnerId).Distinct().ToArray();
        if (ownerIds.Length == 0) return [];
        var owners = (await documentReader.ReadDocumentReferenceSourcesAsync(ownerIds, ct))
            .Where(row => row.ScopeId is not null).ToDictionary(row => row.Id);
        var documentBindings = candidates.Where(binding => owners.ContainsKey(binding.OwnerId)).ToArray();
        if (documentBindings.Length == 0) return [];
        var affected = await ReadChangedObjectDefaultsAsync();
        if (!mappingImpact) return affected;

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
        var keys = identityFields.ToHashSet();
        affected.UnionWith(documentBindings.Where(CanAffectBinding).Select(binding => owners[binding.OwnerId].ScopeId!.Value));
        return affected;

        (GenerationContext.SchemaKeyComparer Before, GenerationContext.SchemaKeyComparer After) ComparersOf(Guid typeId,
            IReadOnlyDictionary<string, SchemaFieldInfo> old, IReadOnlyDictionary<string, SchemaFieldInfo> next)
        {
            if (!comparers.TryGetValue(typeId, out var names))
                comparers[typeId] = names = (new(old.Keys), new(next.Keys));
            return names;
        }

        async Task<HashSet<Guid>> ReadChangedObjectDefaultsAsync()
        {
            var defaultsBySet = new Dictionary<Guid, HashSet<(JsonElement Before, JsonElement After)>>();
            var pending = new List<(DomainObject Owner, ScopeAncestry Scope, HashSet<string> Keys)>();
            var scalarOwners = documentBindings.Where(binding => binding.TargetFieldKey is null)
                .Select(binding => binding.OwnerId).Distinct().Select(id => owners[id]);
            foreach (var owner in scalarOwners)
            {
                if (!objectDefaultsByDocument.TryGetValue(owner.CompositeTypeId, out var keys)) continue;
                var saved = fields.DataOf(owner, draft: false);
                var draft = fields.DataOf(owner, draft: true);
                if (BaseRefReader.GetBaseRefId(saved) is not null || BaseRefReader.GetBaseRefId(draft) is not null)
                    pending.Add((owner, await readScope(owner.ScopeId!.Value), keys));
                else CollectObjectDefaultPairs(owner, keys, saved, draft, defaultsBySet);
            }

            while (pending.Count > 0)
            {
                for (var index = pending.Count - 1; index >= 0; index--)
                {
                    var (owner, scope, keys) = pending[index];
                    var saved = fields.EffectiveData(owner, scope, draft: false, rejectMalformed: false,
                        out var savedComplete, requireComplete: true);
                    var draft = fields.EffectiveData(owner, scope, draft: true, rejectMalformed: false,
                        out var draftComplete, requireComplete: true);
                    if (!savedComplete || !draftComplete) continue;
                    CollectObjectDefaultPairs(owner, keys, saved, draft, defaultsBySet);
                    pending.RemoveAt(index);
                }
                if (pending.Count > 0) await fields.LoadMissingAsync(ct);
            }

            if (defaultsBySet.Count == 0) return [];
            var scopedDefaults = new List<(Guid SetId, ScopeAncestry Scope, HashSet<(JsonElement Before, JsonElement After)> Values)>();
            foreach (var (set, values) in defaultsBySet)
                scopedDefaults.Add((set, await readScope(set), values));

            var savedFields = new MaterialDocumentFields.DefaultReferenceContext(new(fields, draft: false),
                oldSchema, id => ComparerOf(id, draft: false));
            var draftFields = new MaterialDocumentFields.DefaultReferenceContext(new(fields, draft: true),
                nextSchema, id => ComparerOf(id, draft: true));
            var marker = RefProvenance.NewQualityReferenceKey();
            var result = new HashSet<Guid>();
            do
            {
                result.Clear();
                foreach (var (set, scope, values) in scopedDefaults)
                    if (values.Any(pair => MaterialDocumentFields.DefaultSelectionDiffers(pair.Before, pair.After, scope,
                        savedFields, draftFields, marker, identityFields, qualityField))) result.Add(set);
            }
            while (await fields.LoadMissingAsync(ct));
            return result;

            GenerationContext.SchemaKeyComparer ComparerOf(Guid id, bool draft)
            {
                var names = ComparersOf(id, FieldsOf(id, oldTypes, oldFields), FieldsOf(id, newTypes, newFields));
                return draft ? names.After : names.Before;
            }
        }

        void CollectObjectDefaultPairs(DomainObject owner, HashSet<string> keys, JsonElement saved, JsonElement draft,
            Dictionary<Guid, HashSet<(JsonElement Before, JsonElement After)>> defaultsBySet)
        {
            var typeId = owner.CompositeTypeId;
            var old = FieldsOf(typeId, oldTypes, oldFields);
            var next = FieldsOf(typeId, newTypes, newFields);
            var names = ComparersOf(typeId, old, next);
            var plugin = owner.Facet?.PluginData.RootElement ?? default;
            // Умолчания записываются после CSV, в том числе для полей вне маппинга.
            var previous = AvailableDefaults(old, saved, names.Before);
            var proposed = AvailableDefaults(next, draft, names.After);
            foreach (var (key, (_, value)) in previous)
            {
                if (proposed.TryGetValue(key, out var nextValue) && names.Before.Equals(key, nextValue.Key))
                {
                    proposed.Remove(key);
                    AddComparison(value, nextValue.Value);
                }
                else AddComparison(value, null);
            }
            foreach (var (_, value) in proposed.Values) AddComparison(null, value);

            void AddComparison(JsonElement? before, JsonElement? after)
            {
                if (!DefaultsDiffer(before, after) && !(compareDefaultReferences && before is { } value
                    && MaterialDocumentFields.ContainsReference(value, defaultMaterialFields))) return;
                var set = owner.ScopeId!.Value;
                if (!defaultsBySet.TryGetValue(set, out var values)) defaultsBySet[set] = values = [];
                values.Add((before.GetValueOrDefault(), after.GetValueOrDefault()));
            }

            Dictionary<string, (string Key, JsonElement Value)> AvailableDefaults(IReadOnlyDictionary<string, SchemaFieldInfo> schema,
                JsonElement data, GenerationContext.SchemaKeyComparer comparer)
            {
                var available = new Dictionary<string, (string Key, JsonElement Value)>(comparer);
                foreach (var key in keys)
                    if (ObjectDefault(schema.GetValueOrDefault(key)) is { } value && !comparer.Equals(key, LevelProfiles.ContextKey)
                        && ContextProperty(data, key, comparer) is null && ContextProperty(plugin, key, comparer) is null)
                        available.Add(key, (key, value));
                return available;
            }
        }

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
            var names = ComparersOf(ownerType, old, next);
            foreach (var (key, token) in mapping.Pairs)
            {
                if (string.IsNullOrEmpty(token)) continue;
                var oldField = old.GetValueOrDefault(key);
                var nextField = next.GetValueOrDefault(key);
                if (oldField is null && nextField is null) continue;
                if (ScalarFieldChanged(key, token, oldField, nextField)
                    && !HasLaterTextWrite(binding, key, token, old, next, names)) return true;
            }
            return false;

            bool ScalarFieldChanged(string key, string token, SchemaFieldInfo? oldField, SchemaFieldInfo? nextField)
            {
                if (lookupTypes.Count > 0 && UsesChangedLookup(token)) return true;
                if (oldField is null || nextField is null)
                    return CanWriteObject(oldField ?? nextField!, token) || CanExposeMaterial(key);
                if (names.Before.AllowsCaseAlias(key) != names.After.AllowsCaseAlias(key)
                    && CanExposeMaterial(key, aliasOnly: true)) return true;

                if (DataSetMappingValue.ParseInline(token) is { } inline)
                {
                    var oldMatching = oldSchema.ContextFieldType(ownerType, key) ?? oldSchema.MappedTypeOf(inline.TypeId);
                    var nextMatching = nextSchema.ContextFieldType(ownerType, key) ?? nextSchema.MappedTypeOf(inline.TypeId);
                    return (shapeChanged || referenceMatchingChanged)
                        && (UsesChangedValues(inline.Fields, (oldField.TypeId, oldMatching), (nextField.TypeId, nextMatching),
                                materialDepth: 0, coercionDepth: 1)
                            || shapeChanged && UsesChangedValues(inline.Fields, (oldField.TypeId, oldMatching),
                                (nextField.TypeId, nextMatching), materialDepth: 0, coercionDepth: 1, identityOnly: false)
                            && CanExposeMaterial(key));
                }

                var oldMode = DataSetColumnCoercion.ModeOf(oldField, primitives);
                var nextMode = DataSetColumnCoercion.ModeOf(nextField, primitives);
                return oldMode != nextMode && DataSetMappingValue.ParseRef(token) is null && DataSetMappingValue.ParseFile(token) is null
                    && (oldMode == DataSetColumnMode.DocumentReference || nextMode == DataSetColumnMode.DocumentReference
                        || CanExposeMaterial(key));
            }

            bool CanExposeMaterial(string key, bool aliasOnly = false) =>
                HasReplacementValue(binding, owner, mapping, key, old, names.Before, owner.Data.RootElement, aliasOnly)
                || HasReplacementValue(binding, owner, mapping, key, next, names.After,
                    replacements.GetValueOrDefault(owner.Id, owner.Data.RootElement), aliasOnly);
        }

        bool HasReplacementValue(DataSetBinding binding, DomainObject owner, Mapping mapping, string key,
            IReadOnlyDictionary<string, SchemaFieldInfo> fields, GenerationContext.SchemaKeyComparer comparer,
            JsonElement requisites, bool aliasOnly)
        {
            if (!fields.ContainsKey(key) || aliasOnly && !comparer.AllowsCaseAlias(key)) return false;
            // Профили заменяют одноимённые реквизиты и плагин до записи привязок.
            if (comparer.Equals(key, LevelProfiles.ContextKey))
            {
                if (Matches(LevelProfiles.ContextKey) && profileSets.Contains(owner.ScopeId!.Value)) return true;
            }
            else if (HasStoredOrDefaultValue()) return true;

            // Проверка поля в маппинге точная, перезапись соблюдает правила регистра контекста.
            return mapping is { Discriminated: false } && HasMappedObject(mapping.Pairs.TakeWhile(entry => entry.Key != key))
                || orderedByOwner[binding.OwnerId].TakeWhile(prior => prior.Id != binding.Id).Any(prior =>
                    prior.TargetFieldKey is { } target
                        ? Matches(target) && fields.ContainsKey(target)
                        : mappings[prior.Id] is { } earlier && HasMappedObject(earlier.Pairs));

            bool Matches(string name) => comparer.Equals(name, key) && (!aliasOnly || name != key);

            bool HasMappedObject(IEnumerable<KeyValuePair<string, string>> pairs) => pairs.Any(entry =>
                Matches(entry.Key) && fields.TryGetValue(entry.Key, out var field) && CanWriteObject(field, entry.Value));

            bool HasStoredOrDefaultValue()
            {
                var plugin = ContextProperty(owner.Facet?.PluginData.RootElement ?? default, key, comparer);
                if (plugin is { } property) return Matches(property.Name) && IsObjectOrArray(property.Value);
                var own = ContextProperty(requisites, key, comparer);
                if (own is { } requisite && Matches(requisite.Name) && IsObjectOrArray(requisite.Value)) return true;
                // Основа сливается по точному ключу, а контекст применяет регистр после слияния.
                if ((own is null || comparer.AllowsCaseAlias(key)) && BaseRefReader.GetBaseRefId(requisites) is not null)
                    return true;
                // Если привязка не записала ключ, генерация применит умолчание после неё.
                return own is null && !aliasOnly && ObjectDefault(fields[key]) is not null;
            }
        }

        bool CanWriteObject(SchemaFieldInfo field, string token) => !string.IsNullOrEmpty(token)
            && (DataSetMappingValue.ParseInline(token) is not null || DataSetMappingValue.ParseRef(token) is not null
                || DataSetColumnCoercion.ModeOf(field, primitives) == DataSetColumnMode.DocumentReference);

        bool HasLaterTextWrite(DataSetBinding binding, string key, string token,
            IReadOnlyDictionary<string, SchemaFieldInfo> old, IReadOnlyDictionary<string, SchemaFieldInfo> next,
            (GenerationContext.SchemaKeyComparer Before, GenerationContext.SchemaKeyComparer After) names)
        {
            // Генерация читает источник для каждой привязки. Вычисляемые колонки и живые
            // системные наборы могут дать другую строку при повторном чтении.
            var source = sources[binding.SourceId];
            if (source.Origin == DataOrigin.System || !string.IsNullOrWhiteSpace(source.ComputedColumns)
                && source.ComputedColumns != "[]" || SingleSourceColumn(token) is not { } column) return false;
            return orderedByOwner[binding.OwnerId].SkipWhile(prior => prior.Id != binding.Id).Skip(1).Any(later =>
                later.SourceId == binding.SourceId && later.TargetFieldKey is null
                && mappings[later.Id] is { Discriminated: false } config
                && config.Pairs.Any(pair => pair.Value == column && names.Before.Equals(key, pair.Key)
                    && names.After.Equals(key, pair.Key) && AcceptsText(old.GetValueOrDefault(pair.Key))
                    && AcceptsText(next.GetValueOrDefault(pair.Key))));

            bool AcceptsText(SchemaFieldInfo? field) => field is not null
                && DataSetColumnCoercion.ModeOf(field, primitives) == DataSetColumnMode.Text;
        }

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

    private static string? SingleSourceColumn(string token)
    {
        if (string.IsNullOrEmpty(token) || DataSetMappingValue.ParseRef(token) is not null
            || DataSetMappingValue.ParseFile(token) is not null) return null;
        if (DataSetMappingValue.ParseInline(token) is not { } inline) return token;
        var columns = inline.Fields.Values.Select(SingleSourceColumn).Distinct().Take(2).ToArray();
        return columns.Length == 1 ? columns[0] : null;
    }

    private static JsonProperty? ContextProperty(JsonElement obj, string key, IEqualityComparer<string> comparer)
    {
        JsonProperty? result = null;
        if (obj.ValueKind == JsonValueKind.Object)
            foreach (var property in obj.EnumerateObject())
                if (comparer.Equals(property.Name, key)) result = property;
        return result;
    }

    private static bool IsObjectOrArray(JsonElement value) => value.ValueKind is JsonValueKind.Object or JsonValueKind.Array;

    private static JsonElement? ObjectDefault(SchemaFieldInfo? field) => field is { DefaultValue: { } value }
        && SchemaFieldKinds.IsScalar(field.Type) && IsObjectOrArray(value) ? value : null;

    private static bool DefaultsDiffer(JsonElement? before, JsonElement? after) => before is { } saved
        ? after is not { } draft || !JsonElement.DeepEquals(saved, draft) : after is not null;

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
