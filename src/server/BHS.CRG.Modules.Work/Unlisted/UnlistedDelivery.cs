using System.Data;
using System.Globalization;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Photos;
using BHS.CRG.Modules.Work.Submission;
using Microsoft.AspNetCore.Http;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Modules.Work.Unlisted;

internal sealed class UnlistedDelivery(WorkDbContext db, UnlistedAccess access, ReportReads reads, IModuleConstructions constructions,
    IModuleSettings settings, TimeProvider time, LinePhotos photos)
{
    internal async Task<IResult?> GetAsync(ReportViewer viewer, Guid id, CancellationToken ct)
    {
        await using var snapshot = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        await viewer.FieldDelivery!.CheckReadAsync(ct);
        var found = await Own(viewer).SingleOrDefaultAsync(r => r.Id == id, ct);
        return found is null ? null : await ReplyAsync(viewer, found, ct);
    }

    internal async Task<IResult> CreateAsync(ReportViewer viewer, ReportRequest body, CancellationToken ct)
    {
        var id = RequiredId(body.Id);
        var changeId = RequiredId(body.ChangeId);
        var date = body.Date ?? throw new InvalidRequestException("Укажите дату начала смены.");
        var employeeId = viewer.EmployeeId!.Value;
        var delivery = viewer.FieldDelivery!;
        try
        {
            await using var tx = await db.Database.BeginTransactionAsync(ct);
            await delivery.LockAsync(ct);
            delivery.EnsureDate(employeeId, date);
            await db.LockReportCreationAsync(employeeId, id, ct);
            if (await Own(viewer).SingleOrDefaultAsync(r => r.Id == id, ct) is { } existing)
            {
                delivery.EnsureDate(employeeId, existing.Date);
                return await ReplyAsync(viewer, existing, ct, replayed: true);
            }
            if (await UnlistedAccess.IdTakenAsync(db, id, ct) || await reads.HolderOfIdAsync(id, ct) is not null
                || await reads.DeletedHolderAsync(id, ct) is not null)
                throw new ConflictException(ReportDesk.IdTaken);
            var now = time.GetUtcNow();
            var seq = await db.NextReportSeqAsync(employeeId, ct);
            var shift = Report.ParseShift(body.Shift);
            var zone = await constructions.CompanyTimeZoneIdAsync(ct);
            var report = UnlistedReport.Create(id, employeeId, delivery.Access.DeviceId, delivery.Access.InstanceId,
                delivery.Access.ReportScopeId, date, shift, zone,
                SubmissionWindow.EndsAt(zone, date, shift), seq, now);
            await ApplyAsync(report, body, created: true, seq, now, ct);
            db.Add(report);
            Append(report, changeId, "created", body.DeviceTime, now);
            await db.SaveChangesAsync(ct);
            await tx.CommitAsync(ct);
            return Results.Created($"{FieldReportEndpoints.Path}/{id}", UnlistedPayload.Body(report, db.VersionOf(report)));
        }
        catch (DbUpdateException e) when (e.InnerException is PostgresException { SqlState: PostgresErrorCodes.UniqueViolation })
        {
            throw new ConflictException(ReportDesk.IdTaken);
        }
    }

    internal Task<IResult?> EditAsync(ReportViewer viewer, Guid id, ReportRequest body, HttpRequest request,
        CancellationToken ct) => ChangeAsync(viewer, id, "updated", body.ChangeId, body.DeviceTime, request,
        (report, seq, now) => ApplyAsync(report, body, created: false, seq, now, ct), ct);

    internal Task<IResult?> SubmitAsync(ReportViewer viewer, Guid id, SubmitRequest body, HttpRequest request,
        CancellationToken ct) => ChangeAsync(viewer, id, "submitted", body.ChangeId, body.DeviceTime, request,
        async (report, seq, now) =>
        {
            var lines = UnlistedPayload.Lines(report);
            if (report.Hours is null || lines.Length == 0)
                throw new InvalidRequestException("Для подачи укажите часы и добавьте хотя бы одну работу.");
            await LinePhotos.EnsureDeclaredCountsAsync(settings, [.. lines.Select(line => line.Values)], ct);
            report.Submit(SubmissionWindow.MomentOfManual(body.DeviceTime ?? now, report.WindowEndsAt), seq, now);
        }, ct);

    internal IQueryable<UnlistedReport> Own(ReportViewer viewer) => access.Own(viewer.FieldDelivery!.Access);

    internal static string Version(uint value) => value.ToString(CultureInfo.InvariantCulture);

    private async Task<IResult?> ChangeAsync(ReportViewer viewer, Guid id, string operation, Guid? changeId,
        DateTimeOffset? deviceTime, HttpRequest request, Func<UnlistedReport, long, DateTimeOffset, Task> apply,
        CancellationToken ct)
    {
        // Обычные отчёты продолжают идти через ReportDesk с его порядком замков и правилом версии.
        if (!await Own(viewer).AnyAsync(r => r.Id == id, ct)) return null;
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var delivery = viewer.FieldDelivery!;
        await delivery.LockAsync(ct);
        await db.LockReportsAsync(viewer.EmployeeId!.Value, ct);
        var report = await Own(viewer).SingleAsync(r => r.Id == id, ct);
        delivery.EnsureDate(report.EmployeeId, report.Date);
        var change = RequiredId(changeId);
        var version = db.VersionOf(report);
        var seen = SeenVersions.Required(request, "отчёта");
        var applied = await access.AppliedOperationAsync(delivery.Access, id, change, ct);
        if (applied is not null && applied != operation)
            throw new ConflictException("Идентификатор изменения уже использован.");
        if (applied == operation)
            return await ReplyAsync(viewer, report, ct, replayed: true);
        if (report.BoundReportId is not null)
            return await ReplyAsync(viewer, report, ct, conflict: true);
        if (report.SubmittedAt is not null)
        {
            if (operation == "submitted") return Results.Ok(UnlistedPayload.Body(report, version, alreadySubmitted: true,
                stored: await access.StoredPhotosAsync(report, ct)));
            throw new ReportStatusException(ReportStatus.Submitted);
        }
        if (seen != version) throw new ReportVersionConflictException();
        var seq = await db.NextReportSeqAsync(report.EmployeeId, ct);
        var now = time.GetUtcNow();
        await apply(report, seq, now);
        var removed = operation == "updated" ? await RemoveDroppedPhotosAsync(report, ct) : [];
        Append(report, change, operation, deviceTime, now);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        await photos.DropAsync(removed.SelectMany(file => new[] { file.BlobPath, file.PreviewBlobPath }));
        return Results.Ok(UnlistedPayload.Body(report, db.VersionOf(report), stored: await access.StoredPhotosAsync(report, ct)));
    }

    private async Task<UnlistedPhotoFile[]> RemoveDroppedPhotosAsync(UnlistedReport report, CancellationToken ct)
    {
        var declared = UnlistedPayload.Lines(report).SelectMany(line => (line.Values.Photos ?? [])
            .Select(photo => (line.Values.Id, photo.Id))).ToHashSet();
        var files = await access.FilesOf(report).ToListAsync(ct);
        var removed = files.Where(file => !declared.Contains((file.LineId, file.PhotoId))).ToArray();
        db.RemoveRange(removed);
        return removed;
    }

    private async Task ApplyAsync(UnlistedReport report, ReportRequest body, bool created, long seq, DateTimeOffset now, CancellationToken ct)
    {
        if (body.ConstructionId is not null || body.Id is { } id && id != report.Id
            || body.EmployeeId is { } employee && employee != report.EmployeeId
            || body.Date is { } date && date != report.Date
            || body.Shift is not null && Report.ParseShift(body.Shift) != report.Shift)
            throw new InvalidRequestException("Дата, смена и владелец непривязанного отчёта фиксируются при заведении.");
        var name = ReportRules.Text(body.UnlistedSiteName) ?? (created ? null : report.SiteName);
        if (name is null || name.Length > 300 || name.Any(char.IsControl))
            throw new InvalidRequestException("Укажите название объекта до 300 знаков.");
        ReportRules.EnsureHours(body.Hours);
        var lines = UnlistedPayload.Parse(body, created ? null : report);
        await LinePhotos.EnsureDeclaredCountsAsync(settings, [.. lines.Select(line => line.Values)], ct);
        report.Edit(name, body.Hours, ReportRules.Text(body.Note), UnlistedPayload.Serialize(lines), seq, now);
    }

    private void Append(UnlistedReport report, Guid change, string operation, DateTimeOffset? deviceTime, DateTimeOffset now) =>
        db.Add(new UnlistedReportChange(report.Seq, report.Id, change, operation, deviceTime?.ToUniversalTime(), now));

    private async Task<IResult> ReplyAsync(ReportViewer viewer, UnlistedReport source, CancellationToken ct,
        bool replayed = false, bool conflict = false)
    {
        var version = db.VersionOf(source);
        if (source.BoundReportId is not { } id) return Results.Ok(UnlistedPayload.Body(source, version, replayed,
            stored: await access.StoredPhotosAsync(source, ct)));
        var versions = await reads.VersionsOfAsync(viewer, [id], ct);
        if (!versions.TryGetValue(id, out var target)) throw new NotFoundException(ReportDesk.NotFoundText);
        var body = UnlistedPayload.BoundBody(source, version, Version(target), replayed: replayed,
            reason: conflict ? "report-bound" : null);
        return conflict ? Results.Conflict(body) : Results.Ok(body);
    }

    private static Guid RequiredId(Guid? id) => id is { } value && value != Guid.Empty
        ? value : throw new InvalidRequestException("Укажите идентификатор операции или отчёта.");
}
