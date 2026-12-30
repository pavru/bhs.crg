using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>Запись ссылки и замена типа согласуются до конца транзакции.</summary>
public static class CatalogTypeReplacementLock
{
    public static async Task LockForChangesAsync(AppDbContext db, IEnumerable<Guid> typeIds, CancellationToken ct)
    {
        var ids = typeIds.Distinct().ToArray();
        // Порядок общий для восстановления и проекции, включая совпадения хешей.
        var order = ids.Length < 2 ? ids : await db.Database.SqlQuery<Guid>($"""
            SELECT id AS "Value" FROM unnest({ids}) AS types(id)
            ORDER BY hashtext(CAST(id AS text)), id
            """).ToArrayAsync(ct);
        foreach (var id in order)
            await LockForRemovalAsync(db, id, ct);
    }

    internal static Task LockForRemovalAsync(AppDbContext db, Guid typeId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CatalogTypeReplacement}, hashtext(CAST({typeId} AS text)))", ct);

    internal static async Task EnsureRemovalAsync(AppDbContext db, Guid typeId, CancellationToken ct,
        string conflict = "Справочник изменяется при восстановлении. Повторите восстановление.")
    {
        var locked = await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock({AdvisoryLockKeys.CatalogTypeReplacement},
                hashtext(CAST({typeId} AS text))) AS "Value"
            """).SingleAsync(ct);
        if (!locked)
            throw new ConflictException(conflict);
    }

    internal static async Task EnsureReferenceAsync(
        AppDbContext db, Guid typeId, CancellationToken ct, bool allowMissing = false)
    {
        if (db.Database.CurrentTransaction is null)
            throw new InvalidOperationException("Блокировка ссылки на тип требует транзакции записи.");

        var locked = await db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock_shared({AdvisoryLockKeys.CatalogTypeReplacement},
                hashtext(CAST({typeId} AS text))) AS "Value"
            """).SingleAsync(ct);
        if (!locked)
            throw new ConflictException(
                "Другая операция проверяет тип, на который ссылается запись. Повторите сохранение.");

        var present = await db.Database.SqlQuery<Guid>($"""
            SELECT "Id" AS "Value" FROM document_types WHERE "Id" = {typeId} FOR KEY SHARE
            """).ToListAsync(ct);
        if (present.Count == 0 && !allowMissing)
            throw new ConflictException($"Тип {typeId} отсутствует. Обновите список типов и повторите сохранение.");
    }
}
