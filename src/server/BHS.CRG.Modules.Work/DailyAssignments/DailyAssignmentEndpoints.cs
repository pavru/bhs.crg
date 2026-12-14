using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Access;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal static class DailyAssignmentEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/api/work/daily-assignments").WithTags("Дневные задания");
        group.MapGet("/mine", MineAsync).RequireAuthorization(AppPolicies.Permission(WorkModule.ReportOwn));
        group.MapPut("/credits/reports/{report:guid}/lines/{line:guid}/works/{work:guid}", CreditAsync)
            .RequireAuthorization(AppPolicies.Permission(WorkModule.ReportReview));

        var office = group.MapGroup("/sites").RequireAuthorization(AppPolicies.Permission(WorkModule.Assign));
        office.MapGet("", SitesAsync);
        ExtraAssignmentEndpoints.Map(group);
        AssignmentSiteReportEndpoints.Map(group);
        var changes = office.MapGroup("/{site:guid}");
        changes.MapGet("", SiteAsync);
        changes.MapGet("/catalog/work-types", CatalogAsync);
        changes.MapPut("/source/{schedule:guid}", ChooseSourceAsync);
        changes.MapPut("/employees/{employee:guid}/dates/{date}/manual/{row:guid}", CreateManualAsync);
        changes.MapPut("/manual/{row:guid}", ChangeManualAsync);
        changes.MapPut("/employees/{employee:guid}/dates/{date}/schedule-works/{work:guid}", ChangeScheduledAsync);
    }

    private sealed record SiteChoice(Guid Id, string Name, DateOnly Today);
    private sealed record WorkTypeChoice(Guid Id, string Name, Guid UnitId, string? UnitName);

    private static async Task<IResult> SitesAsync(AssignmentGate gate, IModuleConstructions constructions,
        IModuleClock clock, CancellationToken ct)
    {
        var items = new List<SiteChoice>();
        foreach (var site in (await constructions.ListAsync(ct)).OrderBy(s => s.Name).ThenBy(s => s.Id))
            if (await gate.RefusalAsync(site.Id, ct) is null && await clock.TodayOnSiteAsync(site.Id, ct) is { } today)
                items.Add(new(site.Id, site.Name, today));
        return Results.Ok(new { items });
    }

    private static async Task<IResult> CatalogAsync(Guid site, string? q, AssignmentGate gate,
        IModuleConstructions constructions, IModuleWorkTypes types, CancellationToken ct)
    {
        await gate.EnsureAsync(site, ct);
        _ = await AssignmentEndpoints.SiteAsync(constructions, site, ct);
        return await WorkTypesAsync(q, types, ct);
    }

    internal static async Task<IResult> WorkTypesAsync(string? q, IModuleWorkTypes types, CancellationToken ct)
    {
        const int limit = 100;
        var found = await types.SearchAsync(q?.Trim(), limit + 1, ct);
        var items = found?.Items.Where(t => !t.Archived && t.UnitId is not null).Take(limit)
            .Select(t => new WorkTypeChoice(t.Id, t.DisplayName, t.UnitId!.Value, t.UnitName)).ToArray() ?? [];
        return Results.Ok(new { items, more = found?.Items.Count > limit, reason = found is null ? IModuleWorkTypes.NotSetUp : null });
    }

    private static async Task<IResult> SiteAsync(Guid site, DateOnly? date, IModuleReaders readers, AssignmentGate gate,
        IModuleConstructions constructions, IModuleClock clock, DailyAssignmentReader assignments, CancellationToken ct)
    {
        await gate.EnsureAsync(site, ct);
        var construction = (await constructions.ListAsync(ct)).SingleOrDefault(s => s.Id == site)
            ?? throw new NotFoundException("Стройка не найдена.");
        var day = date ?? await clock.TodayOnSiteAsync(site, ct) ?? throw new NotFoundException("Стройка не найдена.");
        return Results.Ok(await assignments.ReadAsync(await readers.ForRequestAsync(ct), construction, day, null, ct));
    }

    private static async Task<IResult> MineAsync(DateOnly? date, WorkDbContext db, IModuleUser user,
        IModuleEmployees employees, IModuleConstructions constructions, IModuleClock clock, IModuleReaders readers,
        DailyAssignmentReader assignments, CancellationToken ct)
    {
        var (employee, reason) = await WorkAccounts.OfUserAsync(user, employees, ct);
        if (employee is null)
            return Results.Ok(new { reason, items = Array.Empty<DailyAssignmentSiteView>() });

        var sites = await db.Assignments.AsNoTracking().Where(a => a.EmployeeId == employee.Id
                && a.Kind == AssignmentKind.Installer).Select(a => a.ConstructionId)
            .Union(db.DailyAssignmentDecisions.Where(d => d.EmployeeId == employee.Id && !d.IsNonProject).Select(d => d.ConstructionId!.Value))
            .ToListAsync(ct);
        var actor = await readers.ForRequestAsync(ct);
        var items = new List<DailyAssignmentSiteView>();
        foreach (var site in (await constructions.ListAsync(ct)).Where(s => sites.Contains(s.Id)))
        {
            var day = date ?? await clock.TodayOnSiteAsync(site.Id, ct);
            if (day is not { } siteDate)
                continue;
            var view = await assignments.ReadAsync(actor, site, siteDate, employee.Id, ct);
            if (view.Employees.Any(e => e.Assigned || e.Items.Count != 0))
                items.Add(view);
        }

        return Results.Ok(new { items });
    }

    private static async Task<IResult> ChooseSourceAsync(Guid site, Guid schedule, HttpRequest request,
        IModuleReaders readers, DailyAssignmentWriter writer, CancellationToken ct) =>
        Results.Ok(await writer.ChooseSourceAsync(site, schedule,
            SeenVersions.Required(request, "источника заданий"), await readers.ForRequestAsync(ct), ct));

    private static async Task<IResult> CreateManualAsync(Guid site, Guid employee, DateOnly date, Guid row,
        ManualAssignmentRequest body, HttpRequest request, DailyAssignmentWriter writer, CancellationToken ct) =>
        Results.Ok(await writer.CreateManualAsync(site, employee, date, row, body,
            SeenVersions.Required(request, "строки задания"), ct));

    private static async Task<IResult> ChangeManualAsync(Guid site, Guid row, AssignmentDecisionRequest body,
        HttpRequest request, DailyAssignmentWriter writer, CancellationToken ct) =>
        Results.Ok(await writer.ChangeManualAsync(site, row, body, SeenVersions.Required(request, "строки задания"), ct));

    private static async Task<IResult> ChangeScheduledAsync(Guid site, Guid employee, DateOnly date, Guid work,
        AssignmentDecisionRequest body, HttpRequest request, IModuleReaders readers, DailyAssignmentWriter writer,
        CancellationToken ct) =>
        Results.Ok(await writer.ChangeScheduledAsync(site, employee, date, work, body,
            SeenVersions.Required(request, "строки задания"), await readers.ForRequestAsync(ct), ct));

    private static async Task<IResult> CreditAsync(Guid report, Guid line, Guid work, HttpRequest request,
        IModuleReaders readers, ManagerSites sites, DailyAssignmentCredits credits, CancellationToken ct)
    {
        var actor = await readers.ForRequestAsync(ct);
        var viewer = ReportViewer.Of(await sites.ReachAsync(actor, ct));
        return Results.Ok(await credits.RecordAsync(viewer, actor, report, line, work,
            SeenVersions.Required(request, "отчёта"), ct));
    }
}
