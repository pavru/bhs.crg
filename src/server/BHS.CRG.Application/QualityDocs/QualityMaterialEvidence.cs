using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Подпись и текстовые признаки для библиотеки, ручной привязки и аудита.</summary>
internal sealed class QualityMaterialEvidence
{
    private readonly MaterialKeySchema schema;
    private readonly IReadOnlyDictionary<Guid, QualityReferenceInfo>? references;
    private readonly HashSet<Guid> unitTypes;
    private readonly IReadOnlyDictionary<Guid, string> nomenclature;
    private readonly Dictionary<Guid, HashSet<string>> unitFields;
    private readonly Dictionary<Guid, string?> taggedUnits;

    public QualityMaterialEvidence(MaterialKeySchema schema, IReadOnlyList<DocumentType> types,
        IReadOnlyDictionary<Guid, QualityReferenceInfo>? references)
    {
        this.schema = schema;
        this.references = references;
        unitTypes = CoreDirectories.KnownUnitTypes(types);
        nomenclature = RoleResolution.Role(FunctionalTag.RoleNomenclature, types).Family;
        var byId = types.ToDictionary(type => type.Id);
        var materialTypes = schema.MaterialTypesWithBases();
        unitFields = types.Where(type => materialTypes.Contains(type.Id)).ToDictionary(type => type.Id, type =>
            DocumentTypeSchemaReader.EffectiveFields(type.Id, byId)
                .Where(field => field.TypeId is not null && CoreDirectories.IsUnitFieldName(field.Title))
                .Select(field => field.Key).ToHashSet());
        taggedUnits = types.Where(type => materialTypes.Contains(type.Id)).ToDictionary(type => type.Id,
            type => CoreDirectories.TaggedKey(type, types, FunctionalTag.NomenclatureUnit));
    }

    public (string? Display, string? SearchText) Read(JsonElement value, string key, Guid? type, Guid? reference,
        bool preferResolvedName = false)
    {
        if (reference is null && value.ValueKind != JsonValueKind.String) return default;
        var record = reference is { } id ? references?.GetValueOrDefault(id) : null;
        var text = DisplayComponent(value, record, preferResolvedName);
        var catalogType = record?.TypeId ?? schema.FieldType(type, key);
        var isUnit = !IsNomenclature(catalogType) && (IsUnitType(catalogType)
            || type is { } owner && (taggedUnits.GetValueOrDefault(owner) == key
                || unitFields.GetValueOrDefault(owner)?.Contains(key) == true)
            || reference is not null && CoreDirectories.IsUnitFieldName(key));
        return (text ?? reference?.ToString(), isUnit ? null : text);
    }

    private bool IsUnitType(Guid? type) => type is { } id && unitTypes.Contains(id);

    private bool IsNomenclature(Guid? type) => type is { } id && nomenclature.ContainsKey(id);

    private static string? DisplayComponent(JsonElement value, QualityReferenceInfo? record, bool preferResolvedName)
    {
        if (value.ValueKind == JsonValueKind.String)
        {
            var text = value.GetString()?.Replace("🔗", " ", StringComparison.Ordinal).Trim();
            return string.IsNullOrEmpty(text) ? null : text;
        }
        if (record?.DisplayName is { } displayName) return displayName;
        // Аудиту доступен результат формулы из финального контекста генерации.
        if ((record is null || preferResolvedName) && value.ValueKind == JsonValueKind.Object
            && value.TryGetProperty("Наименование", out var name)
            && name.ValueKind == JsonValueKind.String && !string.IsNullOrWhiteSpace(name.GetString())) return name.GetString();
        return record?.NameInData;
    }
}
