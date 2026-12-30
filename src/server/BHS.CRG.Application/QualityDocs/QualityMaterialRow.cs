using System.Text.Json;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Строка для подбора и редактирования связки с тем же ключом, что получает генератор.</summary>
public sealed record QualityMaterialRow(string Key, string? LegacyKey, string Label, IReadOnlyList<string> IdValues)
{
    public Guid? MaterialTypeId { get; init; }
    /// <summary>Тип строки, включая базовый тип материала, подтверждает применимость вкладки.</summary>
    public bool IsMaterialFamily { get; init; }

    internal static IReadOnlyList<QualityMaterialRow> Collect(GenerationContext context, Guid documentTypeId,
        IReadOnlyList<DocumentType> allTypes, MaterialKeySchema schema,
        IReadOnlyDictionary<Guid, QualityReferenceInfo>? references)
    {
        var fields = MaterialIdentity.KeysOf(allTypes);
        var materialTypes = schema.MaterialTypesWithBases();
        var evidence = new QualityMaterialEvidence(schema, allTypes, references);
        var target = MaterialIdentity.QualityDocFieldOf(allTypes);
        var inlineTypeKey = context.QualityReferenceKey is { } marker ? RefProvenance.InlineTypeKey(marker) : null;
        var unique = new Dictionary<string, QualityMaterialRow>(StringComparer.Ordinal);
        foreach (var (key, type) in schema.MaterialRowFields(documentTypeId))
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
            var schemaType = schema.TypeOf(value, declared);
            var type = schemaType ?? schema.MappedTypeOf(value, inlineTypeKey);
            var isMaterialFamily = type is { } id && materialTypes.Contains(id);
            if ((tabular || isMaterialFamily) && fields.Length != 0)
            {
                var referenceFields = schema.ReferenceFields(type);
                var keys = MaterialIdentity.MatchKeysOf(value, fields, referenceFields, context.QualityReferenceKey);
                if (unique.TryGetValue(keys.Current, out var previous))
                {
                    if (previous.MaterialTypeId != type || previous.IsMaterialFamily != isMaterialFamily)
                        unique[keys.Current] = previous with
                        {
                            MaterialTypeId = previous.MaterialTypeId == type ? type : null,
                            IsMaterialFamily = previous.IsMaterialFamily || isMaterialFamily,
                        };
                }
                else if (!IdentityKey.IsEmpty(keys.Current))
                {
                    var label = new List<string>();
                    var idValues = new List<string>();
                    foreach (var key in fields)
                    {
                        if (!value.TryGetProperty(key, out var component)) continue;
                        var reference = referenceFields?.Contains(key) == true
                            ? MaterialIdentity.ReferenceOf(component, context.QualityReferenceKey) : null;
                        var (display, searchText) = evidence.Read(component, key, type, reference);
                        if (display is not null) label.Add(display);
                        if (searchText is not null) idValues.Add(searchText);
                    }
                    unique.Add(keys.Current, new(keys.Current, keys.Legacy == keys.Current || IdentityKey.IsEmpty(keys.Legacy)
                        ? null : keys.Legacy, string.Join(" · ", label), idValues)
                    {
                        MaterialTypeId = type,
                        IsMaterialFamily = isMaterialFamily,
                    });
                }
            }
            if (schemaType is { } known)
            {
                foreach (var (key, child) in schema.MaterialRowFields(known))
                    if (key != target && value.TryGetProperty(key, out var nested)) Walk(nested, child, tabular: false, depth + 1);
                if (inlineTypeKey is null || !value.TryGetProperty(inlineTypeKey, out _)) return;
            }

            // Сохранённый @@inline заполняет и удалённые из схемы поля. Генератор продолжает читать их.
            foreach (var property in value.EnumerateObject())
                if (property.Name != target && (schemaType is null || !schema.IsMaterialRowField(schemaType.Value, property.Name)))
                    Walk(property.Value, schema.FieldType(type, property.Name), tabular: false, depth + 1);
        }
    }
}
