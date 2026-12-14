using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Строка для подбора и редактирования связки с тем же ключом, что получает генератор.</summary>
public sealed record QualityMaterialRow(string Key, string? LegacyKey, string Label, IReadOnlyList<string> IdValues)
{
    public static IReadOnlyList<QualityMaterialRow> Collect(GenerationContext context, Guid documentTypeId,
        IReadOnlyList<DocumentType> allTypes)
    {
        var fields = MaterialIdentity.KeysOf(allTypes);
        var schema = new MaterialKeySchema(allTypes);
        var materialTypes = schema.MaterialTypesWithBases();
        var target = MaterialIdentity.QualityDocFieldOf(allTypes);
        var unique = new Dictionary<string, QualityMaterialRow>(StringComparer.Ordinal);
        foreach (var (key, type) in schema.InlineFields(documentTypeId))
            if (context.Data.TryGetValue(key, out var value) && value is JsonElement json)
                Walk(json, type, 0);
        return [.. unique.Values];

        void Walk(JsonElement value, Guid? declared, int depth)
        {
            if (depth >= MaterialKeySchema.MaxDepth) return;
            if (value.ValueKind == JsonValueKind.Array)
            {
                foreach (var row in value.EnumerateArray()) Walk(row, declared, depth + 1);
                return;
            }
            if (value.ValueKind != JsonValueKind.Object || value.TryGetProperty("$ref", out _)) return;
            var type = schema.TypeOf(value, declared);
            if (type is not { } id) return;
            if (materialTypes.Contains(id))
            {
                var referenceFields = schema.ReferenceFields(id);
                var keys = MaterialIdentity.MatchKeysOf(value, fields, referenceFields, context.QualityReferenceKey);
                if (!IdentityKey.IsEmpty(keys.Current) && !unique.ContainsKey(keys.Current))
                {
                    var values = fields.Select(key => LabelComponent(value, key, referenceFields, context.QualityReferenceKey))
                        .OfType<string>().ToArray();
                    unique.Add(keys.Current, new(keys.Current, keys.Legacy == keys.Current || IdentityKey.IsEmpty(keys.Legacy)
                        ? null : keys.Legacy, string.Join(" · ", values), values));
                }
            }
            foreach (var (key, child) in schema.InlineFields(id))
                if (key != target && value.TryGetProperty(key, out var nested)) Walk(nested, child, depth + 1);
        }
    }

    private static string? LabelComponent(JsonElement row, string key, IReadOnlySet<string>? referenceFields, string? marker)
    {
        if (!row.TryGetProperty(key, out var value)) return null;
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Replace("🔗", " ", StringComparison.Ordinal).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        if (referenceFields?.Contains(key) != true || MaterialIdentity.ReferenceOf(value, marker) is not { } id) return null;
        return value.TryGetProperty("Наименование", out var name) && name.ValueKind == JsonValueKind.String
            && !string.IsNullOrWhiteSpace(name.GetString()) ? name.GetString() : id.ToString();
    }
}
