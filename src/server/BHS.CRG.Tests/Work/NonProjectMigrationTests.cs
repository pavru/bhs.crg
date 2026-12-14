using BHS.CRG.Modules.Work.Data;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Tests.Work;

public sealed class NonProjectMigrationTests
{
    [Fact]
    public async Task Upgrade_and_empty_downgrade_preserve_site_reports_and_assignment_links()
    {
        var connection = TestDatabases.ConnectionString("work65_migrate");
        await using var run = await TestRunDatabase.LockAsync(connection, TimeSpan.FromSeconds(10));
        var settings = new DbContextOptionsBuilder<WorkDbContext>();
        WorkDbContext.Configure(settings, connection);
        await using var db = new WorkDbContext(settings.Options);
        var migrator = db.GetService<IMigrator>();
        var migrations = db.Database.GetMigrations().ToList();
        var index = migrations.FindIndex(m => m.EndsWith("_NonProjectReports", StringComparison.Ordinal));
        Assert.True(index > 0);
        var previous = migrations[index - 1];
        try
        {
            await migrator.MigrateAsync(previous);
            var (reportId, lineId) = await WorkMigrationRows.AddAsync(db, Guid.NewGuid(), Guid.NewGuid(), "draft", isCrew: false);
            var assignment = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                INSERT INTO work.daily_assignment_decisions
                    (id, employee_id, construction_id, date, work_type_id, unit_id, name, excluded, is_extra)
                SELECT {assignment}, r.employee_id, r.construction_id, r.date, l.work_type_id, l.unit_id, 'Прежнее задание', false, false
                FROM work.reports r JOIN work.report_lines l ON l.report_id = r.id
                WHERE r.id = {reportId} AND l.id = {lineId}
                """);
            await db.Database.ExecuteSqlAsync($"UPDATE work.report_lines SET daily_assignment_id = {assignment} WHERE id = {lineId}");
            await db.Database.MigrateAsync();
            Assert.False(db.Database.HasPendingModelChanges());
            var report = await db.Set<Report>().AsNoTracking().Include(r => r.Lines).SingleAsync();
            Assert.False(report.IsNonProject);
            Assert.Equal(reportId, report.Id);
            Assert.Equal(assignment, Assert.Single(report.Lines).DailyAssignmentId);
            Assert.NotNull(report.ConstructionId);
            Assert.NotNull(report.Lines[0].WorkPlanItemId);

            await migrator.MigrateAsync(previous);
            Assert.Equal(assignment, await db.Database.SqlQuery<Guid>(
                $"SELECT daily_assignment_id AS \"Value\" FROM work.report_lines WHERE id = {lineId}").SingleAsync());
        }
        finally
        {
            await migrator.MigrateAsync(Migration.InitialDatabase);
        }
    }
}
