using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Endpoints;
using BHS.CRG.Modules.Plan.GrandSmeta;
using BHS.CRG.Modules.Plan.Import;

namespace BHS.CRG.Modules.Plan.Matching;

internal static class RateMatchPreview
{
    internal static async Task<PlanMark?> MarkAsync(PlanDbContext db, ParsedLocalEstimate model, CancellationToken ct)
    {
        var candidates = model.Positions.Where(p => !p.IsInactive && EstimatePositionKinds.Of(p) == EstimateRowKind.Work)
            .Select(p => (p.Units, Key: RateMatchKey.Of(p.Code, model.Requisites.NormativeBase)))
            .Where(x => x.Key is not null).ToArray();
        var known = await RateMatching.FindAsync(db, candidates.Select(x => x.Key!), ct);
        var found = candidates.Where(x => known.ContainsKey(x.Key!.Hash))
            .Select(x => (x.Units, Match: known[x.Key!.Hash])).ToArray();
        if (found.Length == 0) return null;

        var changed = found.Count(x => !RateMatching.SameUnit(x.Units, x.Match.SourceUnit));
        var needsVolume = found.Count(x => RateMatching.SameUnit(x.Units, x.Match.SourceUnit)
            && x.Match.Value.EffectiveAssignments.Any(a => a.Factor is null));
        return new PlanMark("assignmentTemplates",
            $"Запомненные сопоставления: {found.Length - changed - needsVolume}; " +
            $"нужен явный объём: {needsVolume}; изменилась единица расценки: {changed}.");
    }
}
