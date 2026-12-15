using BHS.CRG.Domain.Common;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Persistence;

/// <summary>В транзакции создания карточки замок разделяемый, при проверке и замене её типа — исключительный.</summary>
internal static class CatalogTypeReplacementLock
{
    public static Task LockForRemovalAsync(AppDbContext db, Guid typeId, CancellationToken ct) =>
        db.Database.ExecuteSqlInterpolatedAsync(
            $"SELECT pg_advisory_xact_lock({AdvisoryLockKeys.CatalogTypeReplacement}, hashtext(CAST({typeId} AS text)))", ct);

    public static Task<bool> TryLockForCreationAsync(AppDbContext db, Guid typeId, CancellationToken ct) =>
        db.Database.SqlQuery<bool>($"""
            SELECT pg_try_advisory_xact_lock_shared({AdvisoryLockKeys.CatalogTypeReplacement},
                hashtext(CAST({typeId} AS text))) AS "Value"
            """).SingleAsync(ct);
}
