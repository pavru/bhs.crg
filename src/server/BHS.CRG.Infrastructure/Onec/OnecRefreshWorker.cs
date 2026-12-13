using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecRefreshWorker(AppDbContext db, OnecSourceResolver resolver, OnecNomenclatureReader reader,
    TimeProvider time, ILogger<OnecRefreshWorker> logger, OnecPasswordProtector protector, IOnecRefreshAccess access)
{
    private const string AccessRevoked = "access-revoked";

    public async Task RunAsync(Guid jobId, CancellationToken ct)
    {
        await using var lease = await OnecRefreshLease.TryAcquireAsync(db, ct);
        if (lease is null) return;

        var work = await StartAsync(lease, jobId, ct);
        if (work is null) return;

        string? failure = null;
        try
        {
            var rows = await lease.WhileHeldAsync(async readCt =>
            {
                var connection = OnecRefreshState.ResolveConfirmed(resolver, protector, work.Value.Setting);
                // ReadAsync перепроверяет метаданные перед чтением коллекций.
                return await reader.ReadAsync(connection, readCt);
            }, ct);

            await lease.VerifyAsync(ct);
            await CommitSnapshotAsync(lease, work.Value.Attempt.Id, jobId, rows, ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            // Следующий владелец замка зафиксирует прерывание. Прерванное чтение никогда не продолжаем.
            return;
        }
        catch (OnecODataException ex)
        {
            failure = ex.Code;
        }
        catch (Exception)
        {
            failure = OnecRefreshState.InternalError;
        }

        if (failure is null) return;
        // Коды задаёт приложение. Ответы источника, ключи записей и детали ошибки БД не журналируем.
        logger.LogWarning("Обновление номенклатуры 1С {AttemptId} остановлено: {Code}", work.Value.Attempt.Id, failure);
        try
        {
            await lease.VerifyAsync(ct);
            db.ChangeTracker.Clear();
            await RecordFailureAsync(lease, work.Value.Attempt.Id, jobId, failure, ct);
        }
        catch (Exception)
        {
            // При потере соединения или неясном результате коммита повторная запись через другой
            // сеанс запрещена. Recovery заново прочитает сохранённый результат уже под своим замком.
        }
    }

    private async Task<(OnecAttempt Attempt, OnecSetting Setting)?> StartAsync(OnecRefreshLease lease, Guid jobId, CancellationToken ct)
    {
        await using var tx = await lease.BeginTransactionAsync(db, ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        var job = await FindJobAsync(jobId, ct);
        if (job?.Status != JobStatus.Queued) return null;
        var attempt = await db.OnecAttempts.SingleOrDefaultAsync(a => a.JobId == jobId, ct);
        if (attempt?.Status != OnecAttemptStatus.Queued)
        {
            if (attempt?.Status == OnecAttemptStatus.Running)
                OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Interrupted, OnecRefreshState.Interrupted,
                    time.GetUtcNow());
            else
                OnecRefreshState.SyncTerminalJob(job, attempt);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return null;
        }

        var now = time.GetUtcNow();
        var error = QueueRefusal(setting, attempt, now);
        if (error is null && !await access.CanRefreshAsync(job.UserId)) error = AccessRevoked;
        if (error is not null)
        {
            OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Failed, error, now);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return null;
        }

        attempt.Status = OnecAttemptStatus.Running;
        attempt.StartedAt = now;
        job.Start();
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        db.ChangeTracker.Clear();
        return (attempt, setting);
    }

    internal static string? QueueRefusal(OnecSetting setting, OnecAttempt attempt, DateTimeOffset now)
    {
        if (!OnecRefreshState.IsCurrent(setting, attempt) || setting.Profile is null)
            return OnecRefreshState.StaleSettings;

        return now - attempt.CreatedAt >= OnecRefreshState.QueueLifetime ? OnecRefreshState.Expired : null;
    }

    private async Task CommitSnapshotAsync(OnecRefreshLease lease, Guid attemptId, Guid jobId, IReadOnlyList<OnecNomenclatureRow> rows,
        CancellationToken ct)
    {
        await using var tx = await lease.BeginTransactionAsync(db, ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        var attempt = await db.OnecAttempts.SingleOrDefaultAsync(a => a.Id == attemptId && a.JobId == jobId, ct);
        var job = await FindJobAsync(jobId, ct);
        if (attempt?.Status != OnecAttemptStatus.Running || job?.Status != JobStatus.Running) return;

        var now = time.GetUtcNow();
        if (!OnecRefreshState.IsCurrent(setting, attempt))
        {
            OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Failed, OnecRefreshState.StaleSettings, now);
        }
        else if (!await access.CanRefreshAsync(job.UserId))
        {
            OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Failed, AccessRevoked, now);
        }
        else
        {
            // Сетевой проход окончен. Полностью проверенные строки, новая версия указателя и оба
            // итога становятся видимыми одним коммитом на той же сессии, которая держит замок.
            OnecRefreshState.ResolveConfirmed(resolver, protector, setting);
            var source = await db.OnecSources.SingleAsync(s => s.Id == attempt.SourceId, ct);
            var generation = new OnecGeneration { Id = Guid.NewGuid(), SourceId = source.Id, PublishedAt = now };
            db.OnecGenerations.Add(generation);
            db.OnecNodes.AddRange(rows.Select(row => new OnecNode
            {
                GenerationId = generation.Id, Kind = row.Kind, RefKey = row.RefKey, ParentKey = row.ParentKey,
                CategoryKey = row.CategoryKey, UnitKey = row.UnitKey, Code = row.Code, Description = row.Description,
                Article = row.Article, DataVersion = row.DataVersion, IsFolder = row.IsFolder, DeletionMark = row.DeletionMark,
            }));
            source.CurrentGenerationId = generation.Id;
            attempt.Status = OnecAttemptStatus.Succeeded;
            attempt.FinishedAt = now;
            attempt.NomenclatureCount = rows.Count(row => row.Kind == OnecEntityKind.Nomenclature);
            attempt.CategoryCount = rows.Count(row => row.Kind == OnecEntityKind.Category);
            attempt.UnitCount = rows.Count(row => row.Kind == OnecEntityKind.Unit);
            job.Succeed();
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task RecordFailureAsync(OnecRefreshLease lease, Guid attemptId, Guid jobId, string code, CancellationToken ct)
    {
        await using var tx = await lease.BeginTransactionAsync(db, ct);
        var setting = await OnecRefreshState.LockSettingsAsync(db, ct);
        var attempt = await db.OnecAttempts.SingleOrDefaultAsync(a => a.Id == attemptId && a.JobId == jobId, ct);
        if (attempt?.Status != OnecAttemptStatus.Running) return;
        var job = await FindJobAsync(jobId, ct);
        var reason = OnecRefreshState.IsCurrent(setting, attempt) ? code : OnecRefreshState.StaleSettings;
        OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Failed, reason, time.GetUtcNow());
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private Task<Job?> FindJobAsync(Guid id, CancellationToken ct) =>
        db.Jobs.SingleOrDefaultAsync(j => j.Id == id && j.Kind == JobKind.OnecNomenclatureRefresh, ct);
}
