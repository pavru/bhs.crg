using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Строка для подбора и редактирования связки с тем же ключом, что получает генератор.</summary>
public sealed record QualityMaterialRow(string Key, string? LegacyKey, string Label, IReadOnlyList<string> IdValues)
{
    public static IReadOnlyList<QualityMaterialRow> Collect(GenerationContext context, Guid documentTypeId,
        IReadOnlyList<DocumentType> allTypes, IReadOnlyDictionary<Guid, QualityReferenceInfo>? references = null)
    {
        var fields = MaterialIdentity.KeysOf(allTypes);
        var schema = new MaterialKeySchema(allTypes);
        var materialTypes = schema.MaterialTypesWithBases();
        var unitTypes = CoreDirectories.KnownUnitTypes(allTypes);
        var byId = allTypes.ToDictionary(type => type.Id);
        var unitFields = allTypes.Where(type => materialTypes.Contains(type.Id)).ToDictionary(type => type.Id, type =>
            DocumentTypeSchemaReader.EffectiveFields(type.Id, byId)
                .Where(field => field.TypeId is not null && CoreDirectories.IsUnitFieldName(field.Title))
                .Select(field => field.Key)
                .Append(CoreDirectories.TaggedKey(type, allTypes, FunctionalTag.NomenclatureUnit))
                .OfType<string>().ToHashSet());
        var target = MaterialIdentity.QualityDocFieldOf(allTypes);
        var unique = new Dictionary<string, QualityMaterialRow>(StringComparer.Ordinal);
        foreach (var (key, type) in schema.InlineFields(documentTypeId))
            if (!context.TabularBindingTypes.ContainsKey(key)) CollectField(key, type, tabular: false);
        foreach (var key in context.TabularBindingTypes.Keys)
            CollectField(key, schema.ContextFieldType(context, documentTypeId, key), tabular: true);
        return [.. unique.Values];

        void CollectField(string key, Guid? type, bool tabular)
        {
            if (context.Data.TryGetValue(key, out var value) && value is JsonElement json)
                Walk(json, type, tabular, 0);
        }

        void Walk(JsonElement value, Guid? declared, bool tabular, int depth)
        {
            if (depth >= MaterialKeySchema.MaxDepth) return;
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in value.EnumerateArray()) Walk(row, declared, tabular, depth + 1);
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("$ref", out _)) return;
            var type = schema.TypeOf(value, declared);
            if (tabular || type is { } id && materialTypes.Contains(id))
            {
                var referenceFields = schema.ReferenceFields(type);
                var keys = MaterialIdentity.MatchKeysOf(value, fields, referenceFields, context.QualityReferenceKey);
                if (!IdentityKey.IsEmpty(keys.Current) && !unique.ContainsKey(keys.Current))
                {
                    var label = new List<string>();
                    var idValues = new List<string>();
                    foreach (var key in fields)
                    {
                        if (!value.TryGetProperty(key, out var component)) continue;
                        var reference = referenceFields?.Contains(key) == true
                            ? MaterialIdentity.ReferenceOf(component, context.QualityReferenceKey) : null;
                        if (reference is null && component.ValueKind != JsonValueKind.String) continue;
                        var record = reference is { } entry ? references?.GetValueOrDefault(entry) : null;
                        var text = DisplayComponent(component, record?.DisplayName);
                        if (text is null && reference is null) continue;
                        label.Add(text ?? reference!.Value.ToString());
                        var unit = type is { } owner && unitFields.GetValueOrDefault(owner)?.Contains(key) == true
                            || reference is not null && CoreDirectories.IsUnitFieldName(key)
                            || IsUnitType(record?.TypeId) || IsUnitType(schema.FieldType(type, key));
                        if (text is not null && !unit) idValues.Add(text);
                    }
                    unique.Add(keys.Current, new(keys.Current, keys.Legacy == keys.Current || IdentityKey.IsEmpty(keys.Legacy)
                        ? null : keys.Legacy, string.Join(" · ", label), idValues));
                }
            }
            if (type is not { } known) return;
            foreach (var (key, child) in schema.InlineFields(known))
                if (key != target && value.TryGetProperty(key, out var nested)) Walk(nested, child, tabular: false, depth + 1);
        }

        bool IsUnitType(Guid? type) => type is { } id && unitTypes.Contains(id);
    }

    private static string? DisplayComponent(JsonElement value, string? referenceName)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Replace("🔗", " ", StringComparison.Ordinal).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        if (value.ValueKind == JsonValueKind.Object && value.TryGetProperty("Наименование", out var name)
            && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())) return name.GetString();
        return string.IsNullOrWhiteSpace(referenceName) ? null : referenceName;
    }
}
