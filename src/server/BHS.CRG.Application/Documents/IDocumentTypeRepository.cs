using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

public interface IDocumentTypeRepository : IRepository<DocumentType>
{
    /// <summary>Читает определения и защищает их от записи до конца текущей транзакции аудита.</summary>
    Task<IReadOnlyList<DocumentType>> ReadForAuditAsync(CancellationToken ct);
}
