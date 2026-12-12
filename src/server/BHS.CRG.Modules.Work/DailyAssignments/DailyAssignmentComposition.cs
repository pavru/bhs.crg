using BHS.CRG.Modules.Exchange;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed record DailyAssignmentRow(
    Guid? Id, Guid? ScheduleWorkId, Guid WorkTypeId, Guid? SectionId, Guid UnitId, string Name,
    decimal? PlannedVolume, bool Excluded, string? Version, string State = "assigned", string? ScheduleWorkState = null,
    string? SectionName = null, string? UnitName = null, bool IsExtra = false);

internal static class DailyAssignmentComposition
{
    internal static IReadOnlyList<DailyAssignmentRow> Compose(
        Guid employee, DateOnly date, bool assigned,
        IReadOnlyList<DailyAssignmentScheduleWork> scheduled, IReadOnlyList<DailyAssignmentRow> decisions)
    {
        if (!assigned)
            return decisions;

        var alreadyDecided = decisions.Select(d => d.ScheduleWorkId).OfType<Guid>().ToHashSet();
        var candidates = scheduled.Where(w => !alreadyDecided.Contains(w.Id) && Eligible(w, employee, date));
        return decisions.Concat(candidates.Select(w => new DailyAssignmentRow(
                null, w.Id, w.WorkTypeId, w.SectionId, w.UnitId, w.Name, null, false, "0", ScheduleWorkState: "assigned")))
            .OrderBy(w => w.Name, StringComparer.CurrentCulture).ThenBy(w => w.ScheduleWorkId ?? w.Id)
            .ToArray();
    }

    internal static bool Eligible(DailyAssignmentScheduleWork work, Guid employee, DateOnly date) =>
        work.Start <= date && work.End >= date && work.Volume is not <= 0m && work.EmployeeIds.Contains(employee);

    internal static DailyAssignmentSchedule? SelectSource(
        Guid? configured, IReadOnlyList<DailyAssignmentSchedule> available) =>
        configured is { } id ? available.FirstOrDefault(s => s.Id == id)
            : available.Count == 1 ? available[0] : null;
}
