using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Tests.Onec;

public sealed class OnecConnectionSettingsMigrationTests
{
    [Fact]
    public async Task Upgrade_preserves_the_existing_enabled_slot_and_version()
    {
        var connection = TestDatabases.ConnectionString("onec_settings_migrate");
        await using var testRun = await TestRunDatabase.LockAsync(connection, TimeSpan.FromSeconds(10));
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection);
        await using var db = new AppDbContext(options.Options);
        var migrator = db.GetService<IMigrator>();
        var next = db.Database.GetMigrations().Single(id => id.EndsWith("_OnecConnectionSettings"));
        var previous = db.Database.GetMigrations().TakeWhile(id => id != next).Last();
        try
        {
            await migrator.MigrateAsync(Migration.InitialDatabase);
            await migrator.MigrateAsync(previous);
            var source = Guid.NewGuid();
            var version = Guid.NewGuid();
            await db.Database.ExecuteSqlAsync($"""
                UPDATE onec_nomenclature_settings
                SET source_id = {source}, version = {version}, profile = 'unf', fingerprint = 'legacy', enabled = TRUE
                WHERE id = 1
                """);

            await db.Database.MigrateAsync();

            var slot = await db.OnecSettings.SingleAsync();
            Assert.Equal(source, slot.SourceId);
            Assert.Equal(version, slot.Version);
            Assert.Equal("legacy", slot.Fingerprint);
            Assert.True(slot.Enabled);
            Assert.False(slot.Managed);
            Assert.Null(slot.BaseUrl);
            Assert.Null(slot.ProtectedPassword);
        }
        finally
        {
            await migrator.MigrateAsync(Migration.InitialDatabase);
        }
    }
}
