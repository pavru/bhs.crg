using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Matching;

public sealed record WorkAssignmentChoice(Guid WorkTypeId, Guid? UnitId, bool IsPrimary,
    string Mode, decimal? Factor, decimal? Volume);

internal sealed record ResolvedWorkAssignment(ModuleWorkType WorkType, ModuleUnit Unit, bool IsPrimary,
    AssignmentVolumeMode Mode, decimal? Factor, decimal? ExplicitVolume)
{
    internal decimal? Quantity(decimal? sourceVolume)
    {
        if (Mode == AssignmentVolumeMode.Explicit) return ExplicitVolume;
        if (sourceVolume is not { } source) return null;
        try
        {
            return WorkAssignmentSet.Precise(decimal.Round(source * Factor!.Value, 6, MidpointRounding.AwayFromZero),
                "Результат пересчёта");
        }
        catch (OverflowException)
        {
            throw new InvalidRequestException("Результат пересчёта больше допустимого объёма.");
        }
    }
}

internal static class WorkAssignmentSet
{
    internal static IReadOnlyList<WorkAssignmentChoice> Single(RateChoice choice) =>
        [new(choice.WorkTypeId, choice.UnitId, true, "factor", choice.Factor, null)];

    internal static void Validate(IReadOnlyList<WorkAssignmentChoice> choices)
    {
        if (choices.Count == 0 || choices.Count(x => x.IsPrimary) != 1)
            throw new InvalidRequestException("Назовите ровно один основной вид работы.");
        if (choices.Select(x => x.WorkTypeId).Distinct().Count() != choices.Count)
            throw new InvalidRequestException("Один вид работы можно назначить строке только один раз.");
        foreach (var choice in choices)
        {
            if (choice.Mode == "explicit")
            {
                if (choice.Factor is not null)
                    throw new InvalidRequestException("При явном объёме коэффициент не задаётся.");
                if (choice.Volume is { } volume)
                {
                    if (volume < 0) throw new InvalidRequestException("Явный объём не может быть отрицательным.");
                    Precise(volume, "Явный объём");
                }
            }
            else if (choice.Mode != "factor" || choice.Volume is not null)
                throw new InvalidRequestException("Назовите способ задания объёма: explicit или factor. При пересчёте не задавайте явный объём.");
        }
    }

    internal static decimal Precise(decimal value, string label)
    {
        if (value is <= -1_000_000_000_000m or >= 1_000_000_000_000m || decimal.Round(value, 6) != value)
            throw new InvalidRequestException($"{label} должен содержать до двенадцати целых и шести дробных знаков.");
        return value;
    }

    internal static Task<List<EstimateWorkAssignment>> ReadAsync(PlanDbContext db, Guid row, CancellationToken ct) =>
        db.EstimateWorkAssignments.Where(x => x.RowId == row).ToListAsync(ct);

    internal static bool Same(EstimateRow row, IReadOnlyList<EstimateWorkAssignment> previous,
        IReadOnlyList<ResolvedWorkAssignment> choices)
    {
        if (previous.Count == 0 && choices is [{ Mode: AssignmentVolumeMode.Factor } one])
            return row.MatchedAs(one.WorkType.Id, one.Unit.Id, one.Factor!.Value);
        return previous.Count == choices.Count && choices.All(choice => previous.Any(old =>
            old.WorkTypeId == choice.WorkType.Id && old.UnitId == choice.Unit.Id && old.IsPrimary == choice.IsPrimary
            && old.Mode == choice.Mode && old.Factor == choice.Factor && old.Volume == choice.Quantity(row.SourceVolume)
            && old.PlanItemId.HasValue));
    }

    internal static bool CompletesSavedSet(IReadOnlyList<EstimateWorkAssignment> previous,
        IReadOnlyList<ResolvedWorkAssignment> choices) =>
        previous.Count == choices.Count && choices.All(choice => previous.Any(old =>
            old.WorkTypeId == choice.WorkType.Id && old.UnitId == choice.Unit.Id && old.IsPrimary == choice.IsPrimary
            && old.Mode == choice.Mode && old.Factor == choice.Factor
            && (old.Mode == AssignmentVolumeMode.Factor || old.Volume is null || old.Volume == choice.ExplicitVolume)));

    internal static void Replace(PlanDbContext db, EstimateRow row, IReadOnlyList<EstimateWorkAssignment> previous,
        IReadOnlyList<ResolvedWorkAssignment> choices, IReadOnlyDictionary<Guid, Guid> items)
    {
        var old = previous.ToDictionary(x => x.WorkTypeId);
        var legacyWorkType = row.WorkTypeId;
        foreach (var choice in choices)
        {
            var workType = choice.WorkType.Id;
            if (!old.Remove(workType, out var assignment))
            {
                var legacyId = previous.Count == 0 && legacyWorkType == workType;
                assignment = EstimateWorkAssignment.Create(legacyId ? row.Id : Guid.CreateVersion7(), row.Id, workType);
                db.EstimateWorkAssignments.Add(assignment);
            }
            assignment.Update(choice.Unit.Id, items[workType], choice.IsPrimary, choice.Mode,
                choice.Factor, choice.Quantity(row.SourceVolume));
            if (choice.IsPrimary)
                row.ProjectAssignment(assignment.WorkTypeId, assignment.UnitId, assignment.Factor, assignment.Volume,
                    items[workType], rateMatchId: null);
        }
        db.EstimateWorkAssignments.RemoveRange(old.Values);
    }
}
