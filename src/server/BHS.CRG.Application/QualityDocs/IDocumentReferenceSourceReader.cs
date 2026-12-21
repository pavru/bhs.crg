using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Читает сохранённые реквизиты и фасеты документов для проверки ключей сертификатов.</summary>
public interface IDocumentReferenceSourceReader
{
    Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct);
}
