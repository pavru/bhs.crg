using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Storage;
using Npgsql;

namespace BHS.CRG.Infrastructure.Persistence;

public sealed class DocumentTypeRepository(AppDbContext db) : Repository<DocumentType>(db), IDocumentTypeRepository
{
    public async Task SaveMetadataAsync(DocumentType type, CancellationToken ct)
    {
        // Тип отслеживается. Update пометил бы изменённой и схему, которую пишут отдельно.
        await SaveChangesAsync(ct);
        await Db.Entry(type).ReloadAsync(ct);
    }

    public async Task SaveWithReferencesAsync(IEnumerable<Guid> references, CancellationToken ct)
    {
        foreach (var id in references.Distinct().Order())
            await CatalogTypeReplacementLock.EnsureReferenceAsync(Db, id, ct);
        await SaveChangesAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentType>> ReadStableDefinitionsAsync(CancellationToken ct)
    {
        EnsureWriteTransaction();

        // Карточки уже заблокированы. Если импорт идёт от типов к карточкам,
        // освобождаем карточки и предлагаем повторить операцию.
        await LockAsync($"LOCK TABLE document_types IN SHARE MODE NOWAIT", ct);
        return await Db.DocumentTypes.AsNoTracking().ToListAsync(ct);
    }

    public async Task<IReadOnlyList<DocumentType>> ReadStableDefinitionsForObjectWriteAsync(CancellationToken ct)
    {
        EnsureWriteTransaction();
        // Continue-source занимает таблицу карточек до записи определений. Берём право на запись
        // карточек до блокировки определений и возвращаем конфликт, если восстановление опередило нас.
        await LockAsync($"LOCK TABLE domain_objects IN ROW EXCLUSIVE MODE NOWAIT", ct,
            "Карточки сейчас проверяются другой операцией. Повторите сохранение.");
        return await ReadStableDefinitionsAsync(ct);
    }

    private void EnsureWriteTransaction()
    {
        if (Db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Для чтения защищённых определений нужна транзакция блокировки карточек.");
    }

    public async Task<IDocumentTypeEdit> BeginDefinitionEditAsync(CancellationToken ct)
    {
        var own = Db.Database.CurrentTransaction is null ? await Db.Database.BeginTransactionAsync(ct) : null;
        try
        {
            // Самостоятельная правка ещё не брала блокировок и может дождаться предыдущей.
            if (own is null)
                await LockAsync($"LOCK TABLE document_types IN SHARE ROW EXCLUSIVE MODE NOWAIT", ct);
            else
                await LockAsync($"LOCK TABLE document_types IN SHARE ROW EXCLUSIVE MODE", ct);
            return new DefinitionEdit(own);
        }
        catch
        {
            if (own is not null) await own.DisposeAsync();
            throw;
        }
    }

    private async Task LockAsync(FormattableString sql, CancellationToken ct,
        string conflict = "Определения типов сейчас сохраняются. Повторите операцию.")
    {
        try
        {
            await Db.Database.ExecuteSqlInterpolatedAsync(sql, ct);
        }
        catch (PostgresException ex) when (ex.SqlState == PostgresErrorCodes.LockNotAvailable)
        {
            throw new ConflictException(conflict);
        }
    }

    private sealed class DefinitionEdit(IDbContextTransaction? own) : IDocumentTypeEdit
    {
        public Task CommitAsync(CancellationToken ct) => own?.CommitAsync(ct) ?? Task.CompletedTask;
        public ValueTask DisposeAsync() => own?.DisposeAsync() ?? ValueTask.CompletedTask;
    }
}
