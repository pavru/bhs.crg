using System.Data;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Crew;
using BHS.CRG.Modules.Work.DailyAssignments;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Data;

public sealed partial class ReportReads
{
    internal Task<DailyAssignmentFacts> DailyAssignmentFactsAsync(ModuleReader reader, Guid site, bool own,
        Guid[] workIds, Guid[] assignmentIds, IModulePlanItems planItems, CancellationToken ct)
    {
        var permitted = !reader.IsSystem && (own ? reader.Allows(WorkModule.ReportOwn)
            : reader.Allows(WorkModule.Assign));
        if (!permitted)
            throw new ForbiddenException("Нет права читать объёмы дневного задания.");
        return DailyAssignmentFactsForSiteAsync(site, workIds, assignmentIds, planItems, ct);
    }

    // Work проверяет полевой допуск и охват; агрегаты остаются внутри расчёта состава задания.
    internal async Task<DailyAssignmentFacts> DailyAssignmentFactsForSiteAsync(
        Guid site, Guid[] workIds, Guid[] assignmentIds, IModulePlanItems planItems, CancellationToken ct)
    {
        if (workIds.Length == 0 && assignmentIds.Length == 0)
            return new();

        await using var tx = db.Database.CurrentTransaction is null
            ? await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct) : null;
        var reach = ModuleReach.OfSites([site]);
        var viewer = ReportViewer.Of(reach);
        var reports = Visible(viewer).AsNoTracking()
            .Where(r => r.Status == ReportStatus.Accepted || r.Status == ReportStatus.Submitted);
        var inputs = await ReadAssignmentFactInputsAsync(reports, workIds, assignmentIds, ct);
        var facts = new DailyAssignmentFacts();
        foreach (var line in inputs.Where(l => !l.IsCrew))
            facts.Add(line.AssignmentId, line.WorkId, line.Volume, line.Status == ReportStatus.Accepted);

        await AddCrewAssignmentFactsAsync(facts, inputs.Where(l => l.IsCrew).ToArray(), viewer, planItems, ct);
        if (tx is not null)
            await tx.CommitAsync(ct);
        return facts;
    }

    private Task<List<AssignmentFactInput>> ReadAssignmentFactInputsAsync(
        IQueryable<Report> reports, Guid[]? workIds, Guid[]? assignmentIds, CancellationToken ct)
    {
        var all = workIds is null && assignmentIds is null;
        var wantedWorks = workIds ?? [];
        var wantedAssignments = assignmentIds ?? [];
        var forVolume = from report in reports
                        from line in report.Lines
                        join decision in db.DailyAssignmentDecisions.AsNoTracking()
                            on line.DailyAssignmentId equals (Guid?)decision.Id into decisions
                        from decision in decisions.DefaultIfEmpty()
                        join credit in db.DailyAssignmentCredits.AsNoTracking()
                            on line.Id equals credit.LineId into credits
                        from credit in credits.DefaultIfEmpty()
                        let compatibleDecision = decision != null && decision.EmployeeId == report.EmployeeId
                            && decision.Date == report.Date && decision.ConstructionId == report.ConstructionId
                            && decision.WorkTypeId == line.WorkTypeId && decision.SectionId == line.SectionId
                            && decision.UnitId == line.UnitId
                        let compatibleCredit = credit != null && line.DailyAssignmentId == null
                            && credit.WorkTypeId == line.WorkTypeId && credit.SectionId == line.SectionId
                            && credit.UnitId == line.UnitId
                        let assignmentId = compatibleDecision ? line.DailyAssignmentId : null
                        let workId = compatibleDecision ? decision!.ScheduleWorkId
                            : compatibleCredit ? (Guid?)credit!.ScheduleWorkId : null
                        let rejectedLink = (decision != null && decision.ScheduleWorkId != null && !compatibleDecision)
                            || (credit != null && line.DailyAssignmentId == null && !compatibleCredit)
                        where all || (assignmentId != null && wantedAssignments.Contains(assignmentId.Value))
                            || (workId != null && wantedWorks.Contains(workId.Value))
                        select new AssignmentFactInput(line.Id, assignmentId, workId, report.Date,
                            line.WorkTypeId!.Value, line.Volume!.Value, line.IsCrew, report.Status, rejectedLink);
        return forVolume.ToListAsync(ct);
    }

    private async Task AddCrewAssignmentFactsAsync(DailyAssignmentFacts facts, AssignmentFactInput[] linked,
        ReportViewer viewer, IModulePlanItems planItems, CancellationToken ct)
    {
        if (linked.Length == 0)
            return;

        var dates = linked.Select(l => l.Date).Distinct().ToArray();
        var types = linked.Select(l => l.WorkTypeId).Distinct().ToArray();
        var candidates = CrewGroups(viewer.Reach).AsNoTracking()
            .Where(g => dates.Contains(g.Date) && types.Contains(g.WorkTypeId));
        var groups = await candidates.ToListAsync(ct);
        var lines = await CrewLinesAsync(viewer, candidates, ct);
        var positions = await CrewPublication.ReadPositionsAsync(planItems, lines.Select(l => l.PlanItemId), ct);
        var byLine = linked.ToDictionary(l => l.Id);
        var byGroup = lines.ToLookup(l => l.GroupId);
        foreach (var group in groups)
        {
            var groupLines = byGroup[group.Id].ToArray();
            var attributions = groupLines.Where(l => byLine.ContainsKey(l.Id)).Select(l => byLine[l.Id]).ToArray();
            if (attributions.Length == 0)
                continue;

            var workIds = attributions.Select(a => a.WorkId).Distinct().ToArray();
            var assignmentIds = attributions.Select(a => a.AssignmentId).Distinct().ToArray();
            var publication = CrewPublication.Classify(group, groupLines, [], positions);
            var uniqueTarget = workIds.Length == 1 && (workIds[0] is not null
                || (assignmentIds.Length == 1 && assignmentIds[0] is not null));
            var validVolume = group.State == "approved" && group.Total is not null
                && publication.Keys.Count == 1 && publication.Keys[0].Valid && publication.Keys[0].UnitId == group.UnitId;
            if (attributions.Length != groupLines.Length || !uniqueTarget || !validVolume)
            {
                foreach (var workId in workIds.OfType<Guid>())
                    facts.NeedsCrewReview.Add(workId);
                continue;
            }

            facts.Add(assignmentIds.Length == 1 ? assignmentIds[0] : null, workIds[0], group.Total!.Value,
                publication.Published);
        }
    }
}

internal sealed record AssignmentFactInput(Guid Id, Guid? AssignmentId, Guid? WorkId, DateOnly Date,
    Guid WorkTypeId, decimal Volume, bool IsCrew, ReportStatus Status, bool RejectedLink);
