using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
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

/// <summary>Зависимости сертификатов от сохранённой настройки привязки, без чтения строк источника.</summary>
internal static class MaterialBindingDependencies
{
    public static async Task<HashSet<Guid>> ChangedDocumentSetsAsync(Guid changedType,
        IReadOnlyList<DocumentType> before, IReadOnlyList<DocumentType> after,
        IReadOnlyList<string> identityFields, string? qualityField, MaterialKeySchema oldSchema, MaterialKeySchema nextSchema,
        bool referenceMatchingChanged,
        IEffectiveDataSetBindingReader bindingReader, IRepository<DataSetSource> sourceRepo, IRepository<PrimitiveType> primitiveRepo,
        IRepository<DomainObject> objectRepo, IDocumentReferenceSourceReader documentReader, IScopeSubtree subtree, CancellationToken ct)
    {
        var oldTypes = before.ToDictionary(type => type.Id);
        var newTypes = after.ToDictionary(type => type.Id);
        var lookupTypes = new HashSet<Guid>();
        var targetFields = new Dictionary<Guid, HashSet<string>>();
        var defaultsByType = new Dictionary<Guid, HashSet<string>>();
        var oldFieldsByType = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
        var newFieldsByType = new Dictionary<Guid, Dictionary<string, SchemaFieldInfo>>();
        var keys = identityFields.ToHashSet();
        var coercionChanged = false;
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
            var oldFields = FieldsOf(type.Id, oldTypes, oldFieldsByType);
            var newFields = FieldsOf(type.Id, newTypes, newFieldsByType);
            var changedFields = oldFields.Keys.Union(newFields.Keys).Where(key => ShapeOf(oldFields.GetValueOrDefault(key))
                != ShapeOf(newFields.GetValueOrDefault(key))).ToHashSet();
            // Даже неключевая ячейка может определить, запишется ли весь скалярный @@inline.
            coercionChanged |= changedFields.Count > 0;
            var defaults = identityFields.Where(key => DefaultKeyValue(oldFields.GetValueOrDefault(key))
                != DefaultKeyValue(newFields.GetValueOrDefault(key))).ToHashSet();
            if (qualityField is not null && HasQualityDefault(oldFields.GetValueOrDefault(qualityField))
                != HasQualityDefault(newFields.GetValueOrDefault(qualityField)))
                defaults.Add(qualityField);
            if (defaults.Count > 0) defaultsByType.Add(type.Id, defaults);

            if (type.Kind == DocumentTypeKind.Document && changedFields.Count > 0)
                targetFields.Add(type.Id, changedFields);
        }
        var anyOwner = referenceMatchingChanged || lookupTypes.Count > 0 || coercionChanged || defaultsByType.Count > 0;
        if (!anyOwner && targetFields.Count == 0) return [];

        var bindings = await bindingReader.ReadAsync(ct);
        if (bindings.Count == 0) return [];
        var ownerIds = bindings.Select(binding => binding.OwnerId).Distinct().ToArray();
        var documentTypes = before.Where(type => type.Kind == DocumentTypeKind.Document
            && (anyOwner || targetFields.ContainsKey(type.Id))).Select(type => type.Id).ToArray();
        var documents = await objectRepo.FindAsync(row => ownerIds.Contains(row.Id) && row.ScopeLevel == CatalogScope.Set
            && row.ScopeId != null && documentTypes.Contains(row.CompositeTypeId), ct);
        var owners = documents.ToDictionary(row => row.Id);
        var documentBindings = bindings.Where(binding => owners.ContainsKey(binding.OwnerId)).ToArray();
        if (documentBindings.Length == 0) return [];
        var sourceIds = documentBindings.Select(binding => binding.SourceId).Distinct().ToArray();
        var sources = await sourceRepo.FindAsync(source => sourceIds.Contains(source.Id), ct);
        var bySource = sources.ToDictionary(source => source.Id);
        var mappings = documentBindings.ToDictionary(binding => binding.Id,
            binding => ReadMapping(binding, bySource.GetValueOrDefault(binding.SourceId)));
        var orderedByOwner = documentBindings.ToLookup(binding => binding.OwnerId);
        var scalarOwnerIds = documentBindings.Where(binding => binding.TargetFieldKey is null
            && mappings[binding.Id] is { } mapping
            && (targetFields.GetValueOrDefault(owners[binding.OwnerId].CompositeTypeId)?.Overlaps(mapping.Pairs.Keys) == true
                || coercionChanged && mapping.Pairs.Values.Any(token => DataSetMappingValue.ParseInline(token) is not null)))
            .Select(binding => binding.OwnerId).Distinct().ToArray();
        var scalarDocuments = scalarOwnerIds.Length == 0 ? new Dictionary<Guid, DomainObject>()
            : (await documentReader.ReadDocumentReferenceSourcesAsync(scalarOwnerIds, ct)).ToDictionary(row => row.Id);
        var profileSets = coercionChanged && scalarOwnerIds.Any(id => orderedByOwner[id].Any(binding =>
                binding.TargetFieldKey is null && mappings[binding.Id]?.Pairs.Keys.Contains(
                    LevelProfiles.ContextKey, StringComparer.OrdinalIgnoreCase) == true))
            ? await ReadProfileSetsAsync(before, objectRepo, subtree, ct) : [];
        IReadOnlyDictionary<Guid, PrimitiveType> primitives = coercionChanged
            ? (await primitiveRepo.GetAllAsync(ct)).ToDictionary(type => type.Id) : new Dictionary<Guid, PrimitiveType>();
        return documentBindings.Where(CanAffectBinding)
            .Select(binding => owners[binding.OwnerId].ScopeId!.Value).ToHashSet();

        bool CanAffectBinding(DataSetBinding binding)
        {
            var ownerType = owners[binding.OwnerId].CompositeTypeId;
            var changedTargets = targetFields.GetValueOrDefault(ownerType);
            if (binding.TargetFieldKey is { } target && changedTargets?.Contains(target) == true) return true;
            var oldFields = FieldsOf(ownerType, oldTypes, oldFieldsByType);
            var targetField = binding.TargetFieldKey is { } key ? oldFields.GetValueOrDefault(key) : null;
            if (binding.TargetFieldKey is not null && targetField is null) return false;
            if (mappings[binding.Id] is not { } config) return false;
            var mapping = config.Pairs;
            if (lookupTypes.Count > 0 && mapping.Values.Any(UsesChangedLookup)) return true;
            if (targetField is null)
                return ScalarMappingChanged(binding, ownerType, mapping, changedTargets, oldFields);

            // Тип строки задаёт источник при материализации и поле при собственном маппинге.
            var rowType = config.MaterializeType ?? targetField.TypeId;
            return coercionChanged && UsesChangedConversion(mapping, rowType, rowType)
                || referenceMatchingChanged && UsesChangedReferenceField(mapping, rowType, rowType)
                || rowType is { } id && defaultsByType.TryGetValue(id, out var defaults)
                    && defaults.Any(field => !mapping.ContainsKey(field)) && !config.Discriminated;
        }

        bool ScalarMappingChanged(DataSetBinding binding, Guid ownerType, IReadOnlyDictionary<string, string> mapping,
            IReadOnlySet<string>? changedTargets, IReadOnlyDictionary<string, SchemaFieldInfo> oldFields)
        {
            var nextFields = FieldsOf(ownerType, newTypes, newFieldsByType);
            foreach (var (key, token) in mapping)
            {
                if (string.IsNullOrEmpty(token)) continue;
                var old = oldFields.GetValueOrDefault(key);
                var next = nextFields.GetValueOrDefault(key);
                if (changedTargets?.Contains(key) == true && ScalarWriteChanged(binding, key, token, old, next))
                    return true;
                // Скаляр сам по себе не становится компонентом ключа строки. Встроенный объект
                // проверяем по его типу и учитываем прежнее значение в том же поле документа.
                if (old is null || next is null || DataSetMappingValue.ParseInline(token) is not { } inline) continue;
                if (referenceMatchingChanged && UsesChangedReferenceField(inline.Fields,
                        oldSchema.ContextFieldType(ownerType, key), nextSchema.ContextFieldType(ownerType, key))
                    || coercionChanged && (UsesChangedConversion(inline.Fields, old.TypeId, next.TypeId, depth: 1)
                        || HasEarlierValue(binding, key)
                        && UsesChangedConversion(inline.Fields, old.TypeId, next.TypeId, depth: 1, identityOnly: false)))
                    return true;
            }
            return false;
        }

        bool ScalarWriteChanged(DataSetBinding binding, string key, string token, SchemaFieldInfo? old, SchemaFieldInfo? next)
        {
            // Появление и исчезновение поля управляет записью всего значения. Смена составного
            // назначения может изменить схему уже подставленного объекта.
            if (old is null || next is null || !SchemaFieldKinds.IsScalar(old.Type) || !SchemaFieldKinds.IsScalar(next.Type))
                return true;
            if (DataSetColumnCoercion.ModeOf(old, primitives) == DataSetColumnCoercion.ModeOf(next, primitives)
                || DataSetMappingValue.ParseRef(token) is not null || DataSetMappingValue.ParseInline(token) is not null
                || DataSetMappingValue.ParseFile(token) is not null) return false;

            return HasEarlierValue(binding, key);
        }

        bool HasEarlierValue(DataSetBinding binding, string key)
        {
            // Пропуск привязанного значения оставляет в контексте прежние реквизиты или источник.
            var owner = scalarDocuments.GetValueOrDefault(binding.OwnerId) ?? owners[binding.OwnerId];
            return string.Equals(key, LevelProfiles.ContextKey, StringComparison.OrdinalIgnoreCase)
                    && profileSets.Contains(owner.ScopeId!.Value)
                || BaseRefReader.GetBaseRefId(owner.Data.RootElement) is not null
                || HasObjectAt(owner.Data.RootElement, key) || HasObjectAt(owner.Facet?.PluginData.RootElement ?? default, key)
                || HasEarlierMappedObject(binding, key, owner.CompositeTypeId)
                || orderedByOwner[binding.OwnerId].TakeWhile(prior => prior.Id != binding.Id).Any(prior =>
                    string.Equals(prior.TargetFieldKey, key, StringComparison.OrdinalIgnoreCase)
                    || prior.TargetFieldKey is null && mappings[prior.Id]?.Pairs.Any(pair => !string.IsNullOrEmpty(pair.Value)
                        && string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)) == true);
        }

        bool HasEarlierMappedObject(DataSetBinding binding, string key, Guid ownerType)
        {
            if (mappings[binding.Id] is not { Discriminated: false } mapping) return false;
            // Схема проверяет написание ключа, а итоговый контекст принимает его без учёта регистра.
            var fields = FieldsOf(ownerType, oldTypes, oldFieldsByType);
            return mapping.Pairs.TakeWhile(pair => pair.Key != key).Any(pair =>
                string.Equals(pair.Key, key, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(pair.Value) && fields.TryGetValue(pair.Key, out var field)
                && (DataSetMappingValue.ParseInline(pair.Value) is not null || DataSetMappingValue.ParseRef(pair.Value) is not null
                    || DataSetMappingValue.ParseFile(pair.Value) is not null
                    || DataSetColumnCoercion.ModeOf(field, primitives) == DataSetColumnMode.DocumentReference));
        }

        bool UsesChangedLookup(string token) => DataSetMappingValue.ParseRef(token) is { IsIdentity: true } lookup
            && lookupTypes.Contains(lookup.TypeId)
            || DataSetMappingValue.ParseInline(token) is { } inline && inline.Fields.Values.Any(UsesChangedLookup);

        bool UsesChangedReferenceField(IReadOnlyDictionary<string, string> mapping, Guid? oldType, Guid? newType)
        {
            var oldReferences = oldSchema.ReferenceFields(oldType);
            var newReferences = nextSchema.ReferenceFields(newType);
            return mapping.Any(pair => !string.IsNullOrEmpty(pair.Value)
                && ((oldReferences?.Contains(pair.Key) == true) != (newReferences?.Contains(pair.Key) == true)
                    || DataSetMappingValue.ParseInline(pair.Value) is { } inline && UsesChangedReferenceField(inline.Fields,
                        oldSchema.FieldType(oldType, pair.Key), nextSchema.FieldType(newType, pair.Key))));
        }

        bool UsesChangedConversion(IReadOnlyDictionary<string, string> mapping, Guid? oldType, Guid? newType,
            int depth = 0, bool identityOnly = true)
        {
            if (depth >= DataSetColumnCoercion.MaxInlineDepth) return false;
            var oldFields = FieldsOf(oldType, oldTypes, oldFieldsByType);
            var newFields = FieldsOf(newType, newTypes, newFieldsByType);
            if (oldFields.Count == 0 && newFields.Count == 0) return false;
            foreach (var (key, token) in mapping)
            {
                if (string.IsNullOrEmpty(token)) continue;
                var oldField = oldFields.GetValueOrDefault(key);
                var newField = newFields.GetValueOrDefault(key);
                // Заполненный объект сертификата подавляет автоподстановку даже при прежнем ключе.
                var onlyKeyFields = identityOnly && key != qualityField;
                // Как при приведении значения: тип вложенного объекта задаёт поле, а не токен @@inline.
                if (DataSetMappingValue.ParseInline(token) is { } inline)
                {
                    if (UsesChangedConversion(inline.Fields, oldField?.TypeId, newField?.TypeId, depth + 1, onlyKeyFields))
                        return true;
                }
                else if ((!onlyKeyFields || keys.Contains(key))
                    && DataSetColumnCoercion.ModeOf(oldField, primitives) != DataSetColumnCoercion.ModeOf(newField, primitives)
                    && DataSetMappingValue.ParseRef(token) is null && DataSetMappingValue.ParseFile(token) is null)
                    return true;
            }
            return false;
        }
    }

    private sealed record Mapping(Dictionary<string, string> Pairs, Guid? MaterializeType, bool Discriminated);

    private static async Task<HashSet<Guid>> ReadProfileSetsAsync(IReadOnlyList<DocumentType> types,
        IRepository<DomainObject> objectRepo, IScopeSubtree subtree, CancellationToken ct)
    {
        var definitions = LevelProfiles.ResolveTypes(types).Where(profile => profile.TypeId.HasValue)
            .ToDictionary(profile => profile.Level, profile => profile.TypeId!.Value);
        if (definitions.Count == 0) return [];
        var typeIds = definitions.Values.Distinct().ToArray();
        var profiles = await objectRepo.FindAsync(row => row.ScopeId != null && typeIds.Contains(row.CompositeTypeId), ct);
        var sets = new HashSet<Guid>();
        foreach (var (level, id) in profiles
            .Where(row => definitions.GetValueOrDefault(row.ScopeLevel) == row.CompositeTypeId)
            .Select(row => (row.ScopeLevel, row.ScopeId!.Value)).Distinct())
            sets.UnionWith(await subtree.SetIdsUnderAsync(level, id, ct));
        return sets;
    }

    private static Mapping? ReadMapping(DataSetBinding binding, DataSetSource? source)
    {
        var fromSource = DataSetMappingValue.UsesSourceMapping(binding.Mapping, source?.MaterializeTypeId);
        if (fromSource && !string.IsNullOrWhiteSpace(source?.MaterializeByIdColumn)) return null;
        var json = fromSource ? source?.MaterializeMapping ?? "{}" : binding.Mapping;
        try
        {
            var pairs = JsonSerializer.Deserialize<Dictionary<string, string>>(json) ?? [];
            var discriminator = fromSource ? MaterializeDiscriminatorConfig.Parse(source?.MaterializeDiscriminator) : null;
            if (discriminator is not null)
                pairs = pairs.Where(pair => discriminator.Rules.GetValueOrDefault(pair.Key) is { Count: > 0 }).ToDictionary();
            return new(pairs, fromSource ? source?.MaterializeTypeId : null, discriminator is not null);
        }
        catch (JsonException)
        {
            return null;
        }
    }

    private static bool HasObjectAt(JsonElement data, string key) => data.ValueKind == JsonValueKind.Object
        && data.EnumerateObject().Any(property => string.Equals(property.Name, key, StringComparison.OrdinalIgnoreCase)
            && property.Value.ValueKind is JsonValueKind.Object or JsonValueKind.Array);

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
