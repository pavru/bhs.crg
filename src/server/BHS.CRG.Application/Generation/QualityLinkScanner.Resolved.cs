using System.Text.Json;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Schema;

namespace BHS.CRG.Application.Generation;

/// <summary>Снимки узлов до раскрытия ссылок и после него, пока доступны временные метки.</summary>
internal sealed record QualityAuditSources(
    IReadOnlyDictionary<string, object?> BeforeResolution,
    IReadOnlyDictionary<string, object?> WithProvenance,
    string? ReferenceMarker);

public static partial class QualityLinkScanner
{
    /// <summary>Сверяет собственные материалы документа после точного подбора и вычисления полей.</summary>
    internal static void ScanResolved(
        GenerationContext context, Guid documentTypeId, SchemaCatalog schemas, QualityAuditSources sources,
        IReadOnlyDictionary<Guid, QualityReferenceInfo>? references, List<ResolutionDiagnostic> diagnostics)
    {
        var identityFields = MaterialIdentity.KeysOf(schemas.AllTypes);
        var targetField = MaterialIdentity.QualityDocFieldOf(schemas.AllTypes);
        if (identityFields.Length == 0 || targetField is null) return;

        var schema = new MaterialKeySchema(schemas.AllTypes);
        var evidence = new QualityMaterialEvidence(schema, schemas.AllTypes, references);
        var inlineMarker = sources.ReferenceMarker is { } marker ? RefProvenance.InlineTypeKey(marker) : null;
        var documentSource = sources.ReferenceMarker is { } referenceMarker ? RefProvenance.DocumentSourceKey(referenceMarker) : null;
        var inlineFields = DocumentTypeSchemaReader.EffectiveFields(documentTypeId, schemas.DocumentTypes)
            .Where(field => field.Type is "complex" or "array")
            .Select(field => field.Key).ToHashSet(context.FieldKeyComparer);

        foreach (var (key, data) in context.Data)
            if (data is JsonElement value && inlineFields.Contains(key))
                Walk(value, ReadRoot(sources.BeforeResolution, key), ReadRoot(sources.WithProvenance, key),
                    key, schema.ContextFieldType(context, documentTypeId, key), 0);

        void Walk(JsonElement value, JsonElement unresolved, JsonElement marked, string path, Guid? declared, int depth)
        {
            if (depth >= MaterialKeySchema.MaxDepth || IsReference(unresolved)) return;
            if (value.ValueKind == JsonValueKind.Array)
            {
                var previous = unresolved.ValueKind == JsonValueKind.Array ? unresolved.EnumerateArray() : default;
                var provenance = marked.ValueKind == JsonValueKind.Array ? marked.EnumerateArray() : default;
                var index = 0;
                foreach (var item in value.EnumerateArray())
                    Walk(item, Next(unresolved, ref previous), Next(marked, ref provenance), $"{path}[{index++}]", declared, depth + 1);
                return;
            }

            if (value.ValueKind != JsonValueKind.Object || IsReference(value)
                || HasProperty(marked, documentSource)
                || MaterialIdentity.ReferenceOf(marked, sources.ReferenceMarker) is not null) return;
            var schemaType = schema.TypeOf(value, declared);
            var mapped = schema.MappedTypeOf(marked, inlineMarker);
            var type = schemaType ?? mapped;
            // Обёртка может сама быть материалом и содержать вложенные строки.
            if (type is { } materialType && schema.IsMaterial(materialType))
                CheckMaterial(value, marked, path, materialType);

            if (schemaType is { } known)
            {
                foreach (var (key, childType) in schema.MaterialRowFields(known))
                    if (key != targetField && value.TryGetProperty(key, out var child))
                        Walk(child, ReadProperty(unresolved, key), ReadProperty(marked, key),
                            $"{path}.{key}", childType, depth + 1);
                if (!HasProperty(marked, inlineMarker)) return;
            }

            // В нетипизированной строке CSV и полях прежней схемы тип может задать дочерний @@inline.
            foreach (var property in value.EnumerateObject())
                if (property.Name != targetField && (schemaType is null || !schema.IsMaterialRowField(schemaType.Value, property.Name)))
                    Walk(property.Value, ReadProperty(unresolved, property.Name), ReadProperty(marked, property.Name),
                        $"{path}.{property.Name}", schema.FieldType(type, property.Name), depth + 1);
        }

        void CheckMaterial(JsonElement item, JsonElement marked, string path, Guid type)
        {
            var referenceFields = schema.ReferenceFields(type);
            var identity = MaterialIdentity.KeyOf(item, identityFields, referenceFields, ReferenceAt);
            if (IdentityKey.IsEmpty(identity)) return;
            if (!MaterialIdentity.HasQualityDoc(item, targetField))
            {
                ReportMissing(path, targetField, identity, diagnostics);
                return;
            }

            var materialText = string.Join(' ', identityFields
                .Select(key => evidence.Read(ReadProperty(item, key), key, type, ReferenceAt(key),
                    preferResolvedName: true).SearchText).OfType<string>());
            CheckProductScope(item.GetProperty(targetField), path, targetField, identity, materialText, diagnostics);

            Guid? ReferenceAt(string key) => referenceFields?.Contains(key) == true
                ? MaterialIdentity.ReferenceOf(ReadProperty(marked, key), sources.ReferenceMarker) : null;
        }
    }

    private static bool IsReference(JsonElement node) => HasProperty(node, "$ref");

    private static bool HasProperty(JsonElement node, string? key) => key is not null
        && node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out _);

    private static JsonElement ReadRoot(IReadOnlyDictionary<string, object?> values, string key) =>
        values.GetValueOrDefault(key) is JsonElement value ? value : default;

    private static JsonElement ReadProperty(JsonElement node, string key) =>
        node.ValueKind == JsonValueKind.Object && node.TryGetProperty(key, out var value) ? value : default;

    private static JsonElement Next(JsonElement array, ref JsonElement.ArrayEnumerator items) =>
        array.ValueKind == JsonValueKind.Array && items.MoveNext() ? items.Current : default;
}
