using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Access;
using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Modules.Work.Endpoints;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

public sealed class DailyAssignmentReportLinks(
    WorkDbContext db, DailyAssignmentReader assignments, IModuleReaders readers, IModuleEmployees employees,
    DailyAssignmentProofs proofs)
{
    internal IReadOnlyList<ReportLineValues> VerifyFieldAssignments(FieldDeviceAccess device, ReportHeaderValues header,
        ReportRequest body, IReadOnlyList<ReportLineValues> lines)
    {
        return lines.Select((line, index) =>
        {
            var raw = body.Lines![index];
            if (!raw.NamesAssignment) return line;
            if (raw.AssignmentProof is not { } proofValue || line.Volume <= 0m
                || (line.DailyAssignmentId is null) == (line.AssignmentScheduleWorkId is null))
                throw DailyAssignmentProofs.Invalid();

            var proof = proofs.Read(proofValue);
            if (proof.InstanceId != device.InstanceId || proof.EmployeeId != device.EmployeeId
                || proof.ConstructionId != header.ConstructionId || proof.Date != header.Date
                || proof.DailyAssignmentId != line.DailyAssignmentId || proof.ScheduleWorkId != line.AssignmentScheduleWorkId
                || proof.WorkTypeId != line.WorkTypeId || proof.SectionId != line.SectionId || proof.UnitId != line.UnitId)
                throw DailyAssignmentProofs.Invalid();
            return line with { VerifiedAssignment = proof };
        }).ToArray();
    }

    internal async Task<(bool Assigned, IReadOnlyList<DailyAssignmentDecision> Rows)> ContextAsync(
        Guid employeeId, Guid site, DateOnly date, CancellationToken ct)
    {
        var employee = (await employees.GetAsync([employeeId], ct))?.SingleOrDefault();
        if (employee is null || employee.Archived || employee.NotWorkingOn(date) is not null)
            return (false, []);
        var assigned = await AssignmentGate.EntryAssignments(db, employee, date)
            .AnyAsync(a => a.Kind == AssignmentKind.Installer && a.ConstructionId == site, ct);
        var rows = await db.DailyAssignmentDecisions.AsNoTracking().Where(d => d.EmployeeId == employeeId
            && d.ConstructionId == site && d.Date == date && d.IsExtra && !d.Excluded).ToListAsync(ct);
        return (assigned, rows);
    }

    internal async Task<IReadOnlyList<ReportLine>> SavedExtraLinesAsync(Report report, CancellationToken ct)
    {
        if (!report.HasExtraAssignmentScope)
            return [];
        var ids = report.Lines.Select(line => line.DailyAssignmentId).OfType<Guid>().Distinct().ToArray();
        if (ids.Length == 0)
            return [];

        var issued = await db.DailyAssignmentDecisions.AsNoTracking().Where(row => ids.Contains(row.Id) && row.IsExtra
            && row.EmployeeId == report.EmployeeId && row.ConstructionId == report.ConstructionId && row.Date == report.Date)
            .ToDictionaryAsync(row => row.Id, ct);
        return report.Lines.Where(line => line.DailyAssignmentId is { } id && issued.TryGetValue(id, out var row)
            && line.WorkTypeId == row.WorkTypeId && line.SectionId == row.SectionId && line.UnitId == row.UnitId).ToArray();
    }

    internal async Task<bool> RequiresScopeForOwnWebCreateAsync(Guid employeeId, ReportHeaderValues header, CancellationToken ct)
    {
        if (!await db.DailyAssignmentDecisions.AnyAsync(d => d.EmployeeId == employeeId
            && d.ConstructionId == header.ConstructionId && d.Date == header.Date && d.IsExtra && !d.Excluded, ct))
            return false;
        return !(await ContextAsync(employeeId, header.ConstructionId, header.Date, ct)).Assigned;
    }

    internal async Task<IReadOnlyList<ReportLineValues>> ResolveAsync(
        Report report, ReportHeaderValues header, IReadOnlyList<ReportLineValues> lines, CancellationToken ct,
        bool fromExtra = false, bool field = false)
    {
        var (site, date) = (header.ConstructionId, header.Date);
        var stored = report.Lines.ToDictionary(l => l.Id);
        if (!fromExtra && !report.HasExtraAssignmentScope
            && lines.All(l => l.DailyAssignmentId is null && l.AssignmentScheduleWorkId is null
                && stored.GetValueOrDefault(l.Id)?.DailyAssignmentId is null))
            return lines;

        await db.LockDailyAssignmentsAsync(site, ct);
        var rows = await db.DailyAssignmentDecisions.Where(d => d.ConstructionId == site
            && d.Date == date && d.EmployeeId == report.EmployeeId).ToListAsync(ct);
        var byExtraId = rows.Where(d => d.IsExtra).ToDictionary(d => d.Id);
        var restricted = (fromExtra || report.HasExtraAssignmentScope || lines.Any(l =>
            l.DailyAssignmentId is { } id && byExtraId.ContainsKey(id)))
            && !(await ContextAsync(report.EmployeeId, site, date, ct)).Assigned;
        if (restricted)
        {
            await EnsureExtraScopeAsync(report, header, lines, byExtraId, stored, field, ct);
            report.MarkExtraAssignmentScope();
        }
        var byId = rows.ToDictionary(d => d.Id);
        var byWork = rows.Where(d => d.ScheduleWorkId.HasValue).ToDictionary(d => d.ScheduleWorkId!.Value);
        var result = new List<ReportLineValues>(lines.Count);
        var linked = new HashSet<Guid>();
        foreach (var line in lines)
        {
            var oldId = stored.GetValueOrDefault(line.Id)?.DailyAssignmentId;
            var id = line.DailyAssignmentId ?? oldId;
            var row = id is { } known ? byId.GetValueOrDefault(known) : null;
            if (line.AssignmentScheduleWorkId is { } workId)
            {
                if (line.DailyAssignmentId is not null)
                    throw new InvalidRequestException("Укажите строку задания или работу графика одним полем.");
                if (!byWork.TryGetValue(workId, out row))
                {
                    row = line.VerifiedAssignment is { } proof
                        ? DailyAssignmentDecision.FromProof(proof, workId)
                        : await ResolveWorkAsync(report.EmployeeId, site, date, workId, ct);
                    byWork.Add(workId, row);
                    db.DailyAssignmentDecisions.Add(row);
                }
            }

            var explicitLink = line.DailyAssignmentId is not null || line.AssignmentScheduleWorkId is not null;
            var valid = row is not null && Compatible(row, line)
                && (!row.Excluded || oldId == row.Id || (row.IsExtra
                    ? PermitsCancelled(row, line)
                    : line.VerifiedAssignment is not null));
            if (!valid && line.VerifiedAssignment is not null)
                throw DailyAssignmentProofs.Invalid();
            if (!valid && explicitLink)
                throw new InvalidRequestException("Работа задания недоступна или её реквизиты не совпадают со строкой отчёта.");

            Guid? resolved = valid ? row!.Id : null;
            if (resolved is { } same && !linked.Add(same))
                throw new ConflictException("Работа из задания уже добавлена в этот отчёт.");
            result.Add(line with { DailyAssignmentId = resolved, AssignmentScheduleWorkId = null });
        }

        return result;
    }

    private async Task EnsureExtraScopeAsync(
        Report report, ReportHeaderValues header, IReadOnlyList<ReportLineValues> lines,
        IReadOnlyDictionary<Guid, DailyAssignmentDecision> extra, IReadOnlyDictionary<Guid, ReportLine> stored,
        bool field, CancellationToken ct)
    {
        if (report.KeyChanges(header.ConstructionId, header.Date, header.Shift))
            throw new InvalidRequestException("Стройка, дата и смена отчёта по разовому заданию не меняются.");
        var employee = (await employees.GetAsync([report.EmployeeId], ct))?.SingleOrDefault();
        if (employee is null || employee.Archived || employee.NotWorkingOn(header.Date) is not null)
            RefuseExtra(field);
        if (lines.Count == 0 && stored.Count == 0)
            RefuseExtra(field);

        foreach (var line in lines)
        {
            var previous = stored.GetValueOrDefault(line.Id);
            var fixedKey = previous is not null
                && previous.KeyOn(report.ConstructionId!.Value) == line.KeyOn(header.ConstructionId)
                && (line.DailyAssignmentId is null || previous.DailyAssignmentId == line.DailyAssignmentId);
            if (fixedKey && line.AssignmentScheduleWorkId is null)
                continue;

            if (line.AssignmentScheduleWorkId is not null || line.DailyAssignmentId is not { } id
                || !extra.TryGetValue(id, out var assignment) || !Compatible(assignment, line)
                || line.Volume <= 0m || (assignment.Excluded && !PermitsCancelled(assignment, line))
                || (field && line.VerifiedAssignment?.ExtraIssuedAt is null))
                RefuseExtra(field);
        }
    }

    private static bool PermitsCancelled(DailyAssignmentDecision row, ReportLineValues line) =>
        row.CancelledAt is { } cancelled && line.VerifiedAssignment?.ExtraIssuedAt is { } issued && issued <= cancelled;

    private static void RefuseExtra(bool field)
    {
        if (field) throw DailyAssignmentProofs.Invalid();
        throw new InvalidRequestException("В отчёте доступны только действующие выданные задания этой стройки на выбранную дату.");
    }

    private async Task<DailyAssignmentDecision> ResolveWorkAsync(
        Guid employeeId, Guid site, DateOnly date, Guid workId, CancellationToken ct)
    {
        var employee = (await employees.GetAsync([employeeId], ct))?.SingleOrDefault();
        if (employee is null || !await AssignmentGate.EntryAssignments(db, employee, date)
            .AnyAsync(a => a.Kind == AssignmentKind.Installer && a.ConstructionId == site, ct))
            throw new InvalidRequestException("Монтажник не назначен на эту стройку на дату отчёта.");

        var actor = await readers.ForRequestAsync(ct);
        var own = actor.UserId is { } account && employee.Account.UserId == account;
        var (_, works) = await assignments.ReadScheduleAsync(actor, site, own, ct);
        var work = works.SingleOrDefault(w => w.Id == workId && DailyAssignmentComposition.Eligible(w, employeeId, date))
            ?? throw new InvalidRequestException("Работа графика больше не входит в задание.");
        return DailyAssignmentDecision.FromSchedule(employeeId, site, date, work);
    }

    private static bool Compatible(DailyAssignmentDecision row, ReportLineValues line) =>
        row.WorkTypeId == line.WorkTypeId && row.SectionId == line.SectionId && row.UnitId == line.UnitId;
}
