using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Schedules;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.PositionProgress;

internal sealed record SourceRevision(Guid Id, Guid? SectionId, string EstimateName, int Number,
    bool Current, DateTimeOffset Imported, DateTimeOffset? Matched, DateTimeOffset? Distributed);

internal sealed record ProgressTarget(SourceRevision Revision, SchedulePart Plan)
{
    internal Guid AssignmentId => Plan.Key.Assignment;
    internal FactPart Part(decimal volume) => new(Revision.Id, Plan.RowId, AssignmentId, volume);
}

internal sealed record ProgressScheduleWork(Guid Id, Guid PlanItemId, Guid? SectionId,
    Guid? RevisionId, Guid? RowId, Guid? AssignmentId, Guid? HistoricalUnit = null);

internal sealed class PositionProgressSources
{
    private readonly Dictionary<Guid, ModulePlanItem> positions;
    private readonly ILookup<PlanItemKey, ProgressTarget> targets;
    private readonly Dictionary<Guid, ProgressScheduleWork> scheduled;
    private readonly ILookup<(Guid PlanItemId, Guid? SectionId), ProgressScheduleWork> scheduledByPosition;
    private readonly Dictionary<Guid, string> sections;
    private readonly TimeZoneInfo timeZone;

    internal PositionProgressSources(IEnumerable<ModulePlanItem> positions, IReadOnlyList<ProgressTarget> targets,
        IEnumerable<ProgressScheduleWork> scheduled, ModuleConstruction site)
    {
        this.positions = positions.ToDictionary(p => p.Id);
        this.targets = targets.ToLookup(t => t.Plan.Item);
        this.scheduled = scheduled.ToDictionary(w => w.Id);
        scheduledByPosition = this.scheduled.Values.ToLookup(w => (w.PlanItemId, w.SectionId));
        sections = site.Sections.ToDictionary(section => section.Id, section => section.Name);
        timeZone = TimeZoneInfo.FindSystemTimeZoneById(site.TimeZoneId);
        Targets = targets;
    }

    internal IReadOnlyList<ProgressTarget> Targets { get; }
    internal ModulePlanItem? Position(Guid id) => positions.GetValueOrDefault(id);
    internal string? Section(Guid? id) => id is { } sectionId ? sections.GetValueOrDefault(sectionId) : null;

    internal ProgressTarget[] Candidates(Guid planItemId, Guid? sectionId) =>
        positions.TryGetValue(planItemId, out var item) && item.Key.SectionId == sectionId ? targets[item.Key].ToArray() : [];

    internal (bool Known, ProgressTarget? Target) Trace(Guid workId, Guid planItemId, Guid? sectionId)
    {
        if (!scheduled.TryGetValue(workId, out var work) || work.PlanItemId != planItemId || work.SectionId != sectionId
            || (work.HistoricalUnit is { } unit && Position(planItemId)?.Key.UnitId != unit))
            return (false, null);
        if (work.RowId is null) return (true, null);
        var matches = Candidates(planItemId, sectionId)
            .Where(t => t.Plan.RowId == work.RowId && t.Revision.Id == work.RevisionId
                && (work.AssignmentId is null || t.AssignmentId == work.AssignmentId)).ToArray();
        return matches.Length == 1 ? (true, matches[0]) : (false, null);
    }

    internal ProgressTarget? Automatic(Guid planItemId, Guid? sectionId, DateOnly day, ProgressTarget[] candidates)
    {
        if (candidates is not [{ Plan.IsPrimary: true, Revision.Current: true } target])
            return null;
        if (scheduledByPosition[(planItemId, sectionId)].Any(work =>
                work.RowId != target.Plan.RowId || work.RevisionId != target.Revision.Id
                || (work.AssignmentId is { } assignment && assignment != target.AssignmentId)))
            return null;

        var revision = target.Revision;
        var stable = new[] { revision.Imported, revision.Matched ?? revision.Imported, revision.Distributed ?? revision.Imported }.Max();
        // День факта не хранит время работы внутри смены. В день изменения признак однозначности не выводится.
        return DateOnly.FromDateTime(TimeZoneInfo.ConvertTime(stable, timeZone).DateTime) < day ? target : null;
    }

    internal static async Task<PositionProgressSources> ReadAsync(PlanDbContext db, IModulePlanItems items,
        ModuleConstruction site, CancellationToken ct)
    {
        var revisions = await (from estimate in db.Estimates.AsNoTracking()
                               where estimate.ConstructionId == site.Id
                               join revision in db.EstimateRevisions.AsNoTracking() on estimate.Id equals revision.EstimateId
                               join distribution in db.RevisionDistributions.AsNoTracking()
                                   on revision.Id equals distribution.RevisionId into distributions
                               from distribution in distributions.DefaultIfEmpty()
                               select new SourceRevision(revision.Id, estimate.SectionId, estimate.Name,
                                   revision.Number, estimate.CurrentRevisionId == revision.Id, revision.ImportedAt,
                                   revision.MatchedAt, distribution == null ? null : distribution.ChangedAt)).ToListAsync(ct);
        var plans = await ScheduleSource.ReadManyAsync(db, null, site.Id,
            revisions.ToDictionary(r => r.Id, r => r.SectionId), ct);
        var targets = revisions.SelectMany(r => plans[r.Id].Parts.Select(p => new ProgressTarget(r, p))).ToArray();
        var active = await (from schedule in db.Schedules.AsNoTracking()
                            where schedule.ConstructionId == site.Id
                            join work in db.ScheduleWorks.AsNoTracking() on schedule.Id equals work.ScheduleId
                            select new ProgressScheduleWork(work.Id, work.PlanItemId, work.SectionId, schedule.RevisionId,
                                work.SourceRowId, work.SourceAssignmentId, null)).ToListAsync(ct);
        var history = await db.DeletedScheduleWorks.AsNoTracking().Where(w => w.ConstructionId == site.Id)
            .Select(w => new ProgressScheduleWork(w.WorkId, w.PlanItemId, w.SectionId,
                w.RevisionId, w.RowId, w.AssignmentId, w.UnitId)).ToListAsync(ct);
        return new(await items.ForSitesAsync([site.Id], ct), targets, active.Concat(history), site);
    }
}
