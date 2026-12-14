using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;

namespace BHS.CRG.Modules.Work.NonProject;

internal static class FieldNonProjectEndpoints
{
    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/nonproject").RequireAuthorization(FieldReportEndpoints.DevicePolicy)
            .RequireRateLimiting("field-exchange");
        group.MapGet("/assignments", AssignmentsAsync);
        group.MapGet("/reports", ReportsAsync);
        group.MapGet("/reports/{id:guid}", ReportAsync);
        group.MapPut("/reports/{id:guid}", SaveAsync);
        group.MapPost("/reports/{id:guid}/submit", SubmitAsync);
    }

    private static Task<IResult> AssignmentsAsync(DateOnly? date, HttpContext http, DeviceSessions sessions,
        NonProjectAssignments assignments, NonProjectAssignmentProofs proofs, WorkDbContext db,
        IModuleEmployees employees, IModuleClock clock, CancellationToken ct) => FieldReportEndpoints.RunAsync(async () =>
    {
        var delivery = FieldReportEndpoints.Viewer(http, sessions, writing: false).FieldDelivery!;
        if (http.Request.Query.ContainsKey("employeeId")) return FieldReportEndpoints.Refusal(400, "invalid-request");
        await delivery.CheckReadAsync(ct);
        var day = date ?? await clock.TodayAsync(ct);
        var employee = (await employees.GetAsync([delivery.Access.EmployeeId], ct))?.SingleOrDefault();
        if (employee is null || employee.NotWorkingOn(day) is not null)
            return Results.Ok(new { date = day, items = Array.Empty<object>() });

        await using var tx = await db.Database.BeginTransactionAsync(ct);
        // Либо читатель получил снимок и подтверждение до отмены, либо увидит отмену без подтверждения.
        var candidates = await assignments.OwnRowsAsync(employee.Id, day, ct, tracking: false);
        foreach (var id in candidates.Select(a => a.Id).Order()) await assignments.LockAsync(id, ct);
        var ids = candidates.Select(a => a.Id).ToHashSet();
        var rows = await assignments.OwnRowsAsync(employee.Id, day, ct, tracking: false);
        var items = rows.Where(a => ids.Contains(a.Id)).Select(row => new
        {
            row.Id, row.Date, row.WorkTypeId, row.UnitId, row.Name,
            cancelled = row.Excluded,
            canTransfer = !row.Excluded,
            assignmentProof = row.Excluded ? null : proofs.Issue(delivery.Access, row),
        }).ToArray();
        await delivery.CheckReadAsync(ct);
        await tx.CommitAsync(ct);
        return Results.Ok(new { date = day, items });
    });

    private static Task<IResult> ReportsAsync(long? since, int? limit, HttpContext http, DeviceSessions sessions,
        ReportReads reads, NonProjectReportViews views, CancellationToken ct) => FieldReportEndpoints.RunAsync(async () =>
    {
        var viewer = Viewer(http, sessions, writing: false);
        await viewer.FieldDelivery!.CheckReadAsync(ct);
        var result = await NonProjectReportEndpoints.FeedAsync(viewer, since, limit, reads, views, ct);
        await viewer.FieldDelivery.CheckReadAsync(ct);
        return result;
    });

    private static Task<IResult> ReportAsync(Guid id, HttpContext http, DeviceSessions sessions, ReportReads reads,
        NonProjectReportViews views, CancellationToken ct) => FieldReportEndpoints.RunAsync(async () =>
    {
        var viewer = Viewer(http, sessions, writing: false);
        await viewer.FieldDelivery!.CheckReadAsync(ct);
        var report = await reads.FindAsync(viewer, id, ct);
        if (report is null) return FieldReportEndpoints.Refusal(404, "report-not-found");
        await viewer.FieldDelivery.CheckReadAsync(ct);
        return Results.Ok((await views.ManyAsync([report], ct))[0]);
    });

    private static Task<IResult> SaveAsync(Guid id, NonProjectReportRequest body, HttpContext http, DeviceSessions sessions,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct) => FieldReportEndpoints.RunAsync(async () =>
    {
        try
        {
            return await NonProjectReportWrites.SaveAsync(Viewer(http, sessions, writing: true), id, body, http.Request,
                writer, views, ct);
        }
        catch (ReportKeyTakenException conflict)
        {
            return Results.Conflict(new { reason = "report-key-taken", existingId = conflict.ExistingId });
        }
    });

    private static Task<IResult> SubmitAsync(Guid id, SubmitRequest body, HttpContext http, DeviceSessions sessions,
        NonProjectReportWriter writer, NonProjectReportViews views, CancellationToken ct) => FieldReportEndpoints.RunAsync(() =>
        NonProjectReportWrites.SubmitAsync(Viewer(http, sessions, writing: true), id, body, http.Request, writer, views, ct));

    private static ReportViewer Viewer(HttpContext http, DeviceSessions sessions, bool writing) =>
        FieldReportEndpoints.Viewer(http, sessions, writing) with { IsNonProject = true };
}
