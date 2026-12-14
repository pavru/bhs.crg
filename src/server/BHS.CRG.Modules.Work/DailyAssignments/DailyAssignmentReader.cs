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
    IReadOnlyList<DailyAssignmentEmployeeView> Employees, IReadOnlyList<DailyAssignmentWorkBalance>? WorkBalances,
    IReadOnlyList<ModuleSection>? Sections);

internal sealed record DailyAssignmentWorkBalance(
    Guid ScheduleWorkId, string Name, Guid UnitId, decimal? Total, decimal Accepted, decimal Submitted,
    decimal? Remaining, decimal? Available, string State, bool NeedsCrewReview, string? UnitName = null);

public sealed class DailyAssignmentReader(
    WorkDbContext db, IModuleContracts contracts, IModuleEmployees employees, IModulePlanItems planItems,
    IModuleUnits units, ReportReads reports)
{
    internal Task<DailyAssignmentSiteView> ReadAsync(
        ModuleReader reader, ModuleConstruction site, DateOnly date, Guid? ownEmployeeId, CancellationToken ct) =>
        ReadAsync(site, date, ownEmployeeId, reader, ct);

    internal Task<DailyAssignmentSiteView> ReadForFieldAsync(
        ModuleConstruction site, DateOnly date, Guid employeeId, CancellationToken ct) =>
        ReadAsync(site, date, employeeId, null, ct);

    internal async Task<IReadOnlyList<DailyAssignmentRow>> ExtraRowsAsync(
        ModuleConstruction site, DateOnly date, Guid employeeId, CancellationToken ct)
    {
        var view = await ReadExtraAsync(site, date, ct, employeeId);
        return view.Employees.SelectMany(e => e.Items).Where(row => !row.Excluded).ToArray();
    }

    internal async Task<DailyAssignmentSiteView> ReadExtraAsync(
        ModuleConstruction site, DateOnly date, CancellationToken ct, Guid? ownEmployeeId = null)
    {
        var decisions = await db.DailyAssignmentDecisions.Where(d => d.ConstructionId == site.Id && d.Date == date
            && d.IsExtra && (ownEmployeeId == null || d.EmployeeId == ownEmployeeId)).ToListAsync(ct);
        var ids = decisions.Select(d => d.EmployeeId).Distinct().ToArray();
        var known = await employees.GetAsync(ids, ct) ?? [];
        var names = known.ToDictionary(e => e.Id, e => e.FullName);
        var assigned = await db.Assignments.AsNoTracking().Where(a => a.ConstructionId == site.Id
            && a.Kind == AssignmentKind.Installer && a.DateFrom <= date && (a.DateTo == null || a.DateTo >= date)
            && ids.Contains(a.EmployeeId)).Select(a => a.EmployeeId).ToListAsync(ct);
        var facts = await reports.DailyAssignmentFactsForSiteAsync(site.Id, [], decisions.Select(d => d.Id).ToArray(),
            planItems, ct);
        var people = decisions.GroupBy(d => d.EmployeeId).Select(group => new DailyAssignmentEmployeeView(
            group.Key, names.GetValueOrDefault(group.Key, "Сотрудник удалён"), assigned.Contains(group.Key),
            group.OrderBy(d => d.Name).ThenBy(d => d.Id).Select(d => View(d) with
            {
                State = d.Excluded ? "excluded" : facts.ByAssignment.GetValueOrDefault(d.Id).State(d.PlannedVolume),
            }).ToArray())).OrderBy(e => e.Name).ThenBy(e => e.EmployeeId).ToArray();
        return await WithLabelsAsync(new(site.Id, site.Name, date, null, people, null, site.Sections), site.Sections, ct);
    }

    private async Task<DailyAssignmentSiteView> ReadAsync(
        ModuleConstruction site, DateOnly date, Guid? ownEmployeeId, ModuleReader? reader, CancellationToken ct)
    {
        var own = ownEmployeeId is not null;
        var assigned = await db.Assignments.AsNoTracking().Where(a => a.ConstructionId == site.Id
            && a.Kind == AssignmentKind.Installer && a.DateFrom <= date && (a.DateTo == null || a.DateTo >= date)
            && (ownEmployeeId == null || a.EmployeeId == ownEmployeeId))
            .Select(a => a.EmployeeId).Distinct().ToListAsync(ct);
        var saved = await db.DailyAssignmentDecisions.Where(d => d.ConstructionId == site.Id && d.Date == date
            && (ownEmployeeId == null ? !d.IsExtra : d.EmployeeId == ownEmployeeId)).ToListAsync(ct);

        var known = await employees.GetAsync(assigned.Concat(saved.Select(d => d.EmployeeId)).Distinct().ToArray(), ct)
            ?? [];
        var eligible = assigned.ToHashSet();
        eligible.IntersectWith(known.Where(e => !e.Archived && e.NotWorkingOn(date) is null).Select(e => e.Id));
        var byEmployee = saved.ToLookup(d => d.EmployeeId);
        var (source, works) = reader is null
            ? (null, await FieldWorksAsync(site.Id, ownEmployeeId!.Value, ct))
            : await ReadScheduleAsync(reader, site.Id, own, ct);
        var workIds = works.Select(w => w.Id).ToArray();
        var savedIds = saved.Select(d => d.Id).ToArray();
        var facts = reader is null
            ? await reports.DailyAssignmentFactsForSiteAsync(site.Id, workIds, savedIds, planItems, ct)
            : await reports.DailyAssignmentFactsAsync(reader, site.Id, own, workIds, savedIds, planItems, ct);
        var balances = works.Select(w => Balance(w, facts)).ToDictionary(b => b.ScheduleWorkId);
        var live = works.Where(w => balances[w.Id].State == "assigned").ToArray();
        var people = known.Where(e => eligible.Contains(e.Id) || byEmployee.Contains(e.Id))
            .OrderBy(e => e.FullName, StringComparer.CurrentCulture).ThenBy(e => e.Id)
            .Select(e =>
            {
                var decisions = byEmployee[e.Id].Select(d =>
                {
                    var state = d.Excluded ? "excluded" : facts.ByAssignment.GetValueOrDefault(d.Id).State(d.PlannedVolume);
                    var scheduleWorkState = d.ScheduleWorkId is { } id ? balances.GetValueOrDefault(id)?.State : null;
                    return View(d) with { State = state, ScheduleWorkState = scheduleWorkState };
                }).ToArray();
                var items = DailyAssignmentComposition.Compose(e.Id, date, eligible.Contains(e.Id), live, decisions);
                return new DailyAssignmentEmployeeView(e.Id, e.FullName, eligible.Contains(e.Id),
                    own ? items.Where(w => !w.Excluded).ToArray() : items);
            }).ToArray();
        var relevant = own ? null : works.Where(w => saved.Any(d => d.ScheduleWorkId == w.Id)
            || w.EmployeeIds.Any(id => eligible.Contains(id) && DailyAssignmentComposition.Eligible(w, id, date)))
            .Select(w => balances[w.Id]).ToArray();
        return await WithLabelsAsync(new(site.Id, site.Name, date, own ? null : source, people,
            relevant, own ? null : site.Sections), site.Sections, ct);
    }

    private async Task<DailyAssignmentSiteView> WithLabelsAsync(
        DailyAssignmentSiteView view, IReadOnlyList<ModuleSection> sections, CancellationToken ct)
    {
        var unitIds = view.Employees.SelectMany(e => e.Items.Select(r => r.UnitId))
            .Concat(view.WorkBalances?.Select(b => b.UnitId) ?? []).Distinct().ToArray();
        if (unitIds.Length == 0) return view;

        var names = (await units.GetAsync(unitIds, ct) ?? []).ToDictionary(u => u.Id, u => u.Name);
        var sectionNames = sections.ToDictionary(s => s.Id, s => s.Name);
        return view with
        {
            Employees = view.Employees.Select(e => e with
            {
                Items = e.Items.Select(r => r with
                {
                    UnitName = names.GetValueOrDefault(r.UnitId),
                    SectionName = r.SectionId is { } section ? sectionNames.GetValueOrDefault(section) : null,
                }).ToArray(),
            }).ToArray(),
            WorkBalances = view.WorkBalances?.Select(b => b with { UnitName = names.GetValueOrDefault(b.UnitId) }).ToArray(),
        };
    }

    private async Task<IReadOnlyList<DailyAssignmentScheduleWork>> FieldWorksAsync(
        Guid site, Guid employeeId, CancellationToken ct)
    {
        if (contracts.Get<IDailyAssignmentSchedules>() is not ModuleContractAnswer<IDailyAssignmentSchedules>.Connected connected)
            return [];
        var configured = await db.DailyAssignmentSources.Where(s => s.ConstructionId == site)
            .Select(s => (Guid?)s.ScheduleId).SingleOrDefaultAsync(ct);
        return await connected.Contract.ReadForFieldAsync(site, configured, employeeId, ct);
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
        new(row.Id, row.ScheduleWorkId, row.WorkTypeId!.Value, row.SectionId, row.UnitId!.Value, row.Name,
            row.PlannedVolume, row.Excluded, db.VersionOf(row), row.Excluded ? "excluded" : "assigned", IsExtra: row.IsExtra);

    private static DailyAssignmentWorkBalance Balance(DailyAssignmentScheduleWork work, DailyAssignmentFacts facts)
    {
        var amounts = facts.ByWork.GetValueOrDefault(work.Id);
        return new(work.Id, work.Name, work.UnitId, work.Volume, amounts.Accepted, amounts.Submitted,
            work.Volume is { } total ? Math.Max(0, total - amounts.Accepted) : null,
            work.Volume is { } plan ? Math.Max(0, plan - amounts.Accepted - amounts.Submitted) : null,
            amounts.State(work.Volume), facts.NeedsCrewReview.Contains(work.Id));
    }
}
