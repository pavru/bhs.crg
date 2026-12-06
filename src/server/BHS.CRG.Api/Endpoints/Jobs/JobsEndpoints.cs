using System.Security.Claims;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Jobs;
using BHS.CRG.Modules;
using Microsoft.AspNetCore.Authorization;

namespace BHS.CRG.Api.Endpoints.Jobs;

public static class JobsEndpoints
{
    public static void MapJobsEndpoints(this IEndpointRouteBuilder app)
    {
        var g = app.MapGroup("/api/jobs").RequireAuthorization();

        // Активные (Queued/Running) фоновые задачи текущего пользователя — источник данных индикатора.
        g.MapGet("/active", async (IJobService svc, ClaimsPrincipal user, IAuthorizationService authorization, CancellationToken ct) =>
        {
            var jobs = await svc.GetActiveForUserAsync(UserId(user), ct);
            if (!jobs.Any(JobAccess.IsOnec) || await JobAccess.CanReadOnecAsync(authorization, user))
                return Results.Ok(jobs);
            return Results.Ok(jobs.Where(job => !JobAccess.IsOnec(job)).ToArray());
        });

        // Задача по id — в любом статусе, включая завершившуюся (issue #898). 404 — нет такой или
        // чужая. Список активных отвечает на «что идёт сейчас», этот — на «чем кончилось»: у экрана
        // ответ приносит уведомление, а у того, кто запустил задачу снаружи, уведомлений нет.
        g.MapGet("/{id:guid}", async (Guid id, IJobService svc, ClaimsPrincipal user,
            IAuthorizationService authorization, CancellationToken ct) =>
        {
            var job = await svc.GetAsync(id, UserId(user), ct);
            return job is not null && await JobAccess.CanReadAsync(job, authorization, user)
                ? Results.Ok(job)
                : Results.NotFound();
        });

        // Отмена задачи из очереди (только Queued; выполняемые добегают). 409 — уже выполняется/завершена.
        g.MapPost("/{id:guid}/cancel", async (Guid id, IJobService svc, ClaimsPrincipal user,
            IAuthorizationService authorization, CancellationToken ct) =>
        {
            var userId = UserId(user);
            var job = await svc.GetAsync(id, userId, ct);
            var cancelled = job is not null && (!JobAccess.IsOnec(job) ||
                (await authorization.AuthorizeAsync(user, AppPolicies.Permission(CorePermissions.OnecNomenclatureRefresh))).Succeeded) &&
                await svc.CancelAsync(id, userId, ct);
            return cancelled
                ? Results.NoContent()
                : Results.Conflict(new { error = "Задачу нельзя отменить — она уже выполняется или завершена." });
        });
    }

    private static Guid UserId(ClaimsPrincipal user)
        => Guid.Parse(user.FindFirstValue(ClaimTypes.NameIdentifier) ?? user.FindFirstValue("sub")!);
}
