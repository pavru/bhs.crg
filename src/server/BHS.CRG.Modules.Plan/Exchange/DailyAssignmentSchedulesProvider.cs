using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Exchange;

internal sealed class DailyAssignmentSchedulesProvider(
    PlanDbContext db, IModulePlanItems items, IModuleEmployees employees) : IDailyAssignmentSchedules
{
    public async Task<ContractAnswer<IReadOnlyList<DailyAssignmentSchedule>>> ListAsync(
        ModuleReader reader, Guid constructionId, bool own, CancellationToken ct)
    {
        if (Refusal<IReadOnlyList<DailyAssignmentSchedule>>(reader, own) is { } refusal)
            return refusal;
        if (own && await OwnEmployeeAsync(reader, ct) is null)
            return ContractAnswer.Shown<IReadOnlyList<DailyAssignmentSchedule>>([]);

        var schedules = await db.Schedules.AsNoTracking().Where(s => s.ConstructionId == constructionId)
            .OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new DailyAssignmentSchedule(s.Id, s.Name)).ToListAsync(ct);
        return ContractAnswer.Shown<IReadOnlyList<DailyAssignmentSchedule>>(schedules);
    }

    public async Task<ContractAnswer<IReadOnlyList<DailyAssignmentScheduleWork>>> ReadAsync(
        ModuleReader reader, Guid constructionId, Guid scheduleId, bool own, CancellationToken ct)
    {
        if (Refusal<IReadOnlyList<DailyAssignmentScheduleWork>>(reader, own) is { } refusal)
            return refusal;

        var employee = own ? await OwnEmployeeAsync(reader, ct) : null;
        if (own && employee is null)
            return ContractAnswer.Shown<IReadOnlyList<DailyAssignmentScheduleWork>>([]);

        var assignees = db.ScheduleWorkAssignees.AsNoTracking();
        if (employee is { } employeeId)
            assignees = assignees.Where(a => a.EmployeeId == employeeId);

        var works = from work in db.ScheduleWorks.AsNoTracking()
                    join schedule in db.Schedules.AsNoTracking() on work.ScheduleId equals schedule.Id
                    where schedule.Id == scheduleId && schedule.ConstructionId == constructionId
                    select work;
        if (own)
            works = works.Where(w => assignees.Any(a => a.WorkId == w.Id));

        var rows = await works.OrderBy(w => w.Name).ThenBy(w => w.Id).ToListAsync(ct);
        if (rows.Count == 0)
            return ContractAnswer.Shown<IReadOnlyList<DailyAssignmentScheduleWork>>([]);

        var workIds = rows.Select(w => w.Id).ToArray();
        var assignments = await assignees.Where(a => workIds.Contains(a.WorkId))
            .OrderBy(a => a.EmployeeId).ToListAsync(ct);
        var employeesByWork = assignments.ToLookup(a => a.WorkId, a => a.EmployeeId);
        var positions = await items.GetAsync(rows.Select(w => w.PlanItemId).Distinct().ToArray(), ct);
        var keys = positions.ToDictionary(p => p.Id, p => p.Key);
        var result = new List<DailyAssignmentScheduleWork>(rows.Count);
        foreach (var work in rows)
        {
            if (!keys.TryGetValue(work.PlanItemId, out var item))
                continue;
            result.Add(new(work.Id, work.PlanItemId, item.WorkTypeId, work.SectionId, item.UnitId, work.Name,
                work.Start, work.End, work.Volume, employeesByWork[work.Id].ToArray()));
        }

        return ContractAnswer.Shown<IReadOnlyList<DailyAssignmentScheduleWork>>(result);
    }

    private async Task<Guid?> OwnEmployeeAsync(ModuleReader reader, CancellationToken ct) =>
        (await employees.OfAccountAsync(reader.UserId!.Value, ct)) is { Archived: false } employee
            ? employee.Id
            : null;

    private static ContractAnswer<T>? Refusal<T>(ModuleReader reader, bool own) =>
        own ? ContractAnswer.Refusal<T>(reader, IDailyAssignmentSchedules.OwnPermission, PlanModule.ScheduleRead)
            : ContractAnswer.Refusal<T>(reader, PlanModule.ScheduleRead);
}
