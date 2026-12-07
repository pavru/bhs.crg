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

        return ContractAnswer.Shown(await SchedulesAsync(constructionId, ct));
    }

    private async Task<IReadOnlyList<DailyAssignmentSchedule>> SchedulesAsync(Guid constructionId, CancellationToken ct) =>
        await db.Schedules.AsNoTracking().Where(s => s.ConstructionId == constructionId)
            .OrderBy(s => s.Name).ThenBy(s => s.Id)
            .Select(s => new DailyAssignmentSchedule(s.Id, s.Name)).ToListAsync(ct);

    public async Task<ContractAnswer<IReadOnlyList<DailyAssignmentScheduleWork>>> ReadAsync(
        ModuleReader reader, Guid constructionId, Guid scheduleId, bool own, CancellationToken ct)
    {
        if (Refusal<IReadOnlyList<DailyAssignmentScheduleWork>>(reader, own) is { } refusal)
            return refusal;

        var employee = own ? await OwnEmployeeAsync(reader, ct) : null;
        if (own && employee is null)
            return ContractAnswer.Shown<IReadOnlyList<DailyAssignmentScheduleWork>>([]);

        return ContractAnswer.Shown(await ReadWorksAsync(constructionId, scheduleId, employee, ct));
    }

    public async Task<IReadOnlyList<DailyAssignmentScheduleWork>> ReadForFieldAsync(
        Guid constructionId, Guid? configuredScheduleId, Guid employeeId, CancellationToken ct)
    {
        var scheduleId = configuredScheduleId;
        if (scheduleId is null)
        {
            var candidates = await db.Schedules.AsNoTracking().Where(s => s.ConstructionId == constructionId)
                .Select(s => s.Id).Take(2).ToArrayAsync(ct);
            if (candidates.Length != 1) return [];
            scheduleId = candidates[0];
        }
        return await ReadWorksAsync(constructionId, scheduleId.Value, employeeId, ct);
    }

    private async Task<IReadOnlyList<DailyAssignmentScheduleWork>> ReadWorksAsync(
        Guid constructionId, Guid scheduleId, Guid? employee, CancellationToken ct)
    {
        var assignees = db.ScheduleWorkAssignees.AsNoTracking();
        if (employee is { } employeeId)
            assignees = assignees.Where(a => a.EmployeeId == employeeId);

        var works = from work in db.ScheduleWorks.AsNoTracking()
                    join schedule in db.Schedules.AsNoTracking() on work.ScheduleId equals schedule.Id
                    where schedule.Id == scheduleId && schedule.ConstructionId == constructionId
                    select work;
        if (employee is not null)
            works = works.Where(w => assignees.Any(a => a.WorkId == w.Id));

        var rows = await works.OrderBy(w => w.Name).ThenBy(w => w.Id).ToListAsync(ct);
        if (rows.Count == 0)
            return [];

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

        return result;
    }

    private async Task<Guid?> OwnEmployeeAsync(ModuleReader reader, CancellationToken ct) =>
        (await employees.OfAccountAsync(reader.UserId!.Value, ct)) is { Archived: false } employee
            ? employee.Id
            : null;

    private static ContractAnswer<T>? Refusal<T>(ModuleReader reader, bool own) =>
        own ? ContractAnswer.Refusal<T>(reader, IDailyAssignmentSchedules.OwnPermission, PlanModule.ScheduleRead)
            : ContractAnswer.Refusal<T>(reader, PlanModule.ScheduleRead);
}
