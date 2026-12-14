using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Review;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BHS.CRG.Modules.Work.NonProject;

internal static class NonProjectReportWrites
{
    internal static void Map(RouteGroupBuilder reports)
    {
        var own = reports.MapGroup("").RequireAuthorization(AppPolicies.Permission(WorkModule.ReportOwn));
        own.MapPut("/{id:guid}", SaveOwnAsync);
        own.MapPost("/{id:guid}/submit", SubmitOwnAsync);
        var review = reports.MapGroup("").RequireAuthorization(AppPolicies.Permission(WorkModule.NonProjectReview));
        review.MapPost("/{id:guid}/accept", AcceptAsync);
        review.MapPost("/{id:guid}/return", ReturnAsync);
        review.MapPost("/{id:guid}/correction", CorrectAsync);
    }

    private static Task<IResult> SaveOwnAsync(Guid id, NonProjectReportRequest body, HttpRequest http,
        IModuleUser user, IModuleEmployees employees, NonProjectReportWriter writer, NonProjectReportViews views,
        CancellationToken ct) => RunLineWriteAsync(async () =>
        {
            var owner = await NonProjectReportEndpoints.OwnerAsync(user, employees, ct);
            try
            {
                return await SaveAsync(owner, id, body, http, writer, views, ct);
            }
            catch (ReportVersionConflictException stale)
            {
                // Первый ответ мог потеряться. Клиент ещё не знает, что его отчёт уже создан.
                return Results.Conflict(new { code = "version-conflict", error = stale.Message, existingId = id });
            }
        });

    internal static async Task<IResult> SaveAsync(ReportViewer viewer, Guid id, NonProjectReportRequest body, HttpRequest http,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct)
    {
        var (report, created, replay) = await writer.SaveAsync(viewer, id, body, SeenVersions.Required(http, "отчёта"), ct);
        // Тело всегда текущее. Для следующей офлайн-правки нужна версия именно подтверждённой операции.
        var view = (await views.ManyAsync([report], ct))[0] with { Replayed = replay != null, AppliedVersion = replay?.Version };
        return created ? Results.Created($"{http.Path}", view) : Results.Ok(view);
    }

    private static Task<IResult> SubmitOwnAsync(Guid id, SubmitRequest? body, HttpRequest http,
        IModuleUser user, IModuleEmployees employees, NonProjectReportWriter writer, NonProjectReportViews views,
        CancellationToken ct) => ReportRefusals.RunAsync(async () =>
        await SubmitAsync(await NonProjectReportEndpoints.OwnerAsync(user, employees, ct), id, body, http, writer, views, ct));

    internal static async Task<IResult> SubmitAsync(ReportViewer viewer, Guid id, SubmitRequest? body, HttpRequest http,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct)
    {
        var (report, replayed, appliedVersion) = await writer.SubmitAsync(viewer, id, body, SeenVersions.Required(http, "отчёта"), ct);
        return Results.Ok((await views.ManyAsync([report], ct))[0] with { Replayed = replayed, AppliedVersion = appliedVersion });
    }

    private static Task<IResult> AcceptAsync(Guid id, AcceptRequest? body, HttpRequest http,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct) =>
        DecideAsync(id, true, null, body?.ChangeId, body?.DeviceTime, http, writer, views, ct);

    private static Task<IResult> ReturnAsync(Guid id, ReturnRequest? body, HttpRequest http,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct) =>
        DecideAsync(id, false, body?.Comment, body?.ChangeId, body?.DeviceTime, http, writer, views, ct);

    private static Task<IResult> CorrectAsync(Guid id, NonProjectCorrectionRequest body, HttpRequest http,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct) =>
        RunLineWriteAsync(async () =>
        {
            var viewer = ReportViewer.Of(ModuleReach.All) with { IsNonProject = true };
            var report = await writer.CorrectAsync(viewer, id, body, SeenVersions.Required(http, "отчёта"), ct);
            return Results.Ok((await views.ManyAsync([report], ct))[0]);
        });

    private static Task<IResult> RunLineWriteAsync(Func<Task<IResult>> write) => ReportRefusals.RunAsync(async () =>
    {
        try
        {
            return await write();
        }
        catch (NonProjectAssignmentCancelledException cancelled)
        {
            return Results.BadRequest(new { code = "assignment-cancelled", error = cancelled.Message });
        }
    });

    private static Task<IResult> DecideAsync(Guid id, bool accept, string? comment, Guid? changeId, DateTimeOffset? deviceTime,
        HttpRequest http, NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct) =>
        ReportRefusals.RunAsync(async () =>
        {
            var viewer = ReportViewer.Of(ModuleReach.All) with { IsNonProject = true };
            var (report, replayed) = await writer.DecideAsync(viewer, id, accept, comment, changeId, deviceTime,
                SeenVersions.Required(http, "отчёта"), ct);
            return Results.Ok((await views.ManyAsync([report], ct))[0] with { Replayed = replayed });
        });
}
