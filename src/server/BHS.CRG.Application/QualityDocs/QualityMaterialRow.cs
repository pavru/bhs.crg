using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Строка для подбора и редактирования связки с тем же ключом, что получает генератор.</summary>
public sealed record QualityMaterialRow(string Key, string? LegacyKey, string Label, IReadOnlyList<string> IdValues)
{
    public static IReadOnlyList<QualityMaterialRow> Collect(GenerationContext context, Guid documentTypeId,
        IReadOnlyList<DocumentType> allTypes, IReadOnlyDictionary<Guid, string>? referenceNames = null)
    {
        var fields = MaterialIdentity.KeysOf(allTypes);
        var schema = new MaterialKeySchema(allTypes);
        var materialTypes = schema.MaterialTypesWithBases();
        var target = MaterialIdentity.QualityDocFieldOf(allTypes);
        var unique = new Dictionary<string, QualityMaterialRow>(StringComparer.Ordinal);
        foreach (var (key, type) in schema.InlineFields(documentTypeId))
            if (!context.TabularBindingTypes.ContainsKey(key)) CollectField(key, type, tabular: false);
        foreach (var (key, rowType) in context.TabularBindingTypes)
            CollectField(key, rowType ?? schema.FieldType(documentTypeId, key), tabular: true);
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
                    var values = fields.Select(key => LabelComponent(value, key, referenceFields, context.QualityReferenceKey, referenceNames))
                        .OfType<string>().ToArray();
                    unique.Add(keys.Current, new(keys.Current, keys.Legacy == keys.Current || IdentityKey.IsEmpty(keys.Legacy)
                        ? null : keys.Legacy, string.Join(" · ", values), values));
                }
            }
            if (type is not { } known) return;
            foreach (var (key, child) in schema.InlineFields(known))
                if (key != target && value.TryGetProperty(key, out var nested)) Walk(nested, child, tabular: false, depth + 1);
        }
    }

    private static string? LabelComponent(JsonElement row, string key, IReadOnlySet<string>? referenceFields, string? marker,
        IReadOnlyDictionary<Guid, string>? referenceNames)
    {
        if (!row.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Replace("🔗", " ", StringComparison.Ordinal).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        if (referenceFields?.Contains(key) != true || MaterialIdentity.ReferenceOf(value, marker) is not { } id) return null;
        return value.TryGetProperty("Наименование", out var name) && name.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : referenceNames?.GetValueOrDefault(id) ?? id.ToString();
    }
}
