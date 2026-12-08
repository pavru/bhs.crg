namespace BHS.CRG.Modules;

/// <summary>Объявление типа поля. Владельцем становится объявивший модуль.</summary>
public abstract record ModuleFieldType(Guid Id, string Code, string Name, string? Description, string? Group);

public sealed record ModulePrimitiveType(
    Guid Id, string Code, string Name, string BaseType, string Constraints,
    string? Description = null, string? Group = null, IReadOnlyList<string>? AllowedTags = null,
    ModuleSchemaLevel Level = ModuleSchemaLevel.Closed) : ModuleFieldType(Id, Code, Name, Description, Group);

public sealed record ModuleEnumType(
    Guid Id, string Code, string Name, IReadOnlyList<ModuleEnumValue> Values,
    string? Description = null, string? Group = null, ModuleSchemaLevel Level = ModuleSchemaLevel.Closed)
    : ModuleFieldType(Id, Code, Name, Description, Group);

public sealed record ModuleEnumValue(string Code, string Label);
