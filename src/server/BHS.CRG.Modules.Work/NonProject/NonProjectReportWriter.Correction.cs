using System.Text.Json;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Review;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.NonProject;

internal sealed record NonProjectCorrectionRequest(string? Reason, NonProjectReportRequest? Report);

internal sealed partial class NonProjectReportWriter
{
    internal async Task<Report> CorrectAsync(
        ReportViewer viewer, Guid id, NonProjectCorrectionRequest request, string seen, CancellationToken ct)
    {
        var actor = await people.ActorAsync(viewer, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var boundaries = await periods.UnderWriteLockAsync(ct);
        var employee = await reads.VisibleEmployeeAsync(viewer, id, ct) ?? throw Missing();
        await db.LockReportsAsync(employee, ct);
        var report = await RequiredAsync(viewer, id, ct);
        if (!ReportReads.ContentVisible(report, viewer, people.UserId)) throw Missing();
        if (!ReportPeriods.IsClosed(boundaries, report) || await periods.ClosingAsync(report, ct) is not { } closing)
            throw new ConflictException("Период компании открыт. Исправление закрытого отчёта недоступно.");

        var body = request.Report ?? throw new InvalidRequestException("Укажите исправленный отчёт.");
        if (body.ChangeId == Guid.Empty || body.Lines is null)
            throw new InvalidRequestException("Укажите идентификатор изменения и все строки исправленного отчёта.");
        if (await reads.AppliedAsync(id, body.ChangeId, ct) is { } applied)
            return applied.Kind == ReportChangeKind.Corrected ? report : throw new ConflictException(ReportReview.ChangeTaken);
        EnsureVersion(report, seen);
        if (report.Status == ReportStatus.Accepted && body.Hours is null)
            throw new InvalidRequestException("Укажите часы за смену.");
        var reason = ReportRules.Text(request.Reason);
        if (reason is null || reason.Length > 1000)
            throw new InvalidRequestException("Укажите причину исправления длиной до 1000 символов.");
        if (report.KeyChanges(null, body.Date, Report.ParseShift(body.Shift)))
            throw new InvalidRequestException("Дата и смена закрытого отчёта не меняются.");

        var lines = await inputs.LinesAsync(id, employee, body, report, null, ct);
        var before = ReportJournal.Capture(report);
        var old = (await views.ManyAsync([report], ct))[0];
        var now = clock.UtcNow();
        var seq = await db.NextReportSeqAsync(employee, ct);
        db.Add(new ReportVersion(report, closing.Id, JsonSerializer.Serialize(old, JsonSerializerOptions.Web), reason, actor, now));
        report.ChangeHeader(null, report.Date, report.Shift, body.Hours, body.Note, seq, now, report.WindowEndsAt);
        ApplyLines(report, lines);
        report.AdvanceVersion();
        await RecordAsync(report, before, ReportChangeKind.Corrected, ReportJournalKinds.Corrected,
            actor, await people.ExecutorAsync(employee, ct), body.ChangeId, body.DeviceTime, now, ct, reason);
        await tx.CommitAsync(ct);
        return report;
    }
}
