using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed class DailyAssignmentCredit
{
    private DailyAssignmentCredit() { }

    public Guid LineId { get; private init; }
    public Guid ScheduleWorkId { get; private init; }
    public Guid WorkTypeId { get; private init; }
    public Guid? SectionId { get; private init; }
    public Guid UnitId { get; private init; }
    public Guid CreditedBy { get; private init; }
    public DateTimeOffset CreditedAt { get; private init; }

    internal static DailyAssignmentCredit Create(ReportLine line, Guid workId, Guid actor, DateTimeOffset at) =>
        new()
        {
            LineId = line.Id, ScheduleWorkId = workId, WorkTypeId = line.WorkTypeId!.Value,
            SectionId = line.SectionId, UnitId = line.UnitId!.Value, CreditedBy = actor, CreditedAt = at,
        };
}

internal sealed class DailyAssignmentCredits(
    WorkDbContext db, ReportReads reports, DailyAssignmentReader assignments, TimeProvider time)
{
    internal async Task<DailyAssignmentCredit> RecordAsync(ReportViewer viewer, ModuleReader actor,
        Guid reportId, Guid lineId, Guid workId, string seen, CancellationToken ct)
    {
        await using var tx = await db.Database.BeginTransactionAsync(ct);
        var existing = await reports.ReviewHeaderAsync(viewer, reportId, ct)
            ?? throw new NotFoundException(ReportDesk.NotFoundText);
        await db.LockReportsAsync(existing.EmployeeId, ct);
        db.Entry(existing).State = EntityState.Detached;
        var report = await reports.FindAsync(viewer, reportId, ct) ?? throw new NotFoundException(ReportDesk.NotFoundText);
        if (!ReportReads.ContentVisible(report, viewer, actor.UserId))
            throw new NotFoundException(ReportDesk.NotFoundText);
        if (seen != db.VersionOf(report))
            throw new ConflictException(ReportDesk.Stale);
        if (report.Status is not (ReportStatus.Submitted or ReportStatus.Accepted))
            throw new ConflictException("Зачесть можно строку поданного или принятого отчёта.");
        var line = report.Lines.SingleOrDefault(l => l.Id == lineId) ?? throw new NotFoundException("Строка не найдена.");
        if (line.DailyAssignmentId is not null)
            throw new ConflictException("Строка уже связана с дневным заданием.");

        var stored = await db.DailyAssignmentCredits.SingleOrDefaultAsync(c => c.LineId == lineId, ct);
        if (stored is not null)
            return stored.ScheduleWorkId == workId ? stored
                : throw new ConflictException("Строка уже зачтена в другую работу.");

        var (_, works) = await assignments.ReadScheduleAsync(actor, report.ConstructionId!.Value, own: false, ct);
        if (!works.Any(w => w.Id == workId && w.PlanItemId == line.WorkPlanItemId
            && w.WorkTypeId == line.WorkTypeId && w.UnitId == line.UnitId && w.SectionId == line.SectionId))
            throw new InvalidRequestException("Работа графика не соответствует реквизитам строки отчёта.");

        var now = time.GetUtcNow();
        var storedTime = now.AddTicks(-(now.Ticks % TimeSpan.TicksPerMicrosecond));
        var credit = DailyAssignmentCredit.Create(line, workId, actor.UserId!.Value, storedTime);
        db.DailyAssignmentCredits.Add(credit);
        await db.SaveChangesAsync(ct);
        await tx.CommitAsync(ct);
        return credit;
    }
}
