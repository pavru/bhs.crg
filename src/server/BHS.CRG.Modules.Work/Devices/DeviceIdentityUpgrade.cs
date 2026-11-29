using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Devices;

internal static class DeviceIdentityUpgrade
{
    internal static async Task CompleteAsync(WorkDbContext db, IModuleInstanceIdentity identity, CancellationToken ct)
    {
        // Пустым UUID миграция помечает только строки переходной базы. Импорт этот маркер не переносит.
        // Если идентичность уже меняли при выключенном Work, ни одна из строк не получает новый UUID.
        var original = await identity.ReadForUpgradeAsync(ct);
        await using var transaction = await db.Database.BeginTransactionAsync(ct);
        await db.DeviceInvitations.Where(invitation => invitation.InstanceId == Guid.Empty)
            .ExecuteUpdateAsync(set => set.SetProperty(invitation => invitation.InstanceId, original), ct);
        await db.DeviceSessions.Where(session => session.InstanceId == Guid.Empty)
            .ExecuteUpdateAsync(set => set.SetProperty(session => session.InstanceId, original), ct);
        await transaction.CommitAsync(ct);
    }
}
