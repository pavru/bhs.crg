using System.Security.Cryptography;
using System.Text.Json;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Devices;

internal sealed record DeviceInvitationTransport(string ServerUrl, string Transport, string? KeyFingerprint);
internal sealed record DeviceReplacementInvite(string ServerUrl, string Transport, string? KeyFingerprint,
    Guid InvitationId, string InvitationCode, DateTimeOffset ExpiresAt);

internal sealed class DeviceReplacementOffice(WorkDbContext db, DeviceSessions sessions, DeviceManagementScope scope,
    DeviceReplacementEligibility eligibility, IModuleInstanceIdentity identity, IModuleClock clock, IModuleUser user,
    IDataProtectionProvider protection)
{
    internal async Task<DeviceReplacementInvite> InviteAsync(Guid id, Guid changeId, string seen,
        DeviceInvitationTransport transport, CancellationToken ct)
    {
        if (changeId == Guid.Empty) throw new InvalidRequestException("Назовите идентификатор запроса на замену.");
        var authorId = user.Id ?? throw new ForbiddenException("Приглашение выдаёт сотрудник офиса.");
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await sessions.LockSessionAsync(id, ct);
        var instanceId = await identity.ReadAsync(ct);
        var source = await db.DeviceSessions.SingleOrDefaultAsync(s => s.Id == id && s.InstanceId == instanceId, ct)
            ?? throw new NotFoundException("Допуск не найден.");
        try { await scope.EnsureAsync(source.EmployeeId, ct); }
        catch (ForbiddenException) { throw new NotFoundException("Допуск не найден."); }

        var hash = DeviceSessions.Hash(JsonSerializer.Serialize(new { transport, seen }));
        var repeated = await db.DeviceInvitations.SingleOrDefaultAsync(i => i.ReplacesDeviceId == id && i.ChangeId == changeId, ct);
        var now = clock.UtcNow();
        if (repeated is not null)
        {
            if (repeated.InstanceId != instanceId || repeated.ReplacementRequestHash != hash || repeated.ReplacementAuthorId != authorId)
                throw new ConflictException("Идентификатор запроса уже использован.");
            if (repeated.RedeemedAt is not null || repeated.ExpiresAt <= now ||
                !await eligibility.CanReplaceAsync(source, instanceId, now, ct))
                throw new ConflictException("Приглашение больше не действует. Перечитайте состояние допуска.");
            return Reply(transport, repeated, ReadCode(repeated, authorId));
        }

        if (db.VersionOf(source) != seen)
            throw new ConflictException("Устройство тем временем изменили.");
        if (!await eligibility.CanReplaceAsync(source, instanceId, now, ct))
            throw new ConflictException("Этот допуск недоступен для замены.");
        if (await db.DeviceInvitations.AnyAsync(i => i.ReplacesDeviceId == id && i.InstanceId == instanceId &&
            i.RedeemedAt == null && i.ExpiresAt > now, ct))
            throw new ConflictException("Для этого допуска уже действует приглашение на замену.");

        var code = DeviceSessions.NewSecret(18);
        var expiresAt = now.Add(DeviceSessions.InvitationLifetime);
        expiresAt = expiresAt.AddTicks(-(expiresAt.Ticks % TimeSpan.TicksPerMicrosecond));
        var invitation = new DeviceInvitation
        {
            EmployeeId = source.EmployeeId, InstanceId = instanceId, ReplacesDeviceId = id, ChangeId = changeId,
            ReplacementAuthorId = authorId, ReplacementAuthorName = user.Name, ReplacementRequestHash = hash,
            CodeHash = DeviceSessions.Hash(code), ExpiresAt = expiresAt,
        };
        invitation.ProtectedInvitationCode = Protector(invitation, authorId).Protect(code);
        db.DeviceInvitations.Add(invitation);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return Reply(transport, invitation, code);
    }

    private IDataProtector Protector(DeviceInvitation invitation, Guid authorId) => protection.CreateProtector(
        "BHS.CRG.Field.ReplacementInvitation.v1", invitation.Id.ToString(), invitation.InstanceId!.Value.ToString(), authorId.ToString());

    private string ReadCode(DeviceInvitation invitation, Guid authorId)
    {
        if (invitation.ProtectedInvitationCode is null)
            throw new ConflictException("Ссылка приглашения больше недоступна. Перечитайте состояние допуска.");
        try { return Protector(invitation, authorId).Unprotect(invitation.ProtectedInvitationCode); }
        catch (CryptographicException)
        {
            throw new ConflictException("Ссылка приглашения больше недоступна. Перечитайте состояние допуска.");
        }
    }

    private static DeviceReplacementInvite Reply(DeviceInvitationTransport transport, DeviceInvitation invitation, string code) =>
        new(transport.ServerUrl, transport.Transport, transport.KeyFingerprint, invitation.Id, code, invitation.ExpiresAt);
}
