using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Closing;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using BHS.CRG.Modules.Work.Review;
using BHS.CRG.Modules.Work.Submission;
using BHS.CRG.Modules.Work.Unlisted;
using Microsoft.EntityFrameworkCore;
using Npgsql;

namespace BHS.CRG.Modules.Work.NonProject;

internal sealed partial class NonProjectReportWriter(
    WorkDbContext db, ReportReads reads, ReportPeriods periods, ReportJournal journal, ReportPeople people,
    ReportSubmission submission, NonProjectReportInputs inputs, IModuleConstructions constructions, IModuleClock clock,
    NonProjectReportViews views, ReportActivity activity)
{
    internal async Task<(Report Report, bool Created, ReportChange? Replay)> SaveAsync(
        ReportViewer viewer, Guid id, NonProjectReportRequest body, string seen, CancellationToken ct)
    {
        var employee = viewer.EmployeeId!.Value;
        if (id == Guid.Empty || body.ChangeId == Guid.Empty) throw new InvalidRequestException("Укажите id и changeId.");
        var shift = Report.ParseShift(body.Shift);
        var now = clock.UtcNow();
        var actor = await people.ActorAsync(viewer, ct);
        var executor = await people.ExecutorAsync(employee, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var boundaries = await periods.UnderWriteLockAsync(ct);
        if (viewer.FieldDelivery is { } field) await field.LockAsync(ct);
        await db.LockReportCreationAsync(employee, id, ct);
        var report = await reads.FindAsync(viewer, id, ct);
        var created = report is null;
        if (report is not null)
        {
            viewer.FieldDelivery?.EnsureDate(report.EmployeeId, report.Date);
            if (await reads.AppliedAsync(id, body.ChangeId, ct) is { } repeat)
            {
                if (repeat.Kind is not (ReportChangeKind.Created or ReportChangeKind.Updated))
                    throw new ConflictException(ReportReview.ChangeTaken);
                return (report, false, repeat);
            }
            ReportPeriods.EnsureOpen(boundaries, report);
            EnsureVersion(report, seen);
            if (!report.KeyEditable() && report.KeyChanges(null, body.Date, shift))
                throw new ConflictException(Report.KeyLocked);
        }
        else
        {
            if (seen != "0") throw Missing();
            if (await UnlistedAccess.IdTakenAsync(db, id, ct) || await reads.HolderOfIdAsync(id, ct) is not null
                || await reads.DeletedHolderAsync(id, ct) is not null)
                throw new ConflictException("Идентификатор отчёта уже занят.");
        }
        ReportPeriods.EnsureOpen(boundaries, new PeriodContour.Company(), body.Date);
        viewer.FieldDelivery?.EnsureDate(employee, body.Date);
        if (report is { Status: ReportStatus.Submitted or ReportStatus.Accepted } && body.Hours is null)
            throw new InvalidRequestException("Укажите часы за смену.");
        if (await reads.KeyHolderAsync(employee, null, body.Date, shift, id, ct) is { } occupied)
            throw new ReportKeyTakenException(occupied);

        var lines = await inputs.LinesAsync(id, employee, body, report, viewer.FieldDelivery, ct);
        var window = report is not null && !report.KeyChanges(null, body.Date, shift) ? report.WindowEndsAt
            : SubmissionWindow.EndsAt(await constructions.CompanyTimeZoneIdAsync(ct), body.Date, shift);
        var seq = await db.NextReportSeqAsync(employee, ct);
        var before = report is null ? null : ReportJournal.Capture(report);
        if (report is null)
        {
            report = Report.CreateNonProject(id, employee, body.Date, shift, body.Hours, body.Note, seq, now, window);
            db.Add(report);
        }
        else report.ChangeHeader(null, body.Date, shift, body.Hours, body.Note, seq, now, window);

        ApplyLines(report, lines);
        var journalKind = before is null ? ReportJournalKinds.Created
            : ReportJournal.AfterOwnEdit(viewer, report, before, now, ReportJournalKinds.Updated);
        var entry = await RecordAsync(report, before, created ? ReportChangeKind.Created : ReportChangeKind.Updated, journalKind,
            actor, executor, body.ChangeId, body.DeviceTime, now, ct);
        await tx.CommitAsync(ct);
        if (entry.AfterSubmission)
            await activity.RecordAsync(ReportActions.EditedAfterSubmission, report, executor, before: null,
                after: "изменено: " + ReportJournal.FieldsOf(entry), saved: entry);
        return (report, created, null);
    }

    internal async Task<(Report Report, bool Replayed, string? AppliedVersion)> SubmitAsync(
        ReportViewer viewer, Guid id, SubmitRequest? body, string seen, CancellationToken ct)
    {
        var actor = await people.ActorAsync(viewer, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var boundaries = await periods.UnderWriteLockAsync(ct);
        if (viewer.FieldDelivery is { } field) await field.LockAsync(ct);
        await db.LockReportsAsync(viewer.EmployeeId!.Value, ct);
        var report = await RequiredAsync(viewer, id, ct);
        viewer.FieldDelivery?.EnsureDate(report.EmployeeId, report.Date);
        if (body?.ChangeId is { } repeat && await reads.AppliedAsync(id, repeat, ct) is { } applied)
        {
            if (applied.Kind is not (ReportChangeKind.Submitted or ReportChangeKind.FieldReceipt))
                throw new ConflictException(ReportReview.ChangeTaken);
            return (report, true, applied.Version);
        }
        ReportPeriods.EnsureOpen(boundaries, report);
        // Только подтверждённый выше changeId разрешает повтор со старой версией.
        EnsureVersion(report, seen);
        if (report.Status == ReportStatus.Submitted)
        {
            if (viewer.FieldDelivery is not null && report.SubmittedBy == ReportSubmitter.Auto
                && body?.DeviceTime is { } actedAt && actedAt <= report.WindowEndsAt && !await reads.HasFieldReceiptAsync(id, ct))
            {
                await submission.RecordFieldReceiptAsync(report, actor, await people.ExecutorAsync(report.EmployeeId, ct),
                    body.ChangeId ?? Guid.NewGuid(), actedAt, clock.UtcNow(), ct);
                await tx.CommitAsync(ct);
            }
            return (report, true, db.VersionOf(report));
        }
        if (report.Hours is null || report.Lines.Count == 0)
            throw new InvalidRequestException("Укажите часы и добавьте хотя бы одну работу.");
        var now = clock.UtcNow();
        var acted = body?.DeviceTime ?? now;
        var at = report.Status == ReportStatus.Draft ? SubmissionWindow.MomentOfManual(acted, report.WindowEndsAt)
            : acted < now ? acted : now;
        await submission.ApplyAsync(report, at, ReportSubmitter.Manual, null, actor,
            await people.ExecutorAsync(report.EmployeeId, ct), body?.ChangeId ?? Guid.NewGuid(), body?.DeviceTime, now, ct);
        await tx.CommitAsync(ct);
        return (report, false, null);
    }

    internal async Task<(Report Report, bool Replayed)> DecideAsync(ReportViewer viewer, Guid id, bool accept,
        string? comment, Guid? changeId, DateTimeOffset? deviceTime, string seen, CancellationToken ct)
    {
        var actor = await people.ActorAsync(viewer, ct);
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var boundaries = await periods.UnderWriteLockAsync(ct);
        var employee = await reads.VisibleEmployeeAsync(viewer, id, ct) ?? throw Missing();
        await db.LockReportsAsync(employee, ct);
        var report = await RequiredAsync(viewer, id, ct);
        ReportPeriods.EnsureOpen(boundaries, report);

        var kind = accept ? ReportChangeKind.Accepted : ReportChangeKind.Returned;
        if (!accept) comment = ReportRules.ReturnComment(comment);
        if (changeId is { } repeat && await reads.AppliedAsync(id, repeat, ct) is { } applied)
        {
            if (applied.Kind != kind) throw new ConflictException(ReportReview.ChangeTaken);
            return (report, true);
        }
        report.EnsureReviewable();
        EnsureVersion(report, seen);
        if (accept && report.Hours is null)
            throw new InvalidRequestException("В отчёте не указаны часы за смену.");
        var before = ReportJournal.Capture(report);
        var now = clock.UtcNow();
        var seq = await db.NextReportSeqAsync(employee, ct);
        if (accept) report.Accept(seq, now);
        else report.Return(seq, now);
        await RecordAsync(report, before, kind, accept ? ReportJournalKinds.Accepted : ReportJournalKinds.Returned,
            actor, await people.ExecutorAsync(employee, ct), changeId ?? Guid.NewGuid(), deviceTime, now, ct, comment);
        await tx.CommitAsync(ct);
        return (report, false);
    }

    internal static void ApplyLines(Report report, NonProjectLineValues[] lines)
    {
        var delivered = lines.Select(l => l.Id).ToHashSet();
        report.Lines.RemoveAll(l => !delivered.Contains(l.Id));
        var existing = report.Lines.ToDictionary(l => l.Id);
        for (var index = 0; index < lines.Length; index++)
        {
            var line = lines[index];
            if (existing.TryGetValue(line.Id, out var current)) current.ApplyNonProject(index, line);
            else report.Lines.Add(ReportLine.CreateNonProject(report.Id, index, line));
        }
    }

    private async Task<ReportJournalEntry> RecordAsync(Report report, ReportSnapshot? before, ReportChangeKind kind, string journalKind,
        ReportJournalActor actor, string executor, Guid changeId, DateTimeOffset? deviceTime, DateTimeOffset now,
        CancellationToken ct, string? comment = null)
    {
        try { await db.SaveChangesAsync(ct); }
        catch (DbUpdateException ex) when (ex.InnerException is PostgresException
            { SqlState: PostgresErrorCodes.UniqueViolation, ConstraintName: "PK_report_lines" })
        {
            throw new ConflictException("Идентификатор строки уже занят другим отчётом.");
        }
        db.Add(ReportChange.Of(report.Seq, report, changeId, kind, deviceTime, now, db.VersionOf(report)));
        var entry = journal.Append(journalKind, report, before, actor, executor, changeId, report.Seq, deviceTime, now, comment);
        await db.SaveChangesAsync(ct);
        return entry;
    }

    private async Task<Report> RequiredAsync(ReportViewer viewer, Guid id, CancellationToken ct) =>
        await reads.FindAsync(viewer, id, ct) ?? throw Missing();

    private void EnsureVersion(Report report, string seen)
    {
        if (seen != db.VersionOf(report)) throw new ReportVersionConflictException();
    }

    private static NotFoundException Missing() => new("Внепроектный отчёт не найден.");
}
