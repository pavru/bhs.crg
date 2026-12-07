using System.Data;
using System.Security.Cryptography;
using System.Text;
using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Access;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work.Crew;
using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Exchange;

internal sealed class ActualWorksProvider(WorkDbContext db, ReportReads reads, IModulePlanItems planItems)
    : IActualWorks, IEstimateActualWorks
{
    public IReadOnlyList<string> AnswerPermissions { get; } = Array.AsReadOnly(new[] { WorkModule.FactsRead });

    private sealed record Contribution(ActualWork Work, Guid SourceId, string Revision,
        Guid? ScheduleWorkId, bool NeedsReview, string? CrewLinks = null);

    public async Task<ContractAnswer<ActualWorksAnswer>> ReadAsync(
        ModuleReader reader, ActualWorksQuery query, CancellationToken ct = default)
    {
        if (ContractAnswer.Refusal<ActualWorksAnswer>(reader, WorkModule.FactsRead) is { } refusal) return refusal;
        var (items, diagnostics) = await ReadContributionsAsync(reader, query, false, ct);
        var result = items.Select(i => i.Work)
            .GroupBy(i => (i.PlanItemId, i.Date, i.Shift, i.SectionId))
            .Select(g => new ActualWork(g.Key.PlanItemId, g.Key.Date, g.Key.Shift, g.Key.SectionId, g.Sum(i => i.Volume)))
            .OrderBy(i => i.Date).ThenBy(i => i.Shift, StringComparer.Ordinal).ThenBy(i => i.PlanItemId).ToArray();
        return ContractAnswer.Shown(new ActualWorksAnswer(result, diagnostics));
    }

    public async Task<ContractAnswer<EstimateActualWorksAnswer>> ReadForEstimateAsync(
        ModuleReader reader, ActualWorksQuery query, CancellationToken ct = default)
    {
        if (ContractAnswer.Refusal<EstimateActualWorksAnswer>(reader, WorkModule.FactsRead) is { } refusal) return refusal;
        var (items, diagnostics) = await ReadContributionsAsync(reader, query, true, ct);
        var result = items.GroupBy(i => (i.Work.PlanItemId, i.Work.Date, i.Work.Shift, i.Work.SectionId, i.ScheduleWorkId))
            .Select(g => new EstimateActualWork(
                new(g.Key.PlanItemId, g.Key.Date, g.Key.Shift, g.Key.SectionId, g.Sum(i => i.Work.Volume)),
                g.Key.ScheduleWorkId, Fingerprint(g), g.Any(i => i.NeedsReview)))
            .OrderBy(i => i.Work.Date).ThenBy(i => i.Work.Shift, StringComparer.Ordinal)
            .ThenBy(i => i.Work.PlanItemId).ThenBy(i => i.Work.SectionId).ThenBy(i => i.ScheduleWorkId).ToArray();
        return ContractAnswer.Shown(new EstimateActualWorksAnswer(result, diagnostics));
    }

    private async Task<(IReadOnlyList<Contribution> Items, ActualWorksDiagnostics Diagnostics)> ReadContributionsAsync(
        ModuleReader reader, ActualWorksQuery query, bool withSources, CancellationToken ct)
    {
        if (query.From > query.To)
            throw new InvalidRequestException("Начало периода (from) позже его конца (to).");

        // Подача, приёмка, исправление и утверждение могут менять разные части ответа.
        await using var tx = await db.Database.BeginTransactionAsync(IsolationLevel.RepeatableRead, ct);
        var inputs = await reads.ActualWorksAsync(reader, query, withSources, ct);
        var ids = inputs.AcceptedLines.Select(l => l.PlanItemId).Concat(inputs.CrewLines.Select(l => l.PlanItemId));
        var positions = await CrewPublication.ReadPositionsAsync(planItems, ids, ct);
        await tx.CommitAsync(ct);

        return Publish(query, inputs, positions);
    }

    private static (IReadOnlyList<Contribution>, ActualWorksDiagnostics) Publish(
        ActualWorksQuery query, ActualWorksInputs inputs, IReadOnlyDictionary<Guid, PlanItemKey> positions)
    {
        var items = new List<Contribution>();
        var withoutPlanItem = 0;
        foreach (var line in inputs.AcceptedLines)
        {
            if (!CrewPublication.PositionMatches(positions, line.PlanItemId,
                    new(line.WorkTypeId, query.ConstructionId, line.SectionId, line.UnitId)))
                withoutPlanItem++;
            else if (!line.IsCrew)
            {
                var source = inputs.Sources?.GetValueOrDefault(line.Id);
                items.Add(new(new(line.PlanItemId, line.Date, Report.ShiftCode(line.Shift), line.SectionId, line.Volume),
                    line.Id, FormattableString.Invariant($"{line.UpdatedAt.UtcTicks}"), source?.WorkId,
                    source?.RejectedLink == true));
            }
        }

        var lines = inputs.CrewLines.ToLookup(l => l.GroupId);
        var submitted = inputs.SubmittedEmployees.ToLookup(e => e.Shift, e => e.EmployeeId);
        var reasons = new Dictionary<CrewFactExclusion, int>();
        var unsubmitted = 0;
        foreach (var group in inputs.Groups)
        {
            var groupLines = lines[group.Id].ToArray();
            var publication = CrewPublication.Classify(group, groupLines, submitted[group.ShiftKey], positions);
            unsubmitted += publication.Unsubmitted;
            if (publication.Exclusion is { } reason)
                reasons[reason] = reasons.GetValueOrDefault(reason) + 1;
            if (publication.Published)
            {
                var key = publication.Keys.Single();
                var work = new ActualWork(key.PlanItemId, group.Date, Report.ShiftCode(group.Shift), key.SectionId, group.Total!.Value);
                items.Add(CrewContribution(work, group, groupLines, inputs.Sources));
            }
        }

        var wanted = query.PlanItemIds?.ToHashSet();
        var filtered = items.Where(i => (query.SectionId is null || i.Work.SectionId == query.SectionId)
                                       && (wanted is null || wanted.Contains(i.Work.PlanItemId)))
            .ToArray();
        var diagnostics = new ActualWorksDiagnostics(
            new(query.ConstructionId, query.From, query.To), inputs.AwaitingAcceptance, reasons.Values.Sum(),
            reasons.OrderBy(r => r.Key).Select(r => new CrewFactExclusionCount(r.Key, r.Value)).ToArray(),
            withoutPlanItem, unsubmitted);
        return (filtered, diagnostics);
    }

    private static Contribution CrewContribution(ActualWork work, CrewGroupRecord group, CrewGroupLine[] lines,
        IReadOnlyDictionary<Guid, AssignmentFactInput>? sources)
    {
        var revision = FormattableString.Invariant($"{group.InputRevision:N}:{group.Version}");
        if (sources is null) return new(work, group.Id, revision, null, false);

        var links = lines.Select(line => (line.Id, Source: sources.GetValueOrDefault(line.Id))).ToArray();
        var targets = links.Select(link => link.Source?.WorkId).Distinct().ToArray();
        var needsReview = targets.Length != 1 || links.Any(link => link.Source?.RejectedLink == true);
        var evidence = string.Join(';', links.OrderBy(link => link.Id)
            .Select(link => $"{link.Id:N}:{link.Source?.WorkId:N}:{link.Source?.RejectedLink}"));
        return new(work, group.Id, revision, needsReview ? null : targets[0], needsReview, evidence);
    }

    private static string Fingerprint(IEnumerable<Contribution> items) => Convert.ToHexString(SHA256.HashData(
        Encoding.UTF8.GetBytes(string.Join('\n', items.OrderBy(i => i.SourceId).Select(i => FormattableString.Invariant(
            $"{i.SourceId:N}:{i.Revision}:{i.Work.Volume:G29}:{i.ScheduleWorkId:N}:{i.NeedsReview}:{i.CrewLinks}"))))));
}
