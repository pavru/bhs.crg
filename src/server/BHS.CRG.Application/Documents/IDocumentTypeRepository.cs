using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

public interface IDocumentTypeRepository : IRepository<DocumentType>
{
    /// <summary>Читает определения под общей блокировкой до конца транзакции правки карточек.</summary>
    Task<IReadOnlyList<DocumentType>> ReadStableDefinitionsAsync(CancellationToken ct);

    /// <summary>Сериализует чтение, проверку и запись определения типа.</summary>
    Task<IDocumentTypeEdit> BeginDefinitionEditAsync(CancellationToken ct);
}

public interface IDocumentTypeEdit : IAsyncDisposable
{
    Task CommitAsync(CancellationToken ct);
}
