using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Endpoints;
using BHS.CRG.Modules.Plan.GrandSmeta;
using BHS.CRG.Modules.Plan.Import;
using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Modules.Plan.Matching;

internal sealed class RateMatchPreview(PlanDbContext db, IModuleWorkTypes workTypes, IModuleUnits units)
{
    internal async Task<PlanMark?> MarkAsync(ParsedLocalEstimate model, CancellationToken ct)
    {
        var candidates = model.Positions.Where(p => !p.IsInactive && EstimatePositionKinds.Of(p) == EstimateRowKind.Work)
            .Select(p => (p.Units, Key: RateMatchKey.Of(p.Code, model.Requisites.NormativeBase)))
            .Where(x => x.Key is not null).ToArray();
        var known = await RateMatching.FindAsync(db, candidates.Select(x => x.Key!), ct);
        var found = candidates.Where(x => known.ContainsKey(x.Key!.Hash))
            .Select(x => (x.Units, Match: known[x.Key!.Hash])).ToArray();
        if (found.Length == 0) return null;

        var sameUnit = found.Where(x => RateMatching.SameUnit(x.Units, x.Match.SourceUnit)).ToArray();
        var changed = found.Length - sameUnit.Length;
        var applicable = await AvailableAsync(sameUnit.Select(x => x.Match).DistinctBy(x => x.Id).ToArray(), ct);
        var ready = sameUnit.Where(x => applicable.Contains(x.Match.Id)).ToArray();
        var needsVolume = ready.Count(x => x.Match.Value.EffectiveAssignments.Any(a => a.Factor is null));
        return new PlanMark("assignmentTemplates",
            $"Запомненные сопоставления: {ready.Length - needsVolume}; " +
            $"нужен явный объём: {needsVolume}; изменилась единица расценки: {changed}; " +
            $"вид или единица недоступны: {sameUnit.Length - ready.Length}.");
    }

    private async Task<HashSet<Guid>> AvailableAsync(RateMatch[] templates, CancellationToken ct)
    {
        if (templates.Length == 0) return [];
        var assignments = templates.SelectMany(x => x.Value.EffectiveAssignments).ToArray();
        var workTypeIds = assignments.Select(x => x.WorkTypeId).Distinct().ToArray();
        var unitIds = assignments.Select(x => x.UnitId).Distinct().ToArray();
        var activeTypes = (await workTypes.GetAsync(workTypeIds, ct) ?? []).Where(x => !x.Archived)
            .Select(x => x.Id).ToHashSet();
        var activeUnits = (await units.GetAsync(unitIds, ct) ?? []).Where(x => !x.Archived)
            .Select(x => x.Id).ToHashSet();
        return templates.Where(x => x.Value.EffectiveAssignments.All(a =>
            activeTypes.Contains(a.WorkTypeId) && activeUnits.Contains(a.UnitId))).Select(x => x.Id).ToHashSet();
    }
}
