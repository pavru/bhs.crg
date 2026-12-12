using BHS.CRG.Domain.Common;
using BHS.CRG.Modules.Exchange;
using BHS.CRG.Modules.Work.Data;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal sealed class DailyAssignmentDecision
{
    private DailyAssignmentDecision() { }

    public Guid Id { get; private init; }
    public Guid EmployeeId { get; private init; }
    public Guid? ConstructionId { get; private init; }
    public bool IsNonProject { get; private init; }
    public Guid? IssuedByUserId { get; private init; }
    public Guid? ReplacedById { get; private set; }
    public DateOnly Date { get; private init; }
    public Guid? ScheduleWorkId { get; private init; }
    public Guid? WorkTypeId { get; private init; }
    public Guid? SectionId { get; private init; }
    public Guid? UnitId { get; private init; }
    public string Name { get; private init; } = null!;
    public decimal? PlannedVolume { get; private set; }
    public bool Excluded { get; private set; }
    public bool IsExtra { get; private init; }
    public DateTimeOffset? CancelledAt { get; private set; }

    internal static DailyAssignmentDecision Manual(
        Guid employeeId, Guid site, DateOnly date, Guid workTypeId, Guid? sectionId, Guid unitId, string name,
        Guid? id = null, bool extra = false) =>
        new()
        {
            Id = id ?? Guid.NewGuid(), EmployeeId = employeeId, ConstructionId = site, Date = date, IsExtra = extra,
            WorkTypeId = workTypeId, SectionId = sectionId, UnitId = unitId, Name = name,
        };

    internal static DailyAssignmentDecision NonProject(
        Guid id, Guid employeeId, Guid issuedByUserId, DateOnly date, Guid? workTypeId, Guid? unitId, string name)
    {
        NonProjectWork.Check(workTypeId, unitId, workTypeId is null ? name : null);
        return new DailyAssignmentDecision
        {
            Id = id, EmployeeId = employeeId, IssuedByUserId = issuedByUserId, Date = date,
            IsNonProject = true, WorkTypeId = workTypeId, UnitId = unitId, Name = name.Trim(),
        };
    }

    internal static DailyAssignmentDecision FromSchedule(
        Guid employeeId, Guid site, DateOnly date, DailyAssignmentScheduleWork work) =>
        new()
        {
            Id = Guid.NewGuid(), EmployeeId = employeeId, ConstructionId = site, Date = date,
            ScheduleWorkId = work.Id, WorkTypeId = work.WorkTypeId, SectionId = work.SectionId,
            UnitId = work.UnitId, Name = work.Name,
        };

    internal static DailyAssignmentDecision FromProof(DailyAssignmentProof proof, Guid workId) =>
        new()
        {
            Id = Guid.NewGuid(), EmployeeId = proof.EmployeeId, ConstructionId = proof.ConstructionId, Date = proof.Date,
            ScheduleWorkId = workId, WorkTypeId = proof.WorkTypeId, SectionId = proof.SectionId, UnitId = proof.UnitId,
            Name = proof.Name,
        };

    internal void ReplaceWith(Guid id, DateTimeOffset now)
    {
        UpdateExtra(volume: null, cancelled: true, now);
        ReplacedById = id;
    }

    internal void UpdateExtra(decimal? volume, bool cancelled, DateTimeOffset now)
    {
        Update(volume, cancelled);
        CancelledAt = cancelled ? CancelledAt ?? now : null;
    }

    internal void Update(decimal? volume, bool excluded)
    {
        if (volume is { } value && (value <= 0m || value > ReportRules.MaxVolume
            || decimal.Round(value, ReportRules.VolumeScale) != value))
            throw new InvalidRequestException("Дневной объём должен быть положительным и содержать до четырёх дробных знаков.");
        PlannedVolume = volume;
        Excluded = excluded;
    }
}

internal sealed class DailyAssignmentSource
{
    private DailyAssignmentSource() { }

    public Guid ConstructionId { get; private init; }
    public Guid ScheduleId { get; private set; }

    internal static DailyAssignmentSource Create(Guid site, Guid schedule) =>
        new() { ConstructionId = site, ScheduleId = schedule };

    internal void Change(Guid schedule) => ScheduleId = schedule;
}
