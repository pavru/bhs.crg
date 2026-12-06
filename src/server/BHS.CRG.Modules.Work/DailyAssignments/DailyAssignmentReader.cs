using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed record DailyAssignmentSourceView(
    string State, Guid? ConfiguredId, Guid? ScheduleId, string? Version,
    IReadOnlyList<DailyAssignmentSchedule> Options);

internal sealed record DailyAssignmentEmployeeView(
    Guid EmployeeId, string Name, bool Assigned, IReadOnlyList<DailyAssignmentRow> Items);

internal sealed record DailyAssignmentSiteView(
    Guid ConstructionId, string Name, DateOnly Date, DailyAssignmentSourceView? Source,
    IReadOnlyList<DailyAssignmentEmployeeView> Employees, IReadOnlyList<DailyAssignmentWorkBalance>? WorkBalances);

internal sealed record DailyAssignmentWorkBalance(
    Guid ScheduleWorkId, string Name, Guid UnitId, decimal? Total, decimal Accepted, decimal Submitted,
    decimal? Remaining, decimal? Available, string State, bool NeedsCrewReview);

public sealed class DailyAssignmentReader(
    WorkDbContext db, IModuleContracts contracts, IModuleEmployees employees, IModulePlanItems planItems, ReportReads reports)
{
    internal async Task<DailyAssignmentSiteView> ReadAsync(
        ModuleReader reader, ModuleConstruction site, DateOnly date, Guid? ownEmployeeId, CancellationToken ct)
    {
        var own = ownEmployeeId is not null;
        var assigned = await db.Assignments.AsNoTracking().Where(a => a.ConstructionId == site.Id
            && a.Kind == AssignmentKind.Installer && a.DateFrom <= date && a.DateTo >= date
            && (ownEmployeeId == null || a.EmployeeId == ownEmployeeId))
            .Select(a => a.EmployeeId).Distinct().ToListAsync(ct);
        var saved = await db.DailyAssignmentDecisions.Where(d => d.ConstructionId == site.Id && d.Date == date
            && (ownEmployeeId == null || d.EmployeeId == ownEmployeeId)).ToListAsync(ct);

        var known = await employees.GetAsync(assigned.Concat(saved.Select(d => d.EmployeeId)).Distinct().ToArray(), ct)
            ?? [];
        var eligible = assigned.ToHashSet();
        eligible.IntersectWith(known.Where(e => !e.Archived && e.NotWorkingOn(date) is null).Select(e => e.Id));
        var byEmployee = saved.ToLookup(d => d.EmployeeId);
        var (source, works) = await ReadScheduleAsync(reader, site.Id, own, ct);
        var facts = await reports.DailyAssignmentFactsAsync(reader, site.Id, own,
            works.Select(w => w.Id).ToArray(), saved.Select(d => d.Id).ToArray(), planItems, ct);
        var balances = works.Select(w => Balance(w, facts)).ToDictionary(b => b.ScheduleWorkId);
        var live = works.Where(w => balances[w.Id].State == "assigned").ToArray();
        var people = known.Where(e => eligible.Contains(e.Id) || byEmployee.Contains(e.Id))
            .OrderBy(e => e.FullName, StringComparer.CurrentCulture).ThenBy(e => e.Id)
            .Select(e =>
            {
                var decisions = byEmployee[e.Id].Select(d =>
                {
                    var state = d.Excluded ? "excluded" : facts.ByAssignment.GetValueOrDefault(d.Id).State(d.PlannedVolume);
                    if (state == "assigned" && d.ScheduleWorkId is { } id && balances.TryGetValue(id, out var balance))
                        state = balance.State;
                    return View(d) with { State = state };
                }).ToArray();
                var items = DailyAssignmentComposition.Compose(e.Id, date, eligible.Contains(e.Id), live, decisions);
                return new DailyAssignmentEmployeeView(e.Id, e.FullName, eligible.Contains(e.Id),
                    own ? items.Where(w => !w.Excluded).ToArray() : items);
            }).ToArray();
        var relevant = works.Where(w => saved.Any(d => d.ScheduleWorkId == w.Id)
            || w.EmployeeIds.Any(id => eligible.Contains(id) && DailyAssignmentComposition.Eligible(w, id, date)));
        return new(site.Id, site.Name, date, own ? null : source, people,
            own ? null : relevant.Select(w => balances[w.Id]).ToArray());
    }

    internal async Task<(DailyAssignmentSourceView Source, IReadOnlyList<DailyAssignmentScheduleWork> Works)>
        ReadScheduleAsync(ModuleReader reader, Guid site, bool own, CancellationToken ct)
    {
        var saved = await db.DailyAssignmentSources.SingleOrDefaultAsync(s => s.ConstructionId == site, ct);
        var version = saved is null ? "0" : db.VersionOf(saved);
        if (contracts.Get<IDailyAssignmentSchedules>() is not ModuleContractAnswer<IDailyAssignmentSchedules>.Connected connected)
            return (new("not-connected", saved?.ScheduleId, null, version, []), []);

        if (await connected.Contract.ListAsync(reader, site, own, ct)
            is not ContractAnswer<IReadOnlyList<DailyAssignmentSchedule>>.Shown list)
            return (new("hidden", saved?.ScheduleId, null, version, []), []);

        var selected = DailyAssignmentComposition.SelectSource(saved?.ScheduleId, list.Value);
        if (selected is null)
        {
            var state = saved is not null ? "missing" : list.Value.Count > 1 ? "choose" : "empty";
            return (new(state, saved?.ScheduleId, null, version, list.Value), []);
        }

        if (await connected.Contract.ReadAsync(reader, site, selected.Id, own, ct)
            is not ContractAnswer<IReadOnlyList<DailyAssignmentScheduleWork>>.Shown works)
            return (new("hidden", saved?.ScheduleId, null, version, []), []);

        return (new("ready", saved?.ScheduleId, selected.Id, version, list.Value), works.Value);
    }

    internal DailyAssignmentRow View(DailyAssignmentDecision row) =>
        new(row.Id, row.ScheduleWorkId, row.WorkTypeId, row.SectionId, row.UnitId, row.Name,
            row.PlannedVolume, row.Excluded, db.VersionOf(row), row.Excluded ? "excluded" : "assigned");

    private static DailyAssignmentWorkBalance Balance(DailyAssignmentScheduleWork work, DailyAssignmentFacts facts)
    {
        var amounts = facts.ByWork.GetValueOrDefault(work.Id);
        return new(work.Id, work.Name, work.UnitId, work.Volume, amounts.Accepted, amounts.Submitted,
            work.Volume is { } total ? Math.Max(0, total - amounts.Accepted) : null,
            work.Volume is { } plan ? Math.Max(0, plan - amounts.Accepted - amounts.Submitted) : null,
            amounts.State(work.Volume), facts.NeedsCrewReview.Contains(work.Id));
    }
}
