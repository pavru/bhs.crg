using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Logging;

namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecRefreshWorker(AppDbContext db, OnecSourceResolver resolver, OnecNomenclatureReader reader,
    TimeProvider time, ILogger<OnecRefreshWorker> logger, OnecPasswordProtector protector, IOnecRefreshAccess access)
{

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
                return await reader.ReadSnapshotsAsync(connection, work.Value.ReadScope, readCt);
            }, ct);

            await lease.VerifyAsync(ct);
            await CommitSnapshotAsync(lease, work.Value.Attempt.Id, jobId, work.Value.ReadScope, rows, ct);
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

    private async Task<(OnecAttempt Attempt, OnecSetting Setting, OnecSnapshotScope ReadScope)?> StartAsync(
        OnecRefreshLease lease, Guid jobId, CancellationToken ct)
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
        var readScope = OnecSnapshotScope.None;
        if (error is null)
        {
            readScope = await access.RefreshScopeAsync(job.UserId) & attempt.Scope;
            attempt.RevokedScope = attempt.Scope & ~readScope;
            if (readScope == OnecSnapshotScope.None) error = OnecRefreshState.AccessRevoked;
        }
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
        return (attempt, setting, readScope);
    }

    internal static string? QueueRefusal(OnecSetting setting, OnecAttempt attempt, DateTimeOffset now)
    {
        if (!OnecRefreshState.IsCurrent(setting, attempt) || setting.Profile is null)
            return OnecRefreshState.StaleSettings;

        return now - attempt.CreatedAt >= OnecRefreshState.QueueLifetime ? OnecRefreshState.Expired : null;
    }

    private async Task CommitSnapshotAsync(OnecRefreshLease lease, Guid attemptId, Guid jobId, OnecSnapshotScope readScope,
        IReadOnlyList<OnecNomenclatureReader.SnapshotRead> results,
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
        else
        {
            await PublishAllowedAsync(setting, attempt, job, readScope, results, now, ct);
        }

        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
    }

    private async Task PublishAllowedAsync(OnecSetting setting, OnecAttempt attempt, Job job,
        OnecSnapshotScope readScope, IReadOnlyList<OnecNomenclatureReader.SnapshotRead> results,
        DateTimeOffset now, CancellationToken ct)
    {
        var allowed = await access.RefreshScopeAsync(job.UserId) & readScope;
        attempt.RevokedScope = attempt.Scope & ~allowed;
        string? failure = attempt.RevokedScope != OnecSnapshotScope.None ? OnecRefreshState.AccessRevoked : null;
        if (allowed != OnecSnapshotScope.None)
        {
            // Проверенные строки, указатели и итог фиксируются на сессии, которая держит замок.
            OnecRefreshState.ResolveConfirmed(resolver, protector, setting);
            var source = await db.OnecSources.SingleAsync(s => s.Id == attempt.SourceId, ct);
            foreach (var result in results)
            {
                var resultScope = allowed & ScopeFor(result.Kind);
                if (resultScope == OnecSnapshotScope.None) continue;
                Publish(source, attempt, result, resultScope, now);
                if (result.Error is not null)
                    failure ??= results.Count == 1 ? result.Error : "direction-failed";
            }
        }
        if (failure is not null)
        {
            OnecRefreshState.Finish(attempt, job, OnecAttemptStatus.Failed, failure, now);
            return;
        }
        attempt.Status = OnecAttemptStatus.Succeeded;
        attempt.FinishedAt = now;
        job.Succeed();
    }

    private static OnecSnapshotScope ScopeFor(OnecSnapshotKind kind) => kind switch
    {
        OnecSnapshotKind.Nomenclature => OnecSnapshotScope.Stock | OnecSnapshotScope.WorkTypes,
        OnecSnapshotKind.Projects => OnecSnapshotScope.Projects,
        OnecSnapshotKind.Units => OnecSnapshotScope.Units,
        _ => OnecSnapshotScope.None,
    };

    private void Publish(OnecSource source, OnecAttempt attempt, OnecNomenclatureReader.SnapshotRead result,
        OnecSnapshotScope resultScope, DateTimeOffset now)
    {
        switch (result.Kind)
        {
            case OnecSnapshotKind.Nomenclature: attempt.NomenclatureError = result.Error; break;
            case OnecSnapshotKind.Projects: attempt.ProjectsError = result.Error; break;
            case OnecSnapshotKind.Units: attempt.UnitsError = result.Error; break;
        }
        if (result.Error is not null) return;

        var generation = new OnecGeneration
        {
            Id = Guid.NewGuid(), SourceId = source.Id, PublishedAt = now, Kind = result.Kind,
            PublishedScope = resultScope,
        };
        db.OnecGenerations.Add(generation);
        db.OnecNodes.AddRange(result.Rows.Select(row => new OnecNode
        {
            GenerationId = generation.Id, Kind = row.Kind, RefKey = row.RefKey, ParentKey = row.ParentKey,
            CategoryKey = row.CategoryKey, UnitKey = row.UnitKey, Code = row.Code, Description = row.Description,
            Article = row.Article, DataVersion = row.DataVersion, IsFolder = row.IsFolder, DeletionMark = row.DeletionMark,
            ItemType = row.ItemType, FullDescription = row.FullDescription,
            InternationalAbbreviation = row.InternationalAbbreviation,
            VisibleIn = row.VisibleIn,
        }));
        switch (result.Kind)
        {
            case OnecSnapshotKind.Nomenclature:
                if (resultScope.HasFlag(OnecSnapshotScope.Stock))
                    source.CurrentGenerationId = generation.Id;
                if (resultScope.HasFlag(OnecSnapshotScope.WorkTypes))
                    source.WorkTypesGenerationId = generation.Id;
                attempt.NomenclatureCount = result.Rows.Count(row => row.Kind == OnecEntityKind.Nomenclature &&
                    !row.IsFolder && row.ItemType == UnfODataProfile.Standard.StockValue);
                attempt.CategoryCount = result.Rows.Count(row => row.Kind == OnecEntityKind.Category &&
                    (row.VisibleIn & OnecSnapshotScope.Stock) != 0);
                attempt.UnknownTypeCount = result.Rows.Count(row => row.Kind == OnecEntityKind.Nomenclature &&
                    !row.IsFolder && !IsKnownItemType(row.ItemType));
                break;
            case OnecSnapshotKind.Projects:
                source.ProjectsGenerationId = generation.Id;
                attempt.ProjectCount = result.Rows.Count;
                break;
            case OnecSnapshotKind.Units:
                source.UnitsGenerationId = generation.Id;
                attempt.UnitCount = result.Rows.Count;
                break;
        }
    }

    private static bool IsKnownItemType(string? type) =>
        type == UnfODataProfile.Standard.StockValue || type == UnfODataProfile.Standard.WorkValue ||
        type is "Работа" or "Операция" or "Услуга" or "Набор" or "ПодарочныйСертификат";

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
