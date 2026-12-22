using BHS.CRG.Domain.Objects;

namespace BHS.CRG.Application.QualityDocs;

/// <summary>Читает сохранённые реквизиты документов и карточек для проверки ключей сертификатов.</summary>
public interface IDocumentReferenceSourceReader
{
    Task<IReadOnlyList<DomainObject>> ReadDocumentReferenceSourcesAsync(Guid[] ids, CancellationToken ct);

    Task<IReadOnlyList<DomainObject>> ReadIdentityImpactSourcesAsync(Guid[] materialTypes, CancellationToken ct);
}
