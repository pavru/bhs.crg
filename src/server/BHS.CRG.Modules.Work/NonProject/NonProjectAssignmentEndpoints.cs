using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BHS.CRG.Modules.Work.NonProject;

internal static class NonProjectAssignmentEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        var assignments = group.MapGroup("/assignments");
        assignments.MapGet("/mine", MineAsync).RequireAuthorization(AppPolicies.Permission(WorkModule.ReportOwn));

        var office = assignments.MapGroup("").RequireAuthorization(AppPolicies.Permission(WorkModule.NonProjectAssign));
        office.MapGet("", OfficeAsync);
        office.MapGet("/candidates", CandidatesAsync);
        office.MapGet("/catalog/work-types", DailyAssignmentEndpoints.WorkTypesAsync);
        office.MapPut("/{id:guid}", IssueAsync);
        office.MapPost("/{id:guid}/cancel", CancelAsync);
        office.MapPost("/{id:guid}/replace", ReplaceAsync);
    }

    private static async Task<IResult> OfficeAsync(
        DateOnly? date, IModuleClock clock, NonProjectAssignments assignments, CancellationToken ct)
    {
        var day = date ?? await clock.TodayAsync(ct);
        return Results.Ok(new { date = day, items = await assignments.OfficeAsync(day, ct) });
    }

    private static async Task<IResult> MineAsync(DateOnly? date, IModuleClock clock,
        IModuleUser user, IModuleEmployees employees, NonProjectAssignments assignments, CancellationToken ct)
    {
        var employee = await ReportEndpoints.MeAsync(user, employees, ct);
        var day = date ?? await clock.TodayAsync(ct);
        return Results.Ok(new { date = day, items = await assignments.OwnAsync(employee, day, ct) });
    }

    private static async Task<IResult> CandidatesAsync(
        DateOnly date, string? q, IModuleEmployees employees, CancellationToken ct)
    {
        const int limit = AssignmentBulkEndpoints.Max;
        if (await employees.SearchAsync(q?.Trim(), date, limit + 1, ct) is not { } found)
            return AssignmentRules.DirectoryMissing();

        var items = found.Items.Where(e => AssignmentRules.Unfit(e, AssignmentKind.Installer, date, date) is null)
            .Take(limit).Select(e => new { employeeId = e.Id, name = e.FullName, e.PersonnelNumber });
        return Results.Ok(new { items, more = found.Items.Count > limit });
    }

    private static async Task<IResult> IssueAsync(Guid id, NonProjectAssignmentInput body, HttpRequest request,
        NonProjectAssignments assignments, CancellationToken ct) =>
        Results.Ok(await assignments.IssueAsync(id, body, SeenVersions.Required(request, "задания"), ct));

    private static async Task<IResult> CancelAsync(Guid id, HttpRequest request,
        NonProjectAssignments assignments, CancellationToken ct) =>
        Results.Ok(await assignments.CancelAsync(id, SeenVersions.Required(request, "задания"), ct));

    private static async Task<IResult> ReplaceAsync(Guid id, NonProjectAssignmentReplacement body, HttpRequest request,
        NonProjectAssignments assignments, CancellationToken ct) =>
        Results.Ok(await assignments.ReplaceAsync(id, body, SeenVersions.Required(request, "задания"), ct));
}
