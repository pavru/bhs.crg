using System.Text.Json;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Catalog;

public abstract record FieldTypeDeclaration(
    Guid Id, string Code, string Name, string Module, SchemaEditLevel EditLevel, string? Description, string? Group)
{
    public bool MatchesIdentity(Guid id, string code) => Id == id
        || string.Equals(Code, code.Trim(), StringComparison.OrdinalIgnoreCase);
}

public sealed record PrimitiveTypeDeclaration(
    Guid Id, string Code, string Name, string Module, SchemaEditLevel EditLevel, string? Description, string? Group,
    string BaseType, JsonElement Constraints, IReadOnlyList<string> AllowedTags)
    : FieldTypeDeclaration(Id, Code, Name, Module, EditLevel, Description, Group);

public sealed record EnumTypeDeclaration(
    Guid Id, string Code, string Name, string Module, SchemaEditLevel EditLevel, string? Description, string? Group,
    IReadOnlyList<EnumValue> Values)
    : FieldTypeDeclaration(Id, Code, Name, Module, EditLevel, Description, Group);

public sealed record EnumValue(string Code, string Label);

public sealed class FieldTypeDeclarations
{
    public static EnumTypeDeclaration ClassificationTree { get; } = new(
        ClassificationTrees.EnumId, ClassificationTrees.EnumCode, ClassificationTrees.EnumName, TypeOwner.Core,
        SchemaEditLevel.Extendable, null, null,
        ClassificationTrees.SystemOptions.Select(value => new EnumValue(value.Code, value.Label)).ToArray());

    public static FieldTypeDeclarations Core { get; } = new([]);

    public FieldTypeDeclarations(IEnumerable<FieldTypeDeclaration> moduleDefinitions)
    {
        var declarations = moduleDefinitions.Prepend(ClassificationTree).ToArray();
        foreach (var declaration in declarations)
            FieldTypePolicy.ValidateDeclaration(declaration);
        EnsureUnique(declarations.OfType<PrimitiveTypeDeclaration>());
        EnsureUnique(declarations.OfType<EnumTypeDeclaration>());
        Primitives = declarations.OfType<PrimitiveTypeDeclaration>().ToArray();
        Enumerations = declarations.OfType<EnumTypeDeclaration>().ToArray();
    }

    public IReadOnlyList<PrimitiveTypeDeclaration> Primitives { get; }
    public IReadOnlyList<EnumTypeDeclaration> Enumerations { get; }

    private static void EnsureUnique(IEnumerable<FieldTypeDeclaration> declarations)
    {
        var rows = declarations.ToArray();
        if (rows.Select(row => row.Id).Distinct().Count() != rows.Length
            || rows.Select(row => row.Code).Distinct(StringComparer.OrdinalIgnoreCase).Count() != rows.Length)
            throw new ConflictException("Декларации типов полей содержат одинаковые коды или идентификаторы.");
    }
}
