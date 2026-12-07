using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;

namespace BHS.CRG.Modules.Plan.Import;

internal static class AssignmentImport
{
    internal static async Task ResolveAsync(Estimate estimate, List<EstimateRowDraft> rows,
        List<UnmatchedImportRow> unmatched, IModulePlanItems items, CancellationToken ct)
    {
        var proposed = rows.Select((row, index) => (row, index)).Where(x => x.row.Assignments is { Count: > 0 }).ToArray();
        if (proposed.Length == 0) return;

        PlanItemKey Key(EstimateAssignmentDraft a) =>
            new(a.WorkTypeId, estimate.ConstructionId, estimate.SectionId, a.UnitId);

        var keys = proposed.SelectMany(x => x.row.Assignments!).Select(Key).Distinct().ToArray();
        var positions = await items.FindOrCreateManyAsync(keys, ct);
        var refusals = positions.Refusals.ToDictionary(x => x.Key, x => x.Reason);
        foreach (var (row, index) in proposed)
        {
            var source = row.Assignments!;
            var invalid = source.Select(Key).Where(key => !positions.Items.ContainsKey(key)).ToArray();
            if (invalid.Length > 0)
            {
                rows[index] = row with { Assignments = null, RateMatchId = null };
                unmatched.Add(new(index + 1, refusals.GetValueOrDefault(invalid[0], "Позиция перечня работ не заведена.")));
                continue;
            }

            var assigned = source.Select(x => x with { PlanItemId = positions.Items[Key(x)].Id }).ToArray();
            if (assigned.Any(x => x.IsExplicit && x.Volume is null))
            {
                rows[index] = row with { Assignments = assigned };
                unmatched.Add(new(index + 1, "Запомненный набор требует явного объёма для новой строки."));
                continue;
            }

            var primary = assigned.Single(x => x.IsPrimary);
            rows[index] = row with
            {
                Assignments = assigned, WorkTypeId = primary.WorkTypeId, UnitId = primary.UnitId,
                PlanItemId = primary.PlanItemId, Factor = primary.Factor, Volume = primary.Volume,
            };
        }
    }
}
