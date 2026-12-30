using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Documents;

namespace BHS.CRG.Application.Documents;

public interface IDocumentTypeRepository : IRepository<DocumentType>
{
    /// <summary>Читает определения под общей блокировкой до конца транзакции правки карточек.</summary>
    Task<IReadOnlyList<DocumentType>> ReadStableDefinitionsAsync(CancellationToken ct);

    /// <summary>Удерживает цепочки типов карточек. Для возможных единиц возвращает защищённые определения.</summary>
    Task<IReadOnlyList<DocumentType>> ReadUnitDefinitionsForObjectWriteAsync(IReadOnlySet<Guid> typeIds, CancellationToken ct);

    /// <summary>Сериализует правку определения. При удалении также удерживает тип от новых ссылок.</summary>
    Task<IDocumentTypeEdit> BeginDefinitionEditAsync(CancellationToken ct, Guid? removingTypeId = null);

    /// <summary>Записывает изменённые метаданные отслеживаемого типа и возвращает актуальное определение.</summary>
    Task SaveMetadataAsync(DocumentType type, CancellationToken ct);

    /// <summary>Записывает определение, удерживая его цели от замены в транзакции правки.</summary>
    Task SaveWithReferencesAsync(IEnumerable<Guid> references, CancellationToken ct);
}

public interface IDocumentTypeEdit : IAsyncDisposable
{
    Task CommitAsync(CancellationToken ct);
}
