using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Infrastructure.Persistence;

public sealed class DocumentTypeRepository(AppDbContext db) : Repository<DocumentType>(db), IDocumentTypeRepository
{
    public async Task<IReadOnlyList<DocumentType>> ReadForAuditAsync(CancellationToken ct)
    {
        if (Db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Для аудита нужна транзакция блокировки карточек.");

        try
        {
            // Карточки уже заблокированы. Импорт может идти от типов к карточкам,
            // поэтому при занятой схеме аудит освобождает карточки и предлагает повторить правку.
            await Db.Database.ExecuteSqlRawAsync("LOCK TABLE document_types IN SHARE MODE NOWAIT", ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new ConflictException("Определения типов сейчас сохраняются. Повторите исправление аудита.");
        }

        return await Db.DocumentTypes.AsNoTracking().ToListAsync(ct);
    }
}
