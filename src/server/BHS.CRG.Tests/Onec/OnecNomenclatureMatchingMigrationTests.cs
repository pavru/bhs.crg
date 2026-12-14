using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Integration;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;

namespace BHS.CRG.Tests.Onec;

public sealed class OnecNomenclatureMatchingMigrationTests
{
    [Fact]
    public async Task Upgrading_from_the_snapshot_schema_preserves_the_published_generation()
    {
        var connection = TestDatabases.ConnectionString("onec_matching_migrate");
        await using var testRun = await TestRunDatabase.LockAsync(connection, TimeSpan.FromSeconds(10));
        var options = new DbContextOptionsBuilder<AppDbContext>().UseNpgsql(connection);
        await using var db = new AppDbContext(options.Options);
        var migrator = db.GetService<IMigrator>();
        var previous = db.Database.GetMigrations().Single(id => id.EndsWith("_OnecNomenclatureSnapshot"));
        try
        {
            await migrator.MigrateAsync(Migration.InitialDatabase);
            await migrator.MigrateAsync(previous);
            var source = Guid.NewGuid();
            var generation = Guid.NewGuid();
            var node = Guid.NewGuid();
            await SeedLegacySnapshotAsync(db, source, generation, node);

            await db.Database.MigrateAsync();

            Assert.Equal(generation, await db.OnecSources.Select(row => row.CurrentGenerationId).SingleAsync());
            Assert.Equal(node, await db.OnecNodes.Select(row => row.RefKey).SingleAsync());
            Assert.Equal(OnecSnapshotKind.Legacy, await db.OnecGenerations.Select(row => row.Kind).SingleAsync());
            Assert.False(await db.OnecMatches.AnyAsync());
        }
        finally
        {
            await migrator.MigrateAsync(Migration.InitialDatabase);
        }
    }

    // Эти строки создаются до обновления базы, поэтому называем колонки прежней схемы.
    internal static Task<int> SeedLegacySnapshotAsync(AppDbContext db, Guid source, Guid generation, Guid node) =>
        db.Database.ExecuteSqlAsync($"""
            INSERT INTO onec_nomenclature_sources (id, profile, current_generation_id)
            VALUES ({source}, 'unf', {generation});
            INSERT INTO onec_nomenclature_generations (id, source_id, published_at)
            VALUES ({generation}, {source}, now());
            INSERT INTO onec_nomenclature_nodes (generation_id, kind, ref_key, is_folder, deletion_mark)
            VALUES ({generation}, 'Nomenclature', {node}, FALSE, FALSE);
            """);
}
