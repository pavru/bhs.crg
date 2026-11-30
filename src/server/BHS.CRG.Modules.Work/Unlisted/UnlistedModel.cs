using BHS.CRG.Modules.Work.Data;
using Microsoft.EntityFrameworkCore;

namespace BHS.CRG.Modules.Work.Unlisted;

internal static class UnlistedModel
{
    internal static void Configure(ModelBuilder builder)
    {
        UnlistedPhotoFile.Configure(builder);
        var report = builder.Entity<UnlistedReport>();
        report.ToTable("unlisted_reports");
        report.HasKey(r => r.Id);
        report.Property(r => r.Id).HasColumnName("id").ValueGeneratedNever();
        report.Property(r => r.EmployeeId).HasColumnName("employee_id");
        report.Property(r => r.DeviceId).HasColumnName("device_id");
        report.Property(r => r.ScopeInstanceId).HasColumnName("scope_instance_id");
        report.Property(r => r.ReportScopeId).HasColumnName("report_scope_id");
        report.Property(r => r.Date).HasColumnName("date");
        report.Property(r => r.Shift).HasColumnName("shift").HasConversion<string>().HasMaxLength(8);
        report.Property(r => r.CompanyTimeZoneId).HasColumnName("company_time_zone_id");
        report.Property(r => r.WindowEndsAt).HasColumnName("window_ends_at");
        report.Property(r => r.SiteName).HasColumnName("site_name");
        report.Property(r => r.Hours).HasColumnName("hours").HasPrecision(5, 2);
        report.Property(r => r.Note).HasColumnName("note");
        report.Property(r => r.Lines).HasColumnName("lines").HasColumnType("jsonb");
        report.Property(r => r.Seq).HasColumnName("seq");
        report.Property(r => r.CreatedAt).HasColumnName("created_at");
        report.Property(r => r.UpdatedAt).HasColumnName("updated_at");
        report.Property(r => r.SubmittedAt).HasColumnName("submitted_at");
        report.Property(r => r.BoundReportId).HasColumnName("bound_report_id");
        report.Property(r => r.Binding).HasColumnName("binding").HasColumnType("jsonb");
        report.Property<uint>(WorkDbContext.RowVersion).IsRowVersion();
        report.HasIndex(r => new { r.EmployeeId, r.DeviceId, r.Seq });
        report.HasIndex(r => new { r.EmployeeId, r.ScopeInstanceId, r.ReportScopeId, r.Seq });
        report.HasIndex(r => new { r.SubmittedAt, r.Id })
            .HasFilter("submitted_at IS NOT NULL AND bound_report_id IS NULL");

        var change = builder.Entity<UnlistedReportChange>();
        change.ToTable("unlisted_report_changes");
        change.HasKey(c => c.Seq);
        change.Property(c => c.Seq).HasColumnName("seq").ValueGeneratedNever();
        change.Property(c => c.ReportId).HasColumnName("report_id");
        change.Property(c => c.ChangeId).HasColumnName("change_id");
        change.Property(c => c.Operation).HasColumnName("operation");
        change.Property(c => c.DeviceTime).HasColumnName("device_time");
        change.Property(c => c.ServerTime).HasColumnName("server_time");
        change.HasIndex(c => new { c.ReportId, c.ChangeId }).IsUnique();
    }
}
