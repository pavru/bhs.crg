using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Jobs;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecRefreshRecovery(AppDbContext db, JobQueue queue, TimeProvider time)
{
    public async Task ReconcileAsync(CancellationToken ct)
    {
        var hasWork = await db.OnecAttempts.AnyAsync(a =>
                a.Status == OnecAttemptStatus.Queued || a.Status == OnecAttemptStatus.Running, ct)
            || await db.Jobs.AnyAsync(j => j.Kind == JobKind.OnecNomenclatureRefresh &&
                (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct)
            || await ObsoleteGenerations().AnyAsync(ct);
        if (!hasWork) return;

        await using var lease = await OnecRefreshLease.TryAcquireAsync(db, ct);
        if (lease is null) return;

        await using var tx = await lease.BeginTransactionAsync(db, ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        var attempts = await db.OnecAttempts.Where(a =>
            a.Status == OnecAttemptStatus.Queued || a.Status == OnecAttemptStatus.Running).ToListAsync(ct);
        var activeJobs = await db.Jobs.Where(j => j.Kind == JobKind.OnecNomenclatureRefresh &&
            (j.Status == JobStatus.Queued || j.Status == JobStatus.Running)).ToDictionaryAsync(j => j.Id, ct);
        var now = time.GetUtcNow();
        var pendingJobs = new List<Guid>();

        foreach (var attempt in attempts)
        {
            var job = attempt.JobId is { } jobId ? activeJobs.GetValueOrDefault(jobId) : null;
            if (job is not null) activeJobs.Remove(job.Id);

            if (attempt.Status == OnecAttemptStatus.Running || job?.Status == JobStatus.Running)
            {
                OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Interrupted, OnecRefreshState.Interrupted, now);
                continue;
            }

            var terminalJob = job is null && attempt.JobId is { } id
                ? await db.Jobs.SingleOrDefaultAsync(j => j.Id == id && j.Kind == JobKind.OnecNomenclatureRefresh, ct)
                : null;
            if (terminalJob?.Status == JobStatus.Cancelled)
            {
                OnecRefreshState.Finish(attempt, null, OnecAttemptStatus.Cancelled, OnecRefreshState.Cancelled, now);
                continue;
            }

            var error = job is null
                ? OnecRefreshState.Interrupted
                : OnecRefreshWorker.QueueRefusal(setting, attempt, now);
            if (error is not null)
                OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Failed, error, now);
            else
                pendingJobs.Add(job!.Id);
        }

        // Восстановление архива может заменить попытку, оставив персональный Job. Если сохранён
        // терминальный итог, он главнее индикатора, в остальных случаях закрываем потерянный Job.
        if (activeJobs.Count > 0)
        {
            var ids = activeJobs.Keys.ToArray();
            var terminal = await db.OnecAttempts.Where(a => a.JobId.HasValue && ids.Contains(a.JobId.Value))
                .ToDictionaryAsync(a => a.JobId!.Value, ct);
            foreach (var (id, job) in activeJobs)
                OnecRefreshState.SyncTerminalJob(job, terminal.GetValueOrDefault(id));
        }

        await db.SaveChangesAsync(ct);
        // Старые поколения больше не получают новых читателей. Начатое согласованное чтение
        // продолжает видеть прежние строки по MVCC, а следующий запрос к очищенному ID получит 409.
        await ObsoleteGenerations().ExecuteDeleteAsync(ct);
        await tx.CommitAsync(ct);

        foreach (var id in pendingJobs) queue.EnqueueOnce(id);
    }

    private IQueryable<OnecGeneration> ObsoleteGenerations() =>
        db.OnecGenerations.Where(g =>
            !db.OnecSources.Any(source => source.Id == g.SourceId &&
                (source.CurrentGenerationId == g.Id || source.WorkTypesGenerationId == g.Id ||
                 source.ProjectsGenerationId == g.Id || source.UnitsGenerationId == g.Id)));
}

public sealed class OnecRefreshRecoveryLoop(IServiceScopeFactory scopeFactory, ILogger<OnecRefreshRecoveryLoop> logger)
    : BackgroundService
{
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        using var timer = new PeriodicTimer(TimeSpan.FromSeconds(5));
        while (await timer.WaitForNextTickAsync(stoppingToken))
        {
            try
            {
                using var scope = scopeFactory.CreateScope();
                await scope.ServiceProvider.GetRequiredService<OnecRefreshRecovery>().ReconcileAsync(stoppingToken);
            }
            catch (Exception ex) when (!stoppingToken.IsCancellationRequested)
            {
                // На индикатор и в этот журнал не попадают тела запросов и детали соединения с БД.
                logger.LogWarning("Не удалось восстановить очередь номенклатуры 1С ({Type})", ex.GetType().Name);
            }
        }
    }
}
