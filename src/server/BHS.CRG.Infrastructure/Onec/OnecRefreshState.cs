using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Onec;

public static class OnecRefreshState
{
    public const string AccessRevoked = "access-revoked";
    internal static readonly TimeSpan QueueLifetime = TimeSpan.FromMinutes(15);
    internal const string StaleSettings = "settings-changed";
    internal const string Interrupted = "interrupted";
    internal const string Expired = "queue-expired";
    internal const string Cancelled = "cancelled";
    internal const string InternalError = "internal-error";
    private const string MissingAttempt = "attempt-unavailable";

    public static async Task<OnecSetting> LockSettingsAsync(AppDbContext db, CancellationToken ct)
    {
        await db.Database.ExecuteSqlRawAsync(
            "SELECT id FROM onec_nomenclature_settings WHERE id = 1 FOR UPDATE", ct);
        return await db.OnecSettings.AsNoTracking().SingleAsync(s => s.Id == 1, ct);
    }

    internal static OnecSourceConnection ResolveConfirmed(
        OnecSourceResolver resolver, OnecPasswordProtector protector, OnecSetting setting)
    {
        var connection = resolver.Resolve(setting, protector);
        if (setting.Fingerprint != connection.Fingerprint)
            throw new OnecODataException("route-not-confirmed");
        return connection;
    }

    internal static bool IsActive(OnecAttemptStatus status) =>
        status is OnecAttemptStatus.Queued or OnecAttemptStatus.Running;

    public static IOrderedQueryable<OnecAttempt> NewestAttempts(IQueryable<OnecAttempt> attempts) =>
        attempts.OrderByDescending(row => row.CreatedAt).ThenByDescending(row => row.Id);

    internal static bool IsCurrent(OnecSetting setting, OnecAttempt attempt) =>
        setting.Enabled && setting.SourceId == attempt.SourceId && setting.Version == attempt.SettingsVersion;

    internal static void Finish(OnecAttempt attempt, Job? job, OnecAttemptStatus status, string code, DateTimeOffset now)
    {
        attempt.Status = status;
        attempt.ErrorCode = code;
        attempt.FinishedAt = now;
        if (job?.IsActive == true)
            SyncTerminalJob(job, attempt);
    }

    internal static void SyncTerminalJob(Job job, OnecAttempt? attempt)
    {
        switch (attempt?.Status)
        {
            case OnecAttemptStatus.Succeeded:
                job.Succeed();
                break;
            case OnecAttemptStatus.Cancelled when job.TryCancel():
                break;
            default:
                job.Fail($"Обновление номенклатуры 1С завершилось отказом ({attempt?.ErrorCode ?? MissingAttempt}).");
                break;
        }
    }

    internal static async Task<bool> CancelAsync(AppDbContext db, Guid jobId, Guid userId,
        DateTimeOffset now, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        await LockSettingsAsync(db, ct);
        var job = await db.Jobs.SingleOrDefaultAsync(j =>
            j.Id == jobId && j.UserId == userId && j.Kind == JobKind.OnecNomenclatureRefresh, ct);
        if (job is null || !job.TryCancel()) return false;
        var attempt = await db.OnecAttempts.SingleOrDefaultAsync(a => a.JobId == jobId, ct);
        if (attempt?.Status == OnecAttemptStatus.Queued)
            Finish(attempt, job, OnecAttemptStatus.Cancelled, Cancelled, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return true;
    }
}
