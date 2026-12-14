using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Review;
using BHS.CRG.Modules.Work.Access;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Mvc;
using Microsoft.AspNetCore.Routing;

namespace BHS.CRG.Modules.Work.NonProject;

internal static class NonProjectReportEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        var reports = group.MapGroup("/reports");
        NonProjectReportWrites.Map(reports);
        reports.MapGet("", ListAsync).RequireAuthorization(AppPolicies.Permission(WorkModule.ReportOwn));
        reports.MapGet("/catalog/work-types", WorkTypesAsync)
            .RequireAuthorization(AppPolicies.AnyPermission(WorkModule.ReportOwn, WorkModule.NonProjectReview));
        reports.MapGet("/{id:guid}/assignment-links", ActiveAssignmentLinksAsync)
            .RequireAuthorization(AppPolicies.AnyPermission(WorkModule.ReportOwn, WorkModule.NonProjectReview));
        reports.MapGet("/queue", QueueAsync).RequireAuthorization(AppPolicies.Permission(WorkModule.NonProjectReview));
        var read = AppPolicies.AnyPermission(WorkModule.ReportOwn, WorkModule.ReportRead, WorkModule.NonProjectReview);
        reports.MapGet("/{id:guid}", GetAsync).RequireAuthorization(read);
        reports.MapGet("/{id:guid}/journal", JournalAsync).RequireAuthorization(read);
        reports.MapGet("/{id:guid}/versions", VersionsAsync).RequireAuthorization(read);
        reports.MapGet("/{id:guid}/versions/{number:int}", VersionAsync).RequireAuthorization(read);
    }

    private static async Task<IResult> WorkTypesAsync(string? q, [FromQuery] Guid[] id, IModuleWorkTypes types, CancellationToken ct)
    {
        if (id.Length == 0) return await DailyAssignments.DailyAssignmentEndpoints.WorkTypesAsync(q, types, ct);
        if (id.Length > 100) return Results.BadRequest(new { error = "Запросите не более 100 видов работ." });

        var found = await types.GetAsync(id.Distinct().ToArray(), ct);
        if (found is null) throw new InvalidRequestException(IModuleWorkTypes.NotSetUp);
        var items = found.Where(t => !t.Archived && t.UnitId is not null)
            .Select(t => new { t.Id, Name = t.DisplayName, t.UnitId, t.UnitName });
        return Results.Ok(new { items });
    }

    private static async Task<IResult> ActiveAssignmentLinksAsync(Guid id, [FromQuery] string version, [FromQuery] Guid[] assignmentId,
        IModuleUser user, IModuleEmployees employees, ReportReads reads, WorkDbContext db, NonProjectAssignments assignments, CancellationToken ct)
    {
        if (assignmentId.Length > 100) throw new InvalidRequestException("Запросите не более 100 заданий.");
        var viewer = await user.HasAsync(WorkModule.NonProjectReview, ct)
            ? await ReaderAsync(user, employees, ct) : await OwnerAsync(user, employees, ct);
        if (await reads.FindAsync(viewer, id, ct) is not { } report || !ReportReads.ContentVisible(report, viewer, user.Id))
            throw NotFound();

        // Дата проверки принадлежит той же версии, которую сверяет пользователь.
        if (version != db.VersionOf(report))
            return Results.Conflict(new { code = "version-conflict", error = ReportDesk.Stale });
        var items = assignmentId.Length == 0 ? [] : await assignments.ActiveForReportAsync(report.EmployeeId, report.Date, assignmentId, ct);
        return Results.Ok(new { items });
    }

    private static async Task<IResult> ListAsync(
        long? since, int? limit, IModuleUser user, IModuleEmployees employees, ReportReads reads, NonProjectReportViews views,
        CancellationToken ct)
    {
        var viewer = await OwnerAsync(user, employees, ct);
        return await FeedAsync(viewer, since, limit, reads, views, ct);
    }

    internal static async Task<IResult> FeedAsync(
        ReportViewer viewer, long? since, int? limit, ReportReads reads, NonProjectReportViews views, CancellationToken ct)
    {
        var after = since ?? 0;
        var take = limit ?? ReportEndpoints.DefaultLimit;
        if (after < 0 || take is < 1 or > ReportEndpoints.MaxLimit)
            throw new InvalidRequestException("Укажите неотрицательный курсор и предел выдачи от 1 до 500.");
        var feed = await reads.SinceAsync(viewer, after, take, ct);
        var items = await views.ManyAsync(feed.Items, ct, feed.Versions);
        return Results.Ok(new { items, feed.Deleted, feed.Cursor, feed.More });
    }

    private static async Task<IResult> GetAsync(Guid id, bool? includeVersions, IModuleUser user, IModuleEmployees employees,
        ReportReads reads, NonProjectReportViews views, ReportPeriods periods, CancellationToken ct)
    {
        var viewer = await ReaderAsync(user, employees, ct);
        if (await reads.FindAsync(viewer, id, ct) is not { } report || !ReportReads.ContentVisible(report, viewer, user.Id))
            throw NotFound();
        var view = (await views.ManyAsync([report], ct))[0];
        if (includeVersions != true) return Results.Ok(view);
        return Results.Ok(new { report = view, history = await ReadHistoryAsync(report, viewer, user.Id, reads, periods, ct) });
    }

    private static async Task<IResult> JournalAsync(Guid id, IModuleUser user, IModuleEmployees employees,
        ReportReads reads, NonProjectReportViews views, CancellationToken ct)
    {
        var viewer = await ReaderAsync(user, employees, ct);
        var entries = await reads.JournalAsync(viewer, user.Id, id, ct) ?? throw NotFound();
        return Results.Ok(new { items = await views.JournalAsync(entries, ct) });
    }

    private static async Task<IResult> VersionsAsync(Guid id, IModuleUser user, IModuleEmployees employees,
        ReportReads reads, ReportPeriods periods, CancellationToken ct)
    {
        var viewer = await ReaderAsync(user, employees, ct);
        if (await reads.FindAsync(viewer, id, ct) is not { } report || !ReportReads.ContentVisible(report, viewer, user.Id))
            throw NotFound();
        return Results.Ok(await ReadHistoryAsync(report, viewer, user.Id, reads, periods, ct));
    }

    private sealed record VersionHistory(IReadOnlyList<ReportVersionDto> Items, int? AtClosingVersion);

    private static async Task<VersionHistory> ReadHistoryAsync(Report report, ReportViewer viewer, Guid? userId,
        ReportReads reads, ReportPeriods periods, CancellationToken ct)
    {
        var versions = await reads.VersionListsAsync(viewer, userId, [report], ct);
        int? atClosingVersion = null;
        if (await periods.ClosingAsync(report, ct) is { } closing)
            atClosingVersion = (await reads.VersionAtClosingAsync(viewer, userId, report.Id, report.CurrentVersion, closing.Id, ct))
                ?.Number ?? report.CurrentVersion;
        return new(versions.GetValueOrDefault(report.Id) ?? [], atClosingVersion);
    }

    private static async Task<IResult> VersionAsync(Guid id, int number, IModuleUser user, IModuleEmployees employees,
        ReportReads reads, CancellationToken ct)
    {
        var viewer = await ReaderAsync(user, employees, ct);
        var version = await reads.VersionAsync(viewer, user.Id, id, number, ct) ?? throw NotFound();
        return Results.Content(version.Content, System.Net.Mime.MediaTypeNames.Application.Json);
    }

    private static async Task<IResult> QueueAsync(int? offset, int? limit, bool? closedPeriod, bool? corrected,
        IModuleUser user, ReportReads reads, NonProjectReportViews views, ReportPeriods periods, CancellationToken ct)
    {
        var skip = offset ?? 0;
        var take = limit ?? ReviewQueue.DefaultLimit;
        if (skip < 0 || take is < 1 or > ReviewQueue.MaxLimit)
            throw new InvalidRequestException($"Укажите неотрицательный сдвиг и предел выдачи от 1 до {ReviewQueue.MaxLimit}.");
        var closed = (await periods.CurrentAsync(ct)).ClosedThrough(new PeriodContour.Company());
        var viewer = ReportViewer.Of(ModuleReach.All) with { IsNonProject = true };
        var history = closedPeriod == true || corrected == true;
        var reports = history
            ? await reads.NonProjectHistoryAsync(viewer, user.Id, closed, corrected == true, skip, take + 1, ct)
            : await reads.NonProjectQueueAsync(viewer, user.Id, closed, skip, take + 1, ct);
        var counts = new Dictionary<string, int>();
        if (!history)
            counts[ReviewMarks.AcceptedChanged] = await reads.NonProjectChangedCountAsync(viewer, user.Id, closed, ct);
        return Results.Ok(new { items = await views.ManyAsync(reports.Take(take).ToArray(), ct), more = reports.Count > take, counts });
    }

    private static async Task<ReportViewer> ReaderAsync(IModuleUser user, IModuleEmployees employees, CancellationToken ct)
    {
        var wide = await user.HasAsync(WorkModule.ReportRead, ct) || await user.HasAsync(WorkModule.NonProjectReview, ct);
        if (!wide) return await OwnerAsync(user, employees, ct);
        var (employee, _) = await WorkAccounts.OfUserAsync(user, employees, ct);
        return ReportViewer.Of(ModuleReach.All, employee?.Id) with { IsNonProject = true };
    }

    internal static async Task<ReportViewer> OwnerAsync(IModuleUser user, IModuleEmployees employees, CancellationToken ct) =>
        ReportViewer.Own(await ReportEndpoints.MeAsync(user, employees, ct)) with { IsNonProject = true };

    private static NotFoundException NotFound() => new("Внепроектный отчёт не найден.");
}
