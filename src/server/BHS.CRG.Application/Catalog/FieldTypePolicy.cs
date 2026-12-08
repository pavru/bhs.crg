using System.Text.Json;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Catalog;

public static class FieldTypePolicy
{
    public static void EnsureDefinitionEditable(IFieldType type, IEnumerable<FieldTypeDeclaration> declarations, bool deleting = false)
    {
        if (type.DefinitionEditable && !declarations.Any(spec => spec.MatchesIdentity(type.Id, type.Code))) return;
        var error = $"Определение «{type.Name}» принадлежит системе и защищено.";
        if (deleting) throw new ConflictException(error);
        throw new InvalidRequestException(error);
    }

    public static void EnsureCodeAvailable(string code, IEnumerable<FieldTypeDeclaration> declarations)
    {
        if (declarations.Any(spec => spec.MatchesIdentity(Guid.Empty, code)))
            throw new InvalidRequestException($"Код «{code.Trim()}» зарезервирован системным объявлением.");
    }

    public static void ValidateDeclaration(FieldTypeDeclaration spec)
    {
        if (spec.Id == Guid.Empty || string.IsNullOrWhiteSpace(spec.Code) || spec.Code != spec.Code.Trim()
            || string.IsNullOrWhiteSpace(spec.Name) || string.IsNullOrWhiteSpace(spec.Module)
            || !Enum.IsDefined(spec.EditLevel))
            throw Collision(spec);

        switch (spec)
        {
            case PrimitiveTypeDeclaration primitive when primitive.BaseType is not ("string" or "number" or "date")
                || primitive.Constraints.ValueKind != JsonValueKind.Object:
                throw Collision(spec);
            case EnumTypeDeclaration enumeration:
                ValidateValues(enumeration.Values, enumeration);
                break;
        }
    }

    public static void ValidateMetadata(FieldTypeDeclaration spec, string? module, string? editLevel, bool? isSystemManaged)
    {
        if ((module is not null && module != spec.Module)
            || (editLevel is not null && editLevel != spec.EditLevel.ToString())
            || isSystemManaged == false)
            throw Collision(spec);
    }

    public static void ValidateUserMetadata(string? module, string? editLevel, bool? isSystemManaged)
    {
        if ((module is not null && module != TypeOwner.Core)
            || (editLevel is not null && editLevel != nameof(SchemaEditLevel.Open))
            || isSystemManaged == true)
            throw new ConflictException("Копия содержит управляемый тип поля без доверенного объявления.");
    }

    public static void Validate(PrimitiveType type, PrimitiveTypeDeclaration spec)
    {
        EnsureIdentity(type, spec, type.Description, type.Group);
        if (type.BaseType != spec.BaseType
            || !JsonElement.DeepEquals(type.Constraints.RootElement, spec.Constraints)
            || !type.AllowedTags.Order(StringComparer.Ordinal).SequenceEqual(spec.AllowedTags.Order(StringComparer.Ordinal)))
            throw Collision(spec);
    }

    public static EnumValue[] Validate(EnumType type, EnumTypeDeclaration spec)
    {
        EnsureIdentity(type, spec, type.Description, type.Group);
        EnumValue[] values;
        try
        {
            values = type.Values.RootElement.EnumerateArray().Select(value =>
                new EnumValue(value.GetProperty("code").GetString() ?? "", value.GetProperty("label").GetString() ?? ""))
                .ToArray();
        }
        catch (Exception ex) when (ex is InvalidOperationException or KeyNotFoundException)
        {
            throw Collision(spec);
        }

        ValidateValues(values, spec);
        if (!spec.Values.All(values.Contains)
            || (spec.EditLevel == SchemaEditLevel.Closed && values.Length != spec.Values.Count))
            throw Collision(spec);
        return values;
    }

    public static JsonDocument ValuesJson(IEnumerable<EnumValue> values) =>
        JsonSerializer.SerializeToDocument(values.Select(value => new { code = value.Code, label = value.Label }));

    public static ConflictException Collision(FieldTypeDeclaration spec) =>
        new($"Тип поля «{spec.Code}» конфликтует с защищённым объявлением владельца «{spec.Module}».");

    private static void EnsureIdentity(IFieldType type, FieldTypeDeclaration spec, string? description, string? group)
    {
        if (type.Id != spec.Id || type.Code != spec.Code || type.Name != spec.Name
            || description != spec.Description || group != spec.Group)
            throw Collision(spec);
    }

    private static void ValidateValues(IReadOnlyList<EnumValue> values, EnumTypeDeclaration spec)
    {
        if (values.Any(value => string.IsNullOrWhiteSpace(value.Code) || value.Code != value.Code.Trim()
                || string.IsNullOrWhiteSpace(value.Label))
            || values.Select(value => value.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count() != values.Count)
            throw Collision(spec);
    }
}
