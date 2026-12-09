using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

public interface IDocumentTypeCapabilities
{
    bool IsSystemManaged(DocumentType type);
    bool SupportsAcceptance(DocumentType type);
}

public sealed record DocumentTypeDefinitionActions(
    bool EditMetadata, bool EditSchema, bool EditFieldTitles, bool EditPrint, bool Duplicate, bool Delete)
{
    public static DocumentTypeDefinitionActions For(DocumentType type, bool managed, bool canEdit) =>
        new(canEdit && !managed, canEdit && type.EditLevel != SchemaEditLevel.Closed,
            canEdit, canEdit, canEdit, canEdit && !managed);
}
