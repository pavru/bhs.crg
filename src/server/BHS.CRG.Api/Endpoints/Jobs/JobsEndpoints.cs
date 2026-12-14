using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.AspNetCore.Authorization;

namespace BHS.CRG.Api.Endpoints.Jobs;

public static class JobsEndpoints
{
    public static void MapJobsEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/jobs").RequireAuthorization();

        // Активные (Queued/Running) фоновые задачи текущего пользователя — источник данных индикатора.
        g.MapGet("/active", async (IJobService svc, AppDbContext db, ClaimsPrincipal user,
            IAuthorizationService authorization, CancellationToken ct) =>
        {
            var jobs = await svc.GetActiveForUserAsync(UserId(user), ct);
            List<JobDto> visible = [];
            foreach (var job in jobs)
                if (await JobAccess.CanReadAsync(job, db, authorization, user, ct))
                    visible.Add(job);
            return Results.Ok(visible);
        });

        // Задача по id — в любом статусе, включая завершившуюся (issue #898). 404 — нет такой или
        // чужая. Список активных отвечает на «что идёт сейчас», этот — на «чем кончилось»: у экрана
        // ответ приносит уведомление, а у того, кто запустил задачу снаружи, уведомлений нет.
        g.MapGet("/{id:guid}", async (Guid id, IJobService svc, AppDbContext db, ClaimsPrincipal user,
            IAuthorizationService authorization, CancellationToken ct) =>
        {
            var job = await svc.GetAsync(id, UserId(user), ct);
            return job is not null && await JobAccess.CanReadAsync(job, db, authorization, user, ct)
                ? Results.Ok(job)
                : Results.NotFound();
        });

        // Отмена задачи из очереди (только Queued; выполняемые добегают). 409 — уже выполняется/завершена.
        g.MapPost("/{id:guid}/cancel", async (Guid id, IJobService svc, AppDbContext db, ClaimsPrincipal user,
            IOnecRefreshAccess access, CancellationToken ct) =>
        {
            var userId = UserId(user);
            var job = await svc.GetAsync(id, userId, ct);
            if (job is not null && JobAccess.IsOnec(job))
            {
                var required = await JobAccess.OnecJobScopeAsync(id, db, ct);
                var permitted = await access.RefreshScopeAsync(userId);
                if (required == OnecSnapshotScope.None || (required & permitted) != required)
                    job = null;
            }
            var cancelled = job is not null && await svc.CancelAsync(id, userId, ct);
            return cancelled
                ? Results.NoContent()
                : Results.Conflict(new { error = "Задачу нельзя отменить — она уже выполняется или завершена." });
        });
    }

    private static Guid UserId(ClaimsPrincipal user)
        => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
}
