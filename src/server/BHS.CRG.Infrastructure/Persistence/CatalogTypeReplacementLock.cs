using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Запись ссылки и замена типа согласуются до конца транзакции.</summary>
public class CatalogTypeReplacementLock
{
    // 2S1 подключает защиту импорта вместе с записью типов источников данных.
    public virtual bool ProtectRestoreNamesakes => false;

    internal static Task LockForRemovalAsync(AppDbContext db, Guid typeId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CatalogTypeReplacement}, hashtext(CAST({typeId} AS text)))", ct);

    internal static async Task EnsureReferenceAsync(AppDbContext db, Guid typeId, CancellationToken ct)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Блокировка ссылки на тип требует транзакции записи.");

        var locked = await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock_shared({AdvisoryLockKeys.CatalogTypeReplacement},
                hashtext(CAST({typeId} AS text))) AS "Value"
            """).SingleAsync(ct);
        if (!locked)
            throw new ConflictException(
                "Восстановление проверяет тип, на который ссылается запись. Повторите сохранение после восстановления.");

        var present = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM document_types WHERE "Id" = {typeId} FOR KEY SHARE
            """).ToListAsync(ct);
        if (present.Count == 0)
            throw new ConflictException($"Тип {typeId} отсутствует. Обновите список типов и повторите сохранение.");
    }
}
