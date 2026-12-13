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
    private readonly Dictionary<Guid, Dictionary<string, Guid>> inline;
    private readonly IReadOnlySet<string> untyped;

    public MaterialKeySchema(IReadOnlyList<DocumentType> types)
    {
        var byId = types.ToDictionary(type => type.Id);
        var fields = types.ToDictionary(type => type.Id, type => DocumentTypeSchemaReader.EffectiveFields(type.Id, byId));
        references = MaterialIdentity.ReferenceFieldsOf(types);
        inline = fields.ToDictionary(pair => pair.Key, pair => pair.Value
            .Where(field => field.Type is "complex" or "array" && field.TypeId is { } target && byId.ContainsKey(target))
            .ToDictionary(field => field.Key, field => field.TypeId!.Value));
        // Без схемы остаются, например, произвольные строки набора. Берём лишь однозначные поля.
        untyped = references.Keys.SelectMany(id => fields[id]
                .Select(field => (field.Key, ReferenceIdentity: references[id].Contains(field.Key))))
            .GroupBy(field => field.Key).Where(group => group.All(field => field.ReferenceIdentity))
            .Select(group => group.Key).ToHashSet();
    }

    public Guid? TypeOf(JsonElement row, Guid? declared) =>
        row.ValueKind == JsonValueKind.Object && row.TryGetProperty(TypeStamper.TypeIdKey, out var stamp)
        && stamp.ValueKind == JsonValueKind.String && stamp.TryGetGuid(out var id) ? id : declared;

    public bool IsMaterial(Guid typeId) => references.ContainsKey(typeId);

    public IReadOnlySet<string>? ReferenceFields(Guid? type) =>
        type is { } id ? references.GetValueOrDefault(id) : untyped;

    public Guid? FieldType(Guid? parentType, string key) => parentType is { } parent
        && inline.TryGetValue(parent, out var fields) && fields.TryGetValue(key, out var id) ? id : null;

    public IEnumerable<KeyValuePair<string, Guid>> InlineFields(Guid type) =>
        inline.TryGetValue(type, out var fields) ? fields : [];

    internal HashSet<Guid> MaterialContainers()
    {
        var ids = references.Keys.ToHashSet();
        int previous;
        do
        {
            previous = ids.Count;
            foreach (var (type, fields) in inline)
                if (fields.Values.Any(ids.Contains)) ids.Add(type);
        } while (ids.Count != previous);
        return ids;
    }

    internal bool SameMaterialPaths(MaterialKeySchema other, IReadOnlySet<Guid> containers) =>
        containers.All(type => InlineFields(type).Where(field => containers.Contains(field.Value)).ToHashSet()
            .SetEquals(other.InlineFields(type).Where(field => containers.Contains(field.Value))));
}
