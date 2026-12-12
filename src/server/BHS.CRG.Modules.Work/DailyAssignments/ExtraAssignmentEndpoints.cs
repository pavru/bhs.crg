using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal static class ExtraAssignmentEndpoints
{
    internal static void Map(RouteGroupBuilder group)
    {
        var office = group.MapGroup("/extra-sites")
            .RequireAuthorization(AppPolicies.AnyPermission(WorkModule.Assign, WorkModule.DailyAssignmentAll));
        office.MapGet("", SitesAsync);
        var site = office.MapGroup("/{site:guid}");
        site.MapGet("", SiteAsync);
        site.MapGet("/candidates", CandidatesAsync);
        site.MapGet("/catalog/work-types", CatalogAsync);
        site.MapPut("/employees/{employee:guid}/dates/{date}/manual/{row:guid}", CreateAsync);
        site.MapPut("/manual/{row:guid}", ChangeAsync);
    }

    private sealed record SiteChoice(Guid Id, string Name, DateOnly Today);
    private sealed record Candidate(Guid EmployeeId, string Name, string? PersonnelNumber, bool Assigned);

    private static async Task<IResult> SitesAsync(ExtraAssignmentGate gate, IModuleConstructions constructions,
        IModuleClock clock, CancellationToken ct)
    {
        var items = new List<SiteChoice>();
        foreach (var site in (await constructions.ListAsync(ct)).OrderBy(s => s.Name).ThenBy(s => s.Id))
            if (await gate.RefusalAsync(site.Id, ct) is null && await clock.TodayOnSiteAsync(site.Id, ct) is { } today)
                items.Add(new(site.Id, site.Name, today));
        return Results.Ok(new { items });
    }

    private static async Task<IResult> SiteAsync(Guid site, DateOnly? date, ExtraAssignmentGate gate,
        IModuleConstructions constructions, IModuleClock clock, DailyAssignmentReader reader, CancellationToken ct)
    {
        await gate.EnsureAsync(site, ct);
        var construction = await AssignmentEndpoints.SiteAsync(constructions, site, ct);
        var day = date ?? await clock.TodayOnSiteAsync(site, ct) ?? throw new NotFoundException("Стройка не найдена.");
        return Results.Ok(await reader.ReadExtraAsync(construction, day, ct));
    }

    private static async Task<IResult> CatalogAsync(Guid site, string? q, ExtraAssignmentGate gate,
        IModuleConstructions constructions, IModuleWorkTypes types, CancellationToken ct)
    {
        await gate.EnsureAsync(site, ct);
        _ = await AssignmentEndpoints.SiteAsync(constructions, site, ct);
        return await DailyAssignmentEndpoints.WorkTypesAsync(q, types, ct);
    }

    private static async Task<IResult> CandidatesAsync(Guid site, DateOnly date, string? q, ExtraAssignmentGate gate,
        IModuleConstructions constructions, IModuleEmployees employees, WorkDbContext db, CancellationToken ct)
    {
        await gate.EnsureAsync(site, ct);
        _ = await AssignmentEndpoints.SiteAsync(constructions, site, ct);
        const int limit = AssignmentBulkEndpoints.Max;
        if (await employees.SearchAsync(q?.Trim(), date, limit + 1, ct) is not { } found)
            return AssignmentRules.DirectoryMissing();

        var eligible = found.Items.Where(e => AssignmentRules.Unfit(e, AssignmentKind.Installer, date, date) is null)
            .Take(limit).ToArray();
        var ids = eligible.Select(e => e.Id).ToArray();
        var assigned = (await db.Assignments.AsNoTracking().Where(a => a.ConstructionId == site
                && a.Kind == AssignmentKind.Installer && a.DateFrom <= date && (a.DateTo == null || a.DateTo >= date)
                && ids.Contains(a.EmployeeId)).Select(a => a.EmployeeId).ToListAsync(ct))
            .ToHashSet();
        var items = eligible.Select(e => new Candidate(e.Id, e.FullName, e.PersonnelNumber, assigned.Contains(e.Id)));
        return Results.Ok(new { items, more = found.Items.Count > limit });
    }

    private static async Task<IResult> CreateAsync(Guid site, Guid employee, DateOnly date, Guid row,
        ManualAssignmentRequest body, HttpRequest request, DailyAssignmentWriter writer, CancellationToken ct) =>
        Results.Ok(await writer.CreateManualAsync(site, employee, date, row, body,
            SeenVersions.Required(request, "строки задания"), ct, extra: true));

    private static async Task<IResult> ChangeAsync(Guid site, Guid row,
        AssignmentDecisionRequest body, HttpRequest request, DailyAssignmentWriter writer, CancellationToken ct) =>
        Results.Ok(await writer.ChangeManualAsync(site, row, body,
            SeenVersions.Required(request, "строки задания"), ct, extra: true));
}
