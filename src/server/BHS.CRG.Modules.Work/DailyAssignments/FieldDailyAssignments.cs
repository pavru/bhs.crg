using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed class FieldDailyAssignments(
    WorkDbContext db, IModuleEmployees employees, IModuleConstructions constructions, IModuleClock clock,
    DailyAssignmentReader reader, DailyAssignmentProofs proofs, IModuleWorkTypes workTypes)
{
    internal const string Path = "/daily-assignments";

    internal static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet(Path, GetAsync)
            .RequireAuthorization(FieldReportEndpoints.DevicePolicy).RequireRateLimiting("field-exchange");

    private static Task<IResult> GetAsync(DateOnly? date, bool? extraSiteAssignments, HttpContext context, DeviceSessions sessions,
        FieldDailyAssignments assignments, CancellationToken ct) => FieldReportEndpoints.RunAsync(async () =>
    {
        var delivery = FieldReportEndpoints.Viewer(context, sessions, writing: false).FieldDelivery!;
        await delivery.CheckReadAsync(ct);
        if (context.Request.Query.ContainsKey("employeeId"))
            return FieldReportEndpoints.Refusal(400, "invalid-request");
        var snapshot = await assignments.ReadAsync(delivery.Access, date, extraSiteAssignments == true, ct);
        await delivery.CheckReadAsync(ct);
        return Results.Ok(snapshot);
    });

    private async Task<FieldAssignmentSnapshot> ReadAsync(FieldDeviceAccess device, DateOnly? date, bool extra, CancellationToken ct)
    {
        var now = clock.UtcNow();
        var employee = (await employees.GetAsync([device.EmployeeId], ct))?.SingleOrDefault();
        if (employee is null || employee.Archived) return new(now, []);

        var placements = await db.Assignments.AsNoTracking().Where(a => a.EmployeeId == employee.Id
            && a.Kind == AssignmentKind.Installer && (date == null
                || (a.DateFrom <= date && (a.DateTo == null || a.DateTo >= date)))).ToListAsync(ct);
        var extraSites = extra ? await db.DailyAssignmentDecisions.AsNoTracking().Where(d =>
            d.EmployeeId == employee.Id && d.IsExtra && !d.Excluded && (date == null || d.Date == date))
            .Select(d => d.ConstructionId).Distinct().ToListAsync(ct) : [];
        if (placements.Count == 0 && extraSites.Count == 0) return new(now, []);

        var bySite = placements.ToLookup(a => a.ConstructionId);
        var sites = await constructions.ListAsync(ct);
        var result = new List<FieldAssignmentSite>();
        foreach (var site in sites.Where(s => bySite.Contains(s.Id) || extraSites.Contains(s.Id))
                     .OrderBy(s => s.Name).ThenBy(s => s.Id))
        {
            var day = date ?? await clock.SiteDateOfAsync(site.Id, now, ct);
            if (day is not { } siteDate || employee.NotWorkingOn(siteDate) is not null)
                continue;
            await using var tx = extra ? await db.Database.BeginTransactionAsync(ct) : null;
            if (extra) await db.LockDailyAssignmentsAsync(site.Id, ct);

            var assigned = bySite[site.Id].Any(a => a.Covers(siteDate));
            IReadOnlyList<DailyAssignmentRow> rows;
            if (assigned)
            {
                var view = await reader.ReadForFieldAsync(site, siteDate, employee.Id, ct);
                if (view.Employees.SingleOrDefault() is not { Assigned: true } own)
                    continue;
                rows = own.Items;
            }
            else if (extra)
                rows = await reader.ExtraRowsAsync(site, siteDate, employee.Id, ct);
            else
                continue;
            if (!assigned && rows.Count == 0)
                continue;

            var kinds = await AssignmentWorkKind.ReadAsync(workTypes, extra ? rows.Where(row => row.IsExtra).Select(row => row.WorkTypeId) : [], ct);
            var issued = clock.UtcNow();
            issued = issued.AddTicks(-(issued.Ticks % TimeSpan.TicksPerMicrosecond));
            result.Add(new(site.Id, site.Name, siteDate, site.TimeZoneId, rows.Select(row =>
            {
                var canTransfer = row.State == "assigned" && row.ScheduleWorkState is not ("completed" or "pending");
                var extraIssuedAt = extra && row.IsExtra ? issued : (DateTimeOffset?)null;
                return new FieldAssignmentRow(row.Id, row.ScheduleWorkId, row.WorkTypeId, row.SectionId, row.UnitId,
                    row.Name, row.SectionName, row.UnitName, row.PlannedVolume, row.State, row.ScheduleWorkState,
                    canTransfer, canTransfer ? proofs.Issue(device, site.Id, siteDate, row, extraIssuedAt) : null,
                    extra && row.IsExtra, kinds.GetValueOrDefault(row.WorkTypeId));
            }).ToArray(), !assigned));
            if (tx is not null) await tx.CommitAsync(ct);
        }
        return new(now, result);
    }

    private sealed record FieldAssignmentSnapshot(DateTimeOffset SnapshotAt, IReadOnlyList<FieldAssignmentSite> Items);

    private sealed record FieldAssignmentSite(Guid ConstructionId, string Name, DateOnly Date, string TimeZoneId,
        IReadOnlyList<FieldAssignmentRow> Items, bool Restricted);

    private sealed record FieldAssignmentRow(Guid? DailyAssignmentId, Guid? ScheduleWorkId, Guid WorkTypeId,
        Guid? SectionId, Guid UnitId, string Name, string? SectionName, string? UnitName, decimal? PlannedVolume,
        string State, string? ScheduleWorkState, bool CanTransfer, string? AssignmentProof, bool IsExtra,
        AssignmentWorkKind? Kind);
}
