using BHS.CRG.Application.Activity;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Infrastructure.Onec;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Infrastructure.Jobs;

/// <summary>
/// Постановка задач в фон и запрос активных. Создаёт запись Job(Queued) в БД (источник истины) и толкает
/// id в <see cref="JobQueue"/>; выполнение — в <see cref="JobBackgroundService"/> вне HTTP-реквеста.
/// </summary>
public class JobService(AppDbContext db, JobQueue queue, TimeProvider? time = null, IActivityActor? actor = null)
    : IJobService
{
    /// <summary>
    /// Часы постановки — те же, что у служб по расписанию (такт модулей считает срок от <c>CreatedAt</c>,
    /// work-08). Умолчание — часы машины: тестам, создающим службу руками, часы не нужны.
    /// </summary>
    private readonly TimeProvider _time = time ?? TimeProvider.System;

    /// <summary>Код нарушения уникальности в PostgreSQL.</summary>
    private const string UniqueViolation = "23505";

    /// <summary>Индекс «одна активная задача на цель» (issue #900), созданный миграцией.</summary>
    private const string SingleActiveIndex = "ix_jobs_single_active_per_target";

    public async Task<Guid> EnqueueAsync(JobKind kind, Guid userId, Guid targetId, string title, string? payload, CancellationToken ct)
    {
        var job = Stage(kind, userId, targetId, title, payload);
        try
        {
            await db.SaveChangesAsync(ct);
        }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
               { SqlState: UniqueViolation, ConstraintName: SingleActiveIndex })
        {
            // Проиграли гонку: пока мы проверяли «свободно» и вставляли, кто-то поставил свою задачу
            // (issue #900). Отказ тот же по смыслу, что и у проверки перед постановкой, — разница
            // только в том, что его вынесла база, у которой окна между проверкой и записью нет.
            //
            // Ловим ИМЕННО этот индекс, а не любое нарушение уникальности: контекст здесь общий на
            // запрос, и SaveChanges сбрасывает всё, что вызывающий оставил неотправленным. Чужое
            // столкновение, объявленное «задача уже выполняется», увело бы разбирательство в сторону.
            //
            // Исходное исключение уходит внутренним: без него в логе не остаётся ни имени индекса,
            // ни текста базы — а именно они говорят, что и с чем столкнулось.
            //
            // Контекст после неудачного SaveChanges держит непринятую сущность: не отцепив её,
            // следующий SaveChanges в этом же запросе повторил бы ту же вставку и тот же отказ.
            db.Entry(job).State = EntityState.Detached;
            throw new ConflictException("Такая задача по этому объекту уже выполняется.", ex);
        }
        queue.Enqueue(job.Id);
        return job.Id;
    }

    // Сохраняющую транзакцию и сигнал очереди задаёт вызывающий, если у Job есть связанный итог.
    internal Job Stage(JobKind kind, Guid userId, Guid targetId, string title, string? payload)
    {
        // Канал — того, кто ставит, в момент постановки, то есть в запросе (issue #1336, design D3): задача
        // выполняется вне запроса, и узнать канал там уже не у кого. Тестам, создающим службу руками, автор
        // не нужен — тогда канал по заказчику (Job.Create).
        //
        // Внутри задачи с заказчиком канал — её (JobActivityScope), а не «системы» автора действия: дочерняя
        // задача, поставленная работой агента, остаётся работой агента (ревью PR #1997).
        var channel = JobActivityScope.Author?.Channel ?? actor?.Current.Channel;
        var job = Job.Create(kind, userId, targetId, title, payload, _time.GetUtcNow(), channel);
        db.Jobs.Add(job);
        return job;
    }

    public async Task<IReadOnlyList<JobDto>> GetActiveForUserAsync(Guid userId, CancellationToken ct)
    {
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => j.UserId == userId && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running))
            .OrderBy(j => j.CreatedAt)
            .ToListAsync(ct);
        return jobs.Select(Dto).ToList();
    }

    public async Task<JobDto?> GetAsync(Guid jobId, Guid userId, CancellationToken ct)
    {
        // Чужую не отдаём — так же, как CancelAsync: список активных всегда был «мои», и запрос по
        // id не должен оказаться дырой в этом правиле только потому, что id угадывать не принято.
        var job = await db.Jobs.AsNoTracking().FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        return job is null ? null : Dto(job);
    }

    public async Task<JobDto?> GetModuleWorkAsync(Guid jobId, CancellationToken ct)
    {
        // Владельца не спрашиваем (см. интерфейс: задача модуля принадлежит записи, а не человеку),
        // но вид — обязательно: через этот путь читаются ТОЛЬКО работы модулей.
        var job = await db.Jobs.AsNoTracking()
            .FirstOrDefaultAsync(j => j.Id == jobId && j.Kind == JobKind.ModuleWork, ct);
        return job is null ? null : Dto(job);
    }

    public async Task<IReadOnlyList<JobDto>> GetModuleWorksAsync(IReadOnlyCollection<Guid> jobIds, CancellationToken ct)
    {
        if (jobIds.Count == 0) return [];
        var ids = jobIds.ToArray();
        var jobs = await db.Jobs.AsNoTracking()
            .Where(j => ids.Contains(j.Id) && j.Kind == JobKind.ModuleWork)
            .ToListAsync(ct);
        return [.. jobs.Select(Dto)];
    }

    public async Task<JobDto?> GetLatestModuleWorkAsync(Guid targetId, CancellationToken ct)
    {
        var job = await db.Jobs.AsNoTracking()
            .Where(j => j.TargetId == targetId && j.Kind == JobKind.ModuleWork)
            .OrderByDescending(j => j.CreatedAt)
            .FirstOrDefaultAsync(ct);
        return job is null ? null : Dto(job);
    }

    private static JobDto Dto(Job j) => new(
        j.Id, j.Kind.ToString(), j.TargetId, j.Status.ToString(), j.Title, j.Progress, j.CreatedAt,
        j.StartedAt, j.FinishedAt, j.Error);

    public Task<bool> HasActiveForTargetAsync(Guid userId, Guid targetId, CancellationToken ct, params JobKind[] kinds)
        => db.Jobs.AsNoTracking().AnyAsync(j => j.UserId == userId && j.TargetId == targetId
            && (kinds.Length == 0 || kinds.Contains(j.Kind))
            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);

    public Task<bool> HasActiveOfKindAsync(JobKind kind, CancellationToken ct)
        => db.Jobs.AsNoTracking().AnyAsync(j => j.Kind == kind
            && (j.Status == JobStatus.Queued || j.Status == JobStatus.Running), ct);

    public async Task<bool> CancelAsync(Guid jobId, Guid userId, CancellationToken ct)
    {
        var job = await db.Jobs.FirstOrDefaultAsync(j => j.Id == jobId && j.UserId == userId, ct);
        if (job?.Kind == JobKind.OnecNomenclatureRefresh)
        {
            db.Entry(job).State = EntityState.Detached;
            return await OnecRefreshState.CancelAsync(db, jobId, userId, _time.GetUtcNow(), ct);
        }

        if (job is null || !job.TryCancel()) return false; // не найдена/чужая или уже стартовала/завершена
        await db.SaveChangesAsync(ct);
        // id остаётся в очереди — фоновый сервис при извлечении увидит Status != Queued и пропустит.
        return true;
    }
}
