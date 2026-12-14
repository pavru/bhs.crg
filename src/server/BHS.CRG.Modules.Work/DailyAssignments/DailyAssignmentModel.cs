using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.DailyAssignments;

internal static class DailyAssignmentModel
{
    internal static void Configure(ModelBuilder builder)
    {
        var source = builder.Entity<DailyAssignmentSource>();
        source.ToTable("daily_assignment_sources");
        source.HasKey(s => s.ConstructionId);
        source.Property(s => s.ConstructionId).HasColumnName("construction_id").ValueGeneratedNever();
        source.Property(s => s.ScheduleId).HasColumnName("schedule_id");
        source.Property<uint>(WorkDbContext.RowVersion).IsRowVersion();

        var decision = builder.Entity<DailyAssignmentDecision>();
        decision.ToTable("daily_assignment_decisions", table =>
        {
            table.HasCheckConstraint("ck_daily_assignment_planned_volume", "planned_volume IS NULL OR planned_volume > 0");
            table.HasCheckConstraint("ck_daily_assignment_scope",
                "(NOT is_non_project AND construction_id IS NOT NULL AND issued_by_user_id IS NULL"
                + " AND work_type_id IS NOT NULL AND unit_id IS NOT NULL)"
                + " OR (is_non_project AND construction_id IS NULL AND issued_by_user_id IS NOT NULL"
                + " AND schedule_work_id IS NULL AND section_id IS NULL AND NOT is_extra AND planned_volume IS NULL"
                + " AND ((work_type_id IS NOT NULL AND unit_id IS NOT NULL)"
                + " OR (work_type_id IS NULL AND unit_id IS NULL AND btrim(name) <> '')))");
        });
        decision.HasKey(d => d.Id);
        decision.Property(d => d.Id).HasColumnName("id").ValueGeneratedNever();
        decision.Property(d => d.EmployeeId).HasColumnName("employee_id");
        decision.Property(d => d.ConstructionId).HasColumnName("construction_id");
        decision.Property(d => d.IsNonProject).HasColumnName("is_non_project").HasDefaultValue(false);
        decision.Property(d => d.IssuedByUserId).HasColumnName("issued_by_user_id");
        decision.Property(d => d.ReplacedById).HasColumnName("replaced_by_id");
        decision.Property(d => d.Date).HasColumnName("date");
        decision.Property(d => d.ScheduleWorkId).HasColumnName("schedule_work_id");
        decision.Property(d => d.WorkTypeId).HasColumnName("work_type_id");
        decision.Property(d => d.SectionId).HasColumnName("section_id");
        decision.Property(d => d.UnitId).HasColumnName("unit_id");
        decision.Property(d => d.Name).HasColumnName("name");
        decision.Property(d => d.PlannedVolume).HasColumnName("planned_volume").HasPrecision(18, ReportRules.VolumeScale);
        decision.Property(d => d.Excluded).HasColumnName("excluded");
        decision.Property(d => d.IsExtra).HasColumnName("is_extra");
        decision.Property(d => d.CancelledAt).HasColumnName("cancelled_at");
        decision.Property<uint>(WorkDbContext.RowVersion).IsRowVersion();
        decision.HasIndex(d => new { d.ConstructionId, d.Date, d.EmployeeId, d.ScheduleWorkId })
            .IsUnique().HasFilter("schedule_work_id IS NOT NULL").HasDatabaseName("ux_daily_assignment_scheduled");
        decision.HasIndex(d => new { d.ConstructionId, d.Date }).HasDatabaseName("ix_daily_assignment_site_date");
        decision.HasIndex(d => new { d.EmployeeId, d.Date }).HasDatabaseName("ix_daily_assignment_employee_date");
        decision.HasIndex(d => d.WorkTypeId).HasDatabaseName("ix_daily_assignment_work_type");
        decision.HasIndex(d => d.SectionId).HasDatabaseName("ix_daily_assignment_section");
        decision.HasIndex(d => d.UnitId).HasDatabaseName("ix_daily_assignment_unit");

        builder.Entity<ReportLine>().HasOne<DailyAssignmentDecision>().WithMany()
            .HasForeignKey(l => l.DailyAssignmentId).OnDelete(DeleteBehavior.Restrict);

        var credit = builder.Entity<DailyAssignmentCredit>();
        credit.ToTable("daily_assignment_credits");
        credit.HasKey(c => c.LineId);
        credit.Property(c => c.LineId).HasColumnName("line_id").ValueGeneratedNever();
        credit.Property(c => c.ScheduleWorkId).HasColumnName("schedule_work_id");
        credit.Property(c => c.WorkTypeId).HasColumnName("work_type_id");
        credit.Property(c => c.SectionId).HasColumnName("section_id");
        credit.Property(c => c.UnitId).HasColumnName("unit_id");
        credit.Property(c => c.CreditedBy).HasColumnName("credited_by");
        credit.Property(c => c.CreditedAt).HasColumnName("credited_at");
        credit.HasOne<ReportLine>().WithMany().HasForeignKey(c => c.LineId).OnDelete(DeleteBehavior.Cascade);
        credit.HasIndex(c => c.ScheduleWorkId).HasDatabaseName("ix_daily_assignment_credit_work");
    }
}
