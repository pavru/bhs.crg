using System.Text.Json;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Jobs;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Infrastructure.Onec;

/// <summary>Ставит одну долговечную попытку на экземпляр и возвращает её публичный идентификатор.</summary>
public sealed class OnecRefreshService(
    AppDbContext db, JobService jobs, JobQueue queue, OnecSourceResolver resolver, TimeProvider time,
    OnecPasswordProtector protector)
{
    private static readonly Guid TargetId = new("187ce0d4-8e10-4dd7-84a8-30c3d6966ab4");

    public async Task<Guid> EnqueueAsync(Guid userId, CancellationToken ct,
        OnecSnapshotScope scope = OnecSnapshotScope.Stock)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        if (!setting.Enabled || setting.SourceId is not { } sourceId || setting.Profile is not { } profile)
            throw new ConflictException("Обновление номенклатуры 1С выключено.");

        try
        {
            OnecRefreshState.ResolveConfirmed(resolver, protector, setting);
        }
        catch (OnecODataException ex)
        {
            throw new ConflictException("Подтверждённое подключение 1С недоступно. Проверьте настройку подключения.", ex);
        }

        // Настройка, допуск Job и запись попытки защищены одной строкой слота во всех API.
        // Уникальный индекс Jobs дополнительно закрепляет правило на стороне базы.
        var active = await db.Jobs.SingleOrDefaultAsync(j => j.Kind == JobKind.OnecNomenclatureRefresh
            && j.TargetId == TargetId && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);
        if (active is not null)
        {
            var pending = await db.OnecAttempts.SingleOrDefaultAsync(a => a.JobId == active.Id, ct);
            if (pending is not null && OnecRefreshState.IsActive(pending.Status))
            {
                if (pending.SourceId != sourceId || pending.SettingsVersion != setting.Version)
                    throw new ConflictException("Завершается попытка для прежней настройки подключения 1С.");
                var activeScope = pending.Scope & ~pending.RevokedScope;
                if ((activeScope & scope) != scope)
                    throw new OnecODataException("refresh-in-progress");

                return pending.Id;
            }

            OnecRefreshState.SyncTerminalJob(active, pending);
            await db.SaveChangesAsync(ct);
        }

        var job = jobs.Stage(JobKind.OnecNomenclatureRefresh, userId, TargetId, "Обновление номенклатуры 1С",
            JsonSerializer.Serialize(new { sourceId, profile, settingsVersion = setting.Version, scope }));
        var attempt = new OnecAttempt
        {
            Id = Guid.NewGuid(), JobId = job.Id, SourceId = sourceId, SettingsVersion = setting.Version,
            Status = OnecAttemptStatus.Queued, CreatedAt = time.GetUtcNow(), Scope = scope,
        };
        db.OnecAttempts.Add(attempt);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        queue.EnqueueOnce(job.Id);
        return attempt.Id;
    }
}
