using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Schedules;
using BHS.CRG.Modules.Ports;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.PositionProgress;

internal sealed class ScheduleWorkHistory
{
    private ScheduleWorkHistory() { }

    public Guid WorkId { get; private init; }
    public Guid ConstructionId { get; private init; }
    public Guid PlanItemId { get; private init; }
    public Guid? SectionId { get; private init; }
    public Guid? UnitId { get; private init; }
    public Guid? RevisionId { get; private init; }
    public Guid? RowId { get; private init; }
    public Guid? AssignmentId { get; private init; }

    internal static async Task RememberAsync(PlanDbContext db, IModulePlanItems items, Schedule schedule,
        IReadOnlyCollection<ScheduleWork> removed, CancellationToken ct)
    {
        if (removed.Count == 0) return;
        var positions = (await items.GetAsync(removed.Select(w => w.PlanItemId).Distinct().ToArray(), ct))
            .ToDictionary(i => i.Id);
        db.DeletedScheduleWorks.AddRange(removed.Select(work => new ScheduleWorkHistory
        {
            WorkId = work.Id, ConstructionId = schedule.ConstructionId, PlanItemId = work.PlanItemId,
            SectionId = work.SectionId, UnitId = positions.GetValueOrDefault(work.PlanItemId)?.Key.UnitId,
            RevisionId = schedule.RevisionId, RowId = work.SourceRowId, AssignmentId = work.SourceAssignmentId,
        }));
    }

    internal static void Map(ModelBuilder builder)
    {
        var row = builder.Entity<ScheduleWorkHistory>();
        row.ToTable("schedule_work_history");
        row.HasKey(x => x.WorkId);
        row.HasIndex(x => x.ConstructionId);
        row.Property(x => x.WorkId).HasColumnName("work_id").ValueGeneratedNever();
        row.Property(x => x.ConstructionId).HasColumnName("construction_id");
        row.Property(x => x.PlanItemId).HasColumnName("plan_item_id");
        row.Property(x => x.SectionId).HasColumnName("section_id");
        row.Property(x => x.UnitId).HasColumnName("unit_id");
        row.Property(x => x.RevisionId).HasColumnName("revision_id");
        row.Property(x => x.RowId).HasColumnName("row_id");
        row.Property(x => x.AssignmentId).HasColumnName("assignment_id");
    }
}
