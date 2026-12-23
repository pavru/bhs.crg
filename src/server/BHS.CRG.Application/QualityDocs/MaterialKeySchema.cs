using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Тип вложенного значения определяется схемой поля, а для развёрнутой ссылки — её штампом.</summary>
public sealed class MaterialKeySchema
{
    internal const int MaxDepth = 8;

    private readonly IReadOnlyDictionary<Guid, IReadOnlySet<string>> references;
    private readonly HashSet<Guid> materials;
    private readonly Dictionary<Guid, Dictionary<string, Guid>> inline;
    private readonly Dictionary<Guid, string[]> untypedComplex;
    private readonly Dictionary<Guid, Dictionary<string, Guid>> contextAliases;
    private readonly Dictionary<Guid, Guid> parents;
    private readonly IReadOnlySet<string> untyped;

    public MaterialKeySchema(IReadOnlyList<DocumentType> types)
    {
        var byId = types.ToDictionary(type => type.Id);
        parents = types.Where(type => type.ParentId is { } parent && byId.ContainsKey(parent))
            .ToDictionary(type => type.Id, type => type.ParentId!.Value);
        var fields = types.ToDictionary(type => type.Id, type => DocumentTypeSchemaReader.EffectiveFields(type.Id, byId));
        references = MaterialIdentity.ReferenceFieldsOf(types);
        materials = types.Where(type => MaterialIdentity.IsMaterial(type, types)).Select(type => type.Id).ToHashSet();
        inline = fields.ToDictionary(pair => pair.Key, pair => pair.Value
            .Where(field => field.Type is "complex" or "array" && field.TypeId is { } target && byId.ContainsKey(target))
            .ToDictionary(field => field.Key, field => field.TypeId!.Value));
        untypedComplex = fields.ToDictionary(pair => pair.Key, pair => pair.Value
            .Where(field => field is { Type: "complex", TypeId: null }).Select(field => field.Key).ToArray());
        contextAliases = fields.ToDictionary(pair => pair.Key, pair => pair.Value
            .GroupBy(field => field.Key, StringComparer.OrdinalIgnoreCase)
            .Where(group => group.Count() == 1 && inline[pair.Key].ContainsKey(group.Key))
            .ToDictionary(group => group.Key, group => inline[pair.Key][group.Key], StringComparer.OrdinalIgnoreCase));
        // Без схемы остаются, например, произвольные строки набора. Берём лишь однозначные поля.
        untyped = materials.SelectMany(id => fields[id]
                .Select(field => (field.Key, ReferenceIdentity: references[id].Contains(field.Key))))
            .GroupBy(field => field.Key).Where(group => group.All(field => field.ReferenceIdentity))
            .Select(group => group.Key).ToHashSet();
    }

    public Guid? TypeOf(JsonElement row, Guid? declared) => ReadType(row, TypeStamper.TypeIdKey) ?? declared;

    // Сохранённое назначение @@inline дополняет отсутствующий тип, пока это назначение существует.
    internal Guid? MappedTypeOf(JsonElement row, string? inlineTypeKey) => inlineTypeKey is not null
        && ReadType(row, inlineTypeKey) is { } mapped ? MappedTypeOf(mapped) : null;

    internal Guid? MappedTypeOf(Guid mapped) => inline.ContainsKey(mapped) ? mapped : null;

    private static Guid? ReadType(JsonElement row, string key) => row.ValueKind == JsonValueKind.Object
        && row.TryGetProperty(key, out var stamp) && stamp.ValueKind == JsonValueKind.String
        && Guid.TryParse(stamp.GetString(), out var id) ? id : null;

    public bool IsMaterial(Guid typeId) => materials.Contains(typeId);

    internal bool HasReferenceFields => references.Values.Any(fields => fields.Count > 0);

    public IReadOnlySet<string>? ReferenceFields(Guid? type) =>
        type is { } id ? references.GetValueOrDefault(id) : untyped;

    internal bool SameReferenceMatching(MaterialKeySchema other) => SameUntypedReferenceFields(other)
        && references.Keys.Union(other.references.Keys).All(id =>
            ReferenceFields(id) is { Count: > 0 } fields
                ? other.ReferenceFields(id) is { } proposed && fields.SetEquals(proposed)
                : other.ReferenceFields(id) is not { Count: > 0 });

    internal bool SameUntypedReferenceFields(MaterialKeySchema other) => untyped.SetEquals(other.untyped);

    public Guid? FieldType(Guid? parentType, string key) => parentType is { } parent
        && inline.TryGetValue(parent, out var fields) && fields.TryGetValue(key, out var id) ? id : null;

    // Контекст допускает прежний регистр имени, если в схеме только одно такое поле.
    // Во вложенном JSON имена всегда сравниваются точно.
    internal Guid? ContextFieldType(Guid documentType, string key) => FieldType(documentType, key)
        ?? (contextAliases.TryGetValue(documentType, out var aliases) && aliases.TryGetValue(key, out var id)
            ? id : null);

    public Guid? ContextFieldType(GenerationContext context, Guid documentType, string key) =>
        context.TabularBindingTypes.GetValueOrDefault(key) ?? ContextFieldType(documentType, key);

    public IEnumerable<KeyValuePair<string, Guid>> InlineFields(Guid type) =>
        inline.TryGetValue(type, out var fields) ? fields : [];

    internal IEnumerable<(string Key, Guid? TypeId)> MaterialRowFields(Guid ownerType)
    {
        foreach (var (key, type) in InlineFields(ownerType)) yield return (key, type);
        // @@ref может заполнить составное поле без typeId на любой глубине. Тип поставит резолвер.
        if (untypedComplex.TryGetValue(ownerType, out var keys))
            foreach (var key in keys) yield return (key, null);
    }

    internal bool IsMaterialRowField(Guid ownerType, string key) =>
        (inline.TryGetValue(ownerType, out var fields) && fields.ContainsKey(key))
        || (untypedComplex.TryGetValue(ownerType, out var keys) && keys.Contains(key, StringComparer.Ordinal));

    internal HashSet<Guid> MaterialContainers(bool requireReferenceFields = false)
    {
        var ids = references.Where(pair => !requireReferenceFields || pair.Value.Count > 0)
            .Select(pair => pair.Key).ToHashSet();
        int previous;
        do
        {
            previous = ids.Count;
            // Привязка набора может материализовать подтип в поле, объявленное его базовым типом.
            foreach (var type in ids.ToArray())
                if (parents.TryGetValue(type, out var parent)) ids.Add(parent);
            foreach (var (type, fields) in inline)
                if (fields.Values.Any(ids.Contains)) ids.Add(type);
        } while (ids.Count != previous);
        return ids;
    }

    internal HashSet<Guid> MaterialTypesWithBases() => references.Keys.ToHashSet();

    internal static HashSet<Guid> IncludeBaseTypes(IEnumerable<Guid> typeIds, IReadOnlyDictionary<Guid, Guid> parents)
    {
        var ids = typeIds.ToHashSet();
        foreach (var type in typeIds)
            for (var current = type; parents.TryGetValue(current, out var parent) && ids.Add(parent); current = parent) { }
        return ids;
    }

    internal bool HasChangedMaterialPaths(MaterialKeySchema other, IReadOnlySet<Guid> containers,
        IReadOnlySet<Guid> nextContainers) => !containers.SetEquals(nextContainers)
        || containers.Any(type => !InlineFields(type).Where(field => containers.Contains(field.Value)).ToHashSet()
            .SetEquals(other.InlineFields(type).Where(field => containers.Contains(field.Value))));

    // У обычных составных типов тоже меняется ключ: назначение типа может отключить вывод
    // ссылочных компонентов, который применяется в строке без типа.
    internal bool HasChangedUntypedPaths(MaterialKeySchema other) => (untyped.Count > 0 || other.untyped.Count > 0)
        && (inline.Count != other.inline.Count || inline.Any(pair => !other.inline.TryGetValue(pair.Key, out var fields)
            || pair.Value.Count != fields.Count || pair.Value.Any(field => fields.GetValueOrDefault(field.Key) != field.Value)));
}
