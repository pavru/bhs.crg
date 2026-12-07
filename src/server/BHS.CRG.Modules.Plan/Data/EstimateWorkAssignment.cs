using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Plan.Data;

internal enum AssignmentVolumeMode
{
    Factor,
    Explicit,
}

internal sealed class EstimateWorkAssignment
{
    private EstimateWorkAssignment() { }

    public Guid Id { get; private init; }
    public Guid RowId { get; private init; }
    public Guid WorkTypeId { get; private init; }
    public Guid UnitId { get; private set; }
    public Guid? PlanItemId { get; private set; }
    public bool IsPrimary { get; private set; }
    public AssignmentVolumeMode Mode { get; private set; }
    public decimal? Factor { get; private set; }
    public decimal? Volume { get; private set; }

    internal static EstimateWorkAssignment Create(Guid id, Guid row, Guid workType)
        => new() { Id = id, RowId = row, WorkTypeId = workType };

    internal void Update(Guid unit, Guid? planItem, bool primary, AssignmentVolumeMode mode, decimal? factor, decimal? volume)
    {
        UnitId = unit;
        PlanItemId = planItem;
        IsPrimary = primary;
        Mode = mode;
        Factor = factor;
        Volume = volume;
    }

    internal static void Map(ModelBuilder builder)
    {
        var assignment = builder.Entity<EstimateWorkAssignment>();
        assignment.ToTable("estimate_work_assignments", table =>
            table.HasCheckConstraint("ck_estimate_work_assignments_volume_mode",
                "(mode = 'Factor' AND factor IS NOT NULL AND factor > 0) OR " +
                "(mode = 'Explicit' AND factor IS NULL AND (volume IS NULL OR volume >= 0))"));
        assignment.HasKey(x => x.Id);
        assignment.Property(x => x.Id).HasColumnName("id").ValueGeneratedNever();
        assignment.Property(x => x.RowId).HasColumnName("row_id");
        assignment.Property(x => x.WorkTypeId).HasColumnName("work_type_id");
        assignment.Property(x => x.UnitId).HasColumnName("unit_id");
        assignment.Property(x => x.PlanItemId).HasColumnName("plan_item_id");
        assignment.Property(x => x.IsPrimary).HasColumnName("is_primary");
        assignment.Property(x => x.Mode).HasColumnName("mode").HasConversion<string>().HasMaxLength(16);
        assignment.Property(x => x.Factor).HasColumnName("factor").HasPrecision(18, 6);
        assignment.Property(x => x.Volume).HasColumnName("volume").HasPrecision(18, 6);
        assignment.HasIndex(x => new { x.RowId, x.WorkTypeId }).IsUnique();
        assignment.HasIndex(x => x.WorkTypeId);
        assignment.HasIndex(x => x.UnitId);
        assignment.HasIndex(x => x.PlanItemId);
        assignment.HasOne<EstimateRow>().WithMany().HasForeignKey(x => x.RowId).OnDelete(DeleteBehavior.Cascade);
    }
}
