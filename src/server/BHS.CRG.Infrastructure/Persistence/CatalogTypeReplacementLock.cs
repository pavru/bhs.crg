using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Новая ссылка на тип держит разделяемый замок, восстановление берёт исключительный перед проверкой держателей.</summary>
internal static class CatalogTypeReplacementLock
{
    public static Task LockForRemovalAsync(AppDbContext db, Guid typeId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CatalogTypeReplacement}, hashtext(CAST({typeId} AS text)))", ct);

    public static async Task EnsureReferenceAsync(AppDbContext db, Guid typeId, CancellationToken ct)
    {
        var locked = await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock_shared({AdvisoryLockKeys.CatalogTypeReplacement},
                hashtext(CAST({typeId} AS text))) AS "Value"
            """).SingleAsync(ct);
        if (!locked)
            throw new ConflictException("Восстановление проверяет тип, на который ссылается запись. Повторите сохранение после восстановления.");

        // Тип мог быть заменён между чтением реквизитов и получением замка.
        var type = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM document_types WHERE "Id" = {typeId} FOR KEY SHARE
            """).ToListAsync(ct);
        if (type.Count == 0)
            throw new ConflictException($"Тип {typeId} отсутствует. Обновите список типов и повторите сохранение.");
    }
}
