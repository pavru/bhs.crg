using Microsoft.EntityFrameworkCore;
using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.Devices;

internal sealed class DeviceInvitation
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid EmployeeId { get; init; }
    public Guid? InstanceId { get; init; }
    public required string CodeHash { get; init; }
    public required DateTimeOffset ExpiresAt { get; init; }
    public DateTimeOffset? RedeemedAt { get; set; }
    public Guid? ReplacesDeviceId { get; init; }
    public Guid? ChangeId { get; init; }
    public Guid? ReplacementAuthorId { get; init; }
    public string? ReplacementAuthorName { get; init; }
    public string? ReplacementRequestHash { get; init; }
    public string? ReplacementReason { get; set; }
    public string? ProtectedInvitationCode { get; set; }
    public DateTimeOffset? ReplacementJournaledAt { get; set; }
}

internal sealed class DeviceSession
{
    public Guid Id { get; init; } = Guid.NewGuid();
    public required Guid InvitationId { get; init; }
    public required Guid EmployeeId { get; init; }
    public Guid? InstanceId { get; init; }
    public required DateTimeOffset JoinedAt { get; init; }
    public Guid? ReportScopeId { get; init; }
    public Guid? ReplacedById { get; set; }
    public bool? ClosedByDismissal { get; set; }
    public required DateTimeOffset SessionExpiresAt { get; set; }
    public required string Grant { get; init; }
    public string AccessHash { get; set; } = null!;
    public DateTimeOffset AccessExpiresAt { get; set; }
    public string RefreshHash { get; set; } = null!;
    public string? PreviousRefreshHash { get; set; }
    public string? ProtectedRotationResponse { get; set; }
    public DateTimeOffset? RetryUntil { get; set; }
    public DeviceRevocation? Revocation { get; set; }
    public DateTimeOffset? RevokedAt { get; set; }
    public DateOnly? RevokedOn { get; set; }
    public Guid? RevokedBy { get; set; }
    public DateTimeOffset? DeliveryUntil { get; set; }

    internal Guid ReportScope => ReportScopeId ?? Id;

    internal void CompleteReplacement(Guid successorId, Guid? author, DateOnly today, DateTimeOffset now)
    {
        ReplacedById = successorId;
        if (RevokedAt is null)
        {
            RevokedAt = now;
            RevokedOn = today;
            RevokedBy = author;
            Revocation = DeviceRevocation.Replacement;
        }
        DeliveryUntil = null;
        RetryUntil = null;
        ProtectedRotationResponse = null;
    }

    public bool IsRevokedAt(DateTimeOffset now) =>
        ReplacedById.HasValue || RevokedAt.HasValue && (DeliveryUntil is null || now >= DeliveryUntil);
}

internal enum DeviceRevocation { Replacement, Dismissal, Lost }

internal sealed class DeviceObservation
{
    public Guid DeviceId { get; init; }
    public int ApkVersionCode { get; set; }
    public int PendingReports { get; set; }
    public DateOnly? OldestPendingDate { get; set; }
    public DateTimeOffset ObservedAt { get; set; }
    public DateTimeOffset ReceivedAt { get; set; }
    public DateTimeOffset LastContactAt { get; set; }
}

internal static class DeviceModel
{
    public static void Configure(ModelBuilder model)
    {
        var invitation = model.Entity<DeviceInvitation>().ToTable("device_invitations");
        invitation.Property(i => i.Id).ValueGeneratedNever();
        invitation.Property(i => i.CodeHash).HasMaxLength(64);
        invitation.Property(i => i.ReplacementRequestHash).HasMaxLength(64);
        invitation.HasIndex(i => i.CodeHash).IsUnique();
        invitation.HasIndex(i => new { i.ReplacesDeviceId, i.ChangeId }).IsUnique();

        var session = model.Entity<DeviceSession>().ToTable("device_sessions");
        session.Property(s => s.Id).ValueGeneratedNever();
        session.Property<uint>(WorkDbContext.RowVersion).IsRowVersion();
        session.Property(s => s.Grant).HasMaxLength(40);
        session.Property(s => s.AccessHash).HasMaxLength(64);
        session.Property(s => s.RefreshHash).HasMaxLength(64);
        session.Property(s => s.PreviousRefreshHash).HasMaxLength(64);
        session.Property(s => s.Revocation).HasConversion<string>().HasMaxLength(16);
        session.HasOne<DeviceInvitation>().WithOne().HasForeignKey<DeviceSession>(s => s.InvitationId)
            .OnDelete(DeleteBehavior.Restrict);
        session.HasIndex(s => s.EmployeeId);
        session.HasIndex(s => s.AccessHash).IsUnique();
        session.HasIndex(s => s.RefreshHash).IsUnique();
        session.HasIndex(s => s.PreviousRefreshHash);

        var observation = model.Entity<DeviceObservation>().ToTable("device_observations");
        observation.HasKey(o => o.DeviceId);
        observation.HasOne<DeviceSession>().WithOne().HasForeignKey<DeviceObservation>(o => o.DeviceId);
    }
}
