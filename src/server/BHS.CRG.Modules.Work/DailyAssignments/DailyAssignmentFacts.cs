namespace BHS.CRG.Modules.Work.DailyAssignments;

internal readonly record struct DailyAssignmentAmounts(decimal Accepted, decimal Submitted)
{
    internal DailyAssignmentAmounts Add(decimal amount, bool accepted) =>
        accepted ? this with { Accepted = Accepted + amount } : this with { Submitted = Submitted + amount };

    internal string State(decimal? plan) =>
        plan is not { } target ? "assigned" : Accepted >= target ? "completed"
            : Accepted + Submitted >= target ? "pending" : "assigned";
}

internal sealed class DailyAssignmentFacts
{
    internal Dictionary<Guid, DailyAssignmentAmounts> ByWork { get; } = [];
    internal Dictionary<Guid, DailyAssignmentAmounts> ByAssignment { get; } = [];
    internal HashSet<Guid> NeedsCrewReview { get; } = [];

    internal void Add(Guid? assignment, Guid? work, decimal amount, bool accepted)
    {
        if (assignment is { } id)
            ByAssignment[id] = ByAssignment.GetValueOrDefault(id).Add(amount, accepted);
        if (work is { } workId)
            ByWork[workId] = ByWork.GetValueOrDefault(workId).Add(amount, accepted);
    }
}
