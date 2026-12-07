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
    DailyAssignmentReader reader, DailyAssignmentProofs proofs)
{
    internal const string Path = "/daily-assignments";

    internal static void Map(IEndpointRouteBuilder endpoints) =>
        endpoints.MapGet(Path, GetAsync)
            .RequireAuthorization(FieldReportEndpoints.DevicePolicy).RequireRateLimiting("field-exchange");

    private static Task<IResult> GetAsync(DateOnly? date, HttpContext context, DeviceSessions sessions,
        FieldDailyAssignments assignments, CancellationToken ct) => FieldReportEndpoints.RunAsync(async () =>
    {
        var delivery = FieldReportEndpoints.Viewer(context, sessions, writing: false).FieldDelivery!;
        await delivery.CheckReadAsync(ct);
        if (context.Request.Query.ContainsKey("employeeId"))
            return FieldReportEndpoints.Refusal(400, "invalid-request");
        var snapshot = await assignments.ReadAsync(delivery.Access, date, ct);
        await delivery.CheckReadAsync(ct);
        return Results.Ok(snapshot);
    });

    private async Task<FieldAssignmentSnapshot> ReadAsync(FieldDeviceAccess device, DateOnly? date, CancellationToken ct)
    {
        var now = clock.UtcNow();
        var employee = (await employees.GetAsync([device.EmployeeId], ct))?.SingleOrDefault();
        if (employee is null || employee.Archived) return new(now, []);

        var placements = await db.Assignments.AsNoTracking().Where(a => a.EmployeeId == employee.Id
            && a.Kind == AssignmentKind.Installer && (date == null
                || (a.DateFrom <= date && (a.DateTo == null || a.DateTo >= date)))).ToListAsync(ct);
        if (placements.Count == 0) return new(now, []);

        var bySite = placements.ToLookup(a => a.ConstructionId);
        var sites = await constructions.ListAsync(ct);
        var result = new List<FieldAssignmentSite>();
        foreach (var site in sites.Where(s => bySite.Contains(s.Id)).OrderBy(s => s.Name).ThenBy(s => s.Id))
        {
            var day = date ?? await clock.SiteDateOfAsync(site.Id, now, ct);
            if (day is not { } siteDate || employee.NotWorkingOn(siteDate) is not null
                || !bySite[site.Id].Any(a => a.Covers(siteDate)))
                continue;

            var view = await reader.ReadForFieldAsync(site, siteDate, employee.Id, ct);
            if (view.Employees.SingleOrDefault() is not { Assigned: true } own)
                continue;
            result.Add(new(site.Id, site.Name, siteDate, site.TimeZoneId, own.Items.Select(row =>
            {
                var canTransfer = row.State == "assigned" && row.ScheduleWorkState is not ("completed" or "pending");
                return new FieldAssignmentRow(row.Id, row.ScheduleWorkId, row.WorkTypeId, row.SectionId, row.UnitId,
                    row.Name, row.SectionName, row.UnitName, row.PlannedVolume, row.State, row.ScheduleWorkState,
                    canTransfer, canTransfer ? proofs.Issue(device, site.Id, siteDate, row) : null);
            }).ToArray()));
        }
        return new(now, result);
    }

    private sealed record FieldAssignmentSnapshot(DateTimeOffset SnapshotAt, IReadOnlyList<FieldAssignmentSite> Items);

    private sealed record FieldAssignmentSite(Guid ConstructionId, string Name, DateOnly Date, string TimeZoneId,
        IReadOnlyList<FieldAssignmentRow> Items);

    private sealed record FieldAssignmentRow(Guid? DailyAssignmentId, Guid? ScheduleWorkId, Guid WorkTypeId,
        Guid? SectionId, Guid UnitId, string Name, string? SectionName, string? UnitName, decimal? PlannedVolume,
        string State, string? ScheduleWorkState, bool CanTransfer, string? AssignmentProof);
}
