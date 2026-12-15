using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

public interface IDocumentTypeRepository : IRepository<DocumentType>
{
    /// <summary>Сохраняет правку метаданных отслеживаемого типа и возвращает ему актуальную схему.</summary>
    Task SaveMetadataAsync(DocumentType type, CancellationToken ct);

    /// <summary>Сохраняет схему, удерживая цели её ссылок от замены до фиксации.</summary>
    Task SaveWithReferencesAsync(IEnumerable<Guid> references, CancellationToken ct);
}
