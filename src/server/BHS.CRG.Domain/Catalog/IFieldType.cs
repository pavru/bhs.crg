using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Domain.Catalog;

public interface IFieldType
{
    Guid Id { get; }
    string Code { get; }
    string Name { get; }
    string Module { get; }
    SchemaEditLevel EditLevel { get; }
    bool IsSystemManaged { get; }
    bool DefinitionEditable { get; }
}
