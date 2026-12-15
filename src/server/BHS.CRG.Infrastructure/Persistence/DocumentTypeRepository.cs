using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

public sealed class DocumentTypeRepository(AppDbContext db) : Repository<DocumentType>(db), IDocumentTypeRepository
{
    public async Task SaveMetadataAsync(DocumentType type, CancellationToken ct)
    {
        // GetByIdAsync вернул отслеживаемый тип. Update пометил бы все поля изменёнными
        // и вернул бы прежнюю схему поверх восстановленной параллельным импортом.
        await SaveChangesAsync(ct);
        await Db.Entry(type).ReloadAsync(ct);
    }

    public async Task SaveWithReferencesAsync(IEnumerable<Guid> references, CancellationToken ct)
    {
        var targets = references.Order().ToArray();
        await using var own = targets.Length > 0 && Db.Database.CurrentTransaction is null
            ? await Db.Database.BeginTransactionAsync(ct)
            : null;
        foreach (var id in targets)
            await CatalogTypeReplacementLock.EnsureReferenceAsync(Db, id, ct);
        await SaveChangesAsync(ct);
        if (own is not null) await own.CommitAsync(ct);
    }
}
