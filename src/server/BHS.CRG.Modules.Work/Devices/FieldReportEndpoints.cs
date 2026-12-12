using System.Globalization;
using System.Text.Json;
using System.Text.Json.Serialization;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.DailyAssignments;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Photos;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Submission;
using BHS.CRG.Modules.Work.Unlisted;
using Microsoft.AspNetCore.Builder;
using Microsoft.AspNetCore.Http;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Modules.Work.Devices;

internal static class FieldReportEndpoints
{
    internal const string Path = "/api/field/v1/reports";
    internal const string AssignmentPath = "/api/field/v1/assignment-reports";
    internal const string DevicePolicy = "field-device-own-report";
    private sealed class AssignmentWrite;

    internal static void Map(IEndpointRouteBuilder endpoints)
    {
        var group = endpoints.MapGroup("/reports")
            .RequireAuthorization(DevicePolicy)
            .RequireRateLimiting("field-exchange");
        group.MapGet("", ListAsync);
        group.MapGet("/{id:guid}", GetAsync);
        group.MapPost("", CreateAsync);
        group.MapPut("/{id:guid}", ChangeAsync);
        group.MapPost("/{id:guid}/submit", SubmitAsync);
        group.MapPut("/{id:guid}/lines/{lineId:guid}/photos/{photoId:guid}", ReceivePhotoAsync);
        group.MapGet("/photo-limits", PhotoLimitsAsync);

        var assignments = endpoints.MapGroup("/assignment-reports")
            .RequireAuthorization(DevicePolicy).RequireRateLimiting("field-exchange")
            .WithMetadata(new AssignmentWrite());
        assignments.MapPost("", CreateAsync);
        assignments.MapPut("/{id:guid}", ChangeAsync);
        assignments.MapPost("/extra", CreateAsync);
        assignments.MapPut("/extra/{id:guid}", ChangeAsync);
    }

    private static Task<IResult> ReceivePhotoAsync(Guid id, Guid lineId, Guid photoId, HttpContext context,
        DeviceSessions sessions, FieldPhotos photos, CancellationToken ct) => RunAsync(() =>
        photos.ReceiveAsync(Viewer(context, sessions, writing: true), id, lineId, photoId, context.Request.Body, ct));

    private static Task<IResult> PhotoLimitsAsync(HttpContext context, DeviceSessions sessions, IModuleSettings settings,
        CancellationToken ct) => RunAsync(async () =>
    {
        await Viewer(context, sessions, writing: false).FieldDelivery!.CheckReadAsync(ct);
        return await PhotoEndpoints.LimitsAsync(settings, ct);
    });

    private static Task<IResult> ListAsync(long? since, int? limit, HttpContext context,
        DeviceSessions sessions, FieldReportFeed feed, CancellationToken ct) => RunAsync(async () =>
    {
        var viewer = Viewer(context, sessions, writing: false);
        var after = since ?? 0;
        var take = limit ?? ReportEndpoints.DefaultLimit;
        if (after < 0 || take is < 1 or > ReportEndpoints.MaxLimit)
            return Refusal(400, "invalid-request");

        return Results.Ok(await feed.ListAsync(viewer, after, take, ct));
    });

    private static Task<IResult> GetAsync(Guid id, HttpContext context, DeviceSessions sessions,
        ReportHistory history, UnlistedDelivery unlisted, CancellationToken ct) => RunAsync(async () =>
    {
        var viewer = Viewer(context, sessions, writing: false);
        return await unlisted.GetAsync(viewer, id, ct)
            ?? Results.Ok(FieldReportBody.Of(await history.GetAsync(viewer, id, null, ct)));
    });

    private static Task<IResult> CreateAsync(ReportRequest body, HttpContext context, DeviceSessions sessions,
        ReportDesk desk, ReportReads reads, UnlistedDelivery unlisted, DailyAssignmentProofs proofs,
        CancellationToken ct) => RunAsync(async () =>
    {
        var viewer = Viewer(context, sessions, writing: true);
        CheckAssignmentRoute(viewer, body);
        if (UsesExtraProof(viewer, body, proofs))
        {
            if (SeenVersions.Required(context.Request, "отчёта") != "0")
                throw new ReportVersionConflictException();
            viewer = viewer with { ExtraAssignmentWrite = true };
        }
        var me = viewer.EmployeeId!.Value;
        if (body.BoundSourceId is not null) return Refusal(400, "invalid-request");
        if (body.EmployeeId is { } employee && employee != me) return Refusal(400, "invalid-request");
        if (body.UnlistedSiteName is not null) return await unlisted.CreateAsync(viewer, body, ct);
        return await WithKeyConflictAsync(viewer, reads, () => desk.CreateAsync(Path, viewer, me, body, enteredBy: null, ct), ct);
    });

    private static Task<IResult> ChangeAsync(Guid id, ReportRequest body, HttpContext context, DeviceSessions sessions,
        ReportDesk desk, ReportReads reads, UnlistedDelivery unlisted, DailyAssignmentProofs proofs,
        CancellationToken ct) => RunAsync(async () =>
    {
        var viewer = Viewer(context, sessions, writing: true);
        CheckAssignmentRoute(viewer, body);
        if (UsesExtraProof(viewer, body, proofs))
            viewer = viewer with { ExtraAssignmentWrite = true };
        if (!viewer.FieldDelivery!.AssignmentWrite && body.BoundSourceId is null
            && await unlisted.EditAsync(viewer, id, body, context.Request, ct) is { } result)
            return result;
        return await WithKeyConflictAsync(viewer, reads, () => desk.ChangeAsync(viewer, id, body, context.Request, ct), ct);
    });

    private static bool UsesExtraProof(ReportViewer viewer, ReportRequest body, DailyAssignmentProofs proofs) =>
        viewer.FieldDelivery!.AssignmentWrite && body.Lines?.Any(line =>
            line.AssignmentProof is { } proof && proofs.Read(proof).ExtraIssuedAt is not null) == true;

    private static void CheckAssignmentRoute(ReportViewer viewer, ReportRequest body)
    {
        var assignmentWrite = viewer.FieldDelivery!.AssignmentWrite;
        if ((body.Lines?.Any(line => line.NamesAssignment) == true) != assignmentWrite
            || (assignmentWrite && (body.UnlistedSiteName is not null || body.BoundSourceId is not null)))
            throw DailyAssignmentProofs.Invalid();
    }

    private static async Task<IResult> WithKeyConflictAsync(
        ReportViewer viewer, ReportReads reads, Func<Task<IResult>> write, CancellationToken ct)
    {
        try
        {
            return await write();
        }
        catch (ReportKeyTakenException taken)
        {
            var existing = await reads.FindAsync(viewer, taken.ExistingId, ct);
            return Results.Conflict(new
            {
                reason = existing?.EnteredByUserId is null ? "report-key-taken" : "manager-report-conflict",
                existingId = taken.ExistingId,
            });
        }
    }

    private static Task<IResult> SubmitAsync(Guid id, SubmitRequest body, HttpContext context, DeviceSessions sessions,
        ReportDesk desk, UnlistedDelivery unlisted, CancellationToken ct) => RunAsync(async () =>
    {
        var viewer = Viewer(context, sessions, writing: true);
        return await unlisted.SubmitAsync(viewer, id, body, context.Request, ct)
            ?? await desk.SubmitAsync(viewer, id, body, context.Request, ct);
    });

    internal static ReportViewer Viewer(HttpContext context, DeviceSessions sessions, bool writing)
    {
        context.Response.Headers.CacheControl = "no-store";
        var access = context.Features.Get<FieldDeviceAccess>()!;
        if (!writing && access.RevokedOn is not null) throw new FieldReportRefusal(403, "device-revoked");
        if (writing)
        {
            var supplied = context.Request.Headers["X-Field-Version-Code"];
            if (!int.TryParse(supplied, NumberStyles.None, CultureInfo.InvariantCulture, out var version))
                throw new FieldReportRefusal(400, "invalid-request");
            if (version < context.RequestServices.GetRequiredService<FieldSenderCompatibility>().MinimumVersionCode)
                throw new FieldReportRefusal(409, "client-outdated");
        }
        return ReportViewer.ForField(access.EmployeeId, new FieldReportDelivery(sessions, access,
            context.Request.Headers.Authorization.ToString()[7..],
            context.GetEndpoint()?.Metadata.GetMetadata<AssignmentWrite>() is not null));
    }

    internal static async Task<IResult> RunAsync(Func<Task<IResult>> run)
    {
        try { return await run(); }
        catch (FieldReportRefusal e) { return Refusal(e.Status, e.Reason); }
        catch (ReportPeriodClosedException e)
        {
            return Results.Conflict(new { reason = "period-closed", e.ClosedThrough });
        }
        catch (ReportVersionConflictException) { return Refusal(409, "version-conflict"); }
        catch (NotFoundException) { return Refusal(404, "report-not-found"); }
        catch (PhotoCountException e) { return Results.BadRequest(new { reason = "invalid-request", error = e.Message }); }
        catch (InvalidRequestException) { return Refusal(400, "invalid-request"); }
        catch (ReportStatusException e)
        {
            return Results.Conflict(new { reason = ReportStatusException.ReasonCode, status = Report.StatusCode(e.Status) });
        }
        catch (RequiredMissingException e)
        {
            return Results.UnprocessableEntity(new { reason = "required-missing", requiredMissing = e.Missing });
        }
        catch (ConflictException) { return Refusal(409, "report-conflict"); }
    }

    internal static IResult Refusal(int status, string reason) => Results.Json(new { reason }, statusCode: status);
}

internal sealed class FieldReportBody(ReportDto report)
{
    // Мобильный договор содержит поля Work, которые редактирует или отображает приложение.
    internal static FieldReportBody Of(ReportDto report) => new(report);

    public Guid Id => report.Id;
    public Guid ConstructionId => report.ConstructionId;
    public string? ConstructionName => report.ConstructionName;
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public string? TimeZoneId => report.IncludesFieldReturnHistory ? report.TimeZoneId : null;
    public DateOnly Date => report.Date;
    public string Shift => report.Shift;
    public decimal? Hours => report.Hours;
    public string Status => report.Status;
    public string? Note => report.Note;
    public long Seq => report.Seq;
    public string Version => report.Version;
    public bool AssignedOnDate => report.AssignedOnDate;
    public ReportEnteredByDto? EnteredBy => report.EnteredBy;
    public DateTimeOffset? CreatedAt => AtDatabasePrecision(report.CreatedAt);
    public DateTimeOffset? UpdatedAt => AtDatabasePrecision(report.UpdatedAt);
    public bool Replayed => report.Replayed;
    public DateTimeOffset? AutoSubmitAt => report.AutoSubmitAt;
    public DateTimeOffset? SubmittedAt => AtDatabasePrecision(report.SubmittedAt);
    public string? SubmittedBy => report.SubmittedBy;
    public JsonElement? RequiredMissing => report.RequiredMissing;
    public bool AlreadySubmitted => report.AlreadySubmitted;
    public string? ReturnComment => report.ReturnComment;
    public bool PeriodClosed => report.PeriodClosed;
    public bool HasExtraAssignmentScope => report.HasExtraAssignmentScope;
    public bool HasWebFields => report.HasWebFields;

    // У действующей сессии JSON null означает, что возврата не было. При досылке поле отсутствует.
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public JsonElement LastReturn => report.IncludesFieldReturnHistory
        ? JsonSerializer.SerializeToElement(report.LastReturn is { } last
            ? new { comment = last.Comment, returnedAt = AtDatabasePrecision(last.ReturnedAt), eventSeq = last.EventSeq }
            : null)
        : default;

    public IEnumerable<object> Lines => report.Lines.Select(line => new
    {
        line.Id, line.Position, line.WorkTypeId, line.VariantId, line.Volume, line.UnitId, line.SectionId,
        line.Location, line.Comment, line.IsCrew, line.WorkPlanItemId, line.Materials, line.Participants,
        Photos = line.Photos.Select(photo => new { photo.Id, photo.State, photo.OriginalName }),
        line.CrewRole,
        line.Assignment,
    });

    // PostgreSQL хранит timestamptz с точностью до микросекунды. Ответ на запись совпадает с перечитанным.
    private static DateTimeOffset? AtDatabasePrecision(DateTimeOffset? value) =>
        value is { } timestamp
            ? timestamp.AddTicks(-(timestamp.Ticks % TimeSpan.TicksPerMicrosecond))
            : null;
}
