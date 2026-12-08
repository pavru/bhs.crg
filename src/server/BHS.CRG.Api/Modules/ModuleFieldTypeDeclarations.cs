using System.Text.Json;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules;

namespace BHS.CRG.Api.Modules;

internal static class ModuleFieldTypeDeclarations
{
    internal static FieldTypeDeclarations Create(ModuleRegistry registry) =>
        new(registry.Enabled.Concat(registry.Disabled)
            .SelectMany(module => module.FieldTypes.Select(type => Translate(module.Code, type))));

    private static FieldTypeDeclaration Translate(string module, ModuleFieldType type) => type switch
    {
        ModulePrimitiveType primitive => new PrimitiveTypeDeclaration(
            primitive.Id, primitive.Code, primitive.Name, module, Level(primitive.Level), primitive.Description,
            primitive.Group, primitive.BaseType, JsonSerializer.Deserialize<JsonElement>(primitive.Constraints),
            primitive.AllowedTags ?? []),
        ModuleEnumType enumeration => new EnumTypeDeclaration(
            enumeration.Id, enumeration.Code, enumeration.Name, module, Level(enumeration.Level),
            enumeration.Description, enumeration.Group,
            enumeration.Values.Select(value => new EnumValue(value.Code, value.Label)).ToArray()),
        _ => throw new InvalidOperationException($"Неизвестный вид типа поля «{type.Code}» модуля «{module}».")
    };

    private static SchemaEditLevel Level(ModuleSchemaLevel level) => level switch
    {
        ModuleSchemaLevel.Open => SchemaEditLevel.Open,
        ModuleSchemaLevel.Extendable => SchemaEditLevel.Extendable,
        ModuleSchemaLevel.Closed => SchemaEditLevel.Closed,
        _ => throw new ArgumentOutOfRangeException(nameof(level))
    };
}
