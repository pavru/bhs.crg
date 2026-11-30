using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Modules.Work.Devices;

internal sealed class DeviceReplacementJournal(WorkDbContext db, IModuleDeferredActivityLog log,
    IModuleClock clock, ILogger<DeviceReplacementJournal> logger)
{
    internal async Task DeliverAsync(DeviceInvitation invitation, Guid successorId, CancellationToken ct)
    {
        if (invitation.ReplacementJournaledAt is not null) return;
        try
        {
            var sourceId = invitation.ReplacesDeviceId!.Value;
            await log.RecordDeferredAsync(DeviceActions.Replaced, new ModuleDeferredActivity(invitation.Id,
                invitation.ReplacementAuthorId, invitation.ReplacementAuthorName!, invitation.RedeemedAt!.Value,
                sourceId.ToString(), $"Телефон {sourceId:D}", $"{invitation.ReplacementReason} → {successorId:D}"), ct);
            invitation.ReplacementJournaledAt = clock.UtcNow();
            await db.SaveChangesAsync(ct);
        }
        catch (Exception error) when (!ct.IsCancellationRequested)
        {
            db.Entry(invitation).State = EntityState.Detached;
            logger.LogWarning(error, "Погашение {InvitationId} сохранено, запись в журнал будет повторена.", invitation.Id);
        }
    }

    internal async Task DeliverPendingAsync(CancellationToken ct)
    {
        var now = clock.UtcNow();
        await db.DeviceInvitations.Where(i => i.ExpiresAt <= now && i.ProtectedInvitationCode != null)
            .ExecuteUpdateAsync(set => set.SetProperty(i => i.ProtectedInvitationCode, (string?)null), ct);
        var pending = await (from invitation in db.DeviceInvitations
            join successor in db.DeviceSessions on invitation.Id equals successor.InvitationId
            where invitation.ReplacesDeviceId != null && invitation.RedeemedAt != null && invitation.ReplacementJournaledAt == null
            orderby invitation.RedeemedAt, invitation.Id
            select new { Invitation = invitation, successor.Id }).Take(100).ToListAsync(ct);
        foreach (var row in pending) await DeliverAsync(row.Invitation, row.Id, ct);
    }
}

internal sealed class DeviceReplacementJournalWorker(
    IServiceScopeFactory scopes, ILogger<DeviceReplacementJournalWorker> logger) : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromMinutes(1));
        while (await timer.WaitForNextTickAsync(ct))
        {
            try
            {
                await using var scope = scopes.CreateAsyncScope();
                await scope.ServiceProvider.GetRequiredService<DeviceReplacementJournal>().DeliverPendingAsync(ct);
            }
            catch (Exception error) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(error, "Не удалось доставить замены допусков в журнал.");
            }
        }
    }
}
