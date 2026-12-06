using System.Data.Common;
using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Infrastructure;
using Microsoft.EntityFrameworkCore.Migrations;
using Microsoft.EntityFrameworkCore.Storage;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Plan;

public class MaterialIdentityMigrationTests
{
    [Fact]
    public async Task Перезапуск_обновляет_прежнюю_схему_и_правило_переживает_резервную_копию()
    {
        var old = ResourceMatchKey.Legacy(ResourceMatchKind.Code, "старое обоснование")!;
        const string name = "Профиль для миграции";
        string connection;
        Guid ruleId, materialId, target;

        await using (var original = new MaterialIdentityMigrationHost(reset: true))
        {
            await original.InitializeAsync();
            connection = original.ConnectionString;
            var classifier = await EstimateSeed.ClassifierAsync(original);
            target = classifier.Nomenclature;
            var site = await EstimateSeed.SiteAsync(original);
            var estimate = await EstimateSeed.EstimateAsync(original, site.Construction);
            using var scope = original.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<PlanDbContext>();
            var rule = ResourceMatch.Create(old, target, null, null);
            ruleId = rule.Id;
            db.ResourceMatches.Add(rule);
            await db.SaveChangesAsync();
            var revision = (await EstimateSeed.RevisionAsync(original, estimate,
                new EstimateRowDraft(name, Kind: EstimateRowKind.Material, Materials:
                    [new(name, 3m, old.Source, "1000 шт", target, ResourceMatchId: rule.Id)]))).Id;
            materialId = await (from m in db.EstimateRowMaterials
                                join r in db.EstimateRows on m.RowId equals r.Id
                                where r.RevisionId == revision
                                select m.Id).SingleAsync();
        }

        var options = new DbContextOptionsBuilder<PlanDbContext>();
        PlanDbContext.Configure(options, connection);
        await using (var oldDb = new PlanDbContext(options.Options))
        {
            var migrations = oldDb.Database.GetMigrations().ToList();
            var at = migrations.FindIndex(m => m.EndsWith("_MaterialNameAndUnit", StringComparison.Ordinal));
            Assert.True(at > 0);
            await oldDb.GetService<IMigrator>().MigrateAsync(migrations[at - 1]);
        }

        await using var updated = new MaterialIdentityMigrationHost(reset: false);
        await updated.InitializeAsync();
        using var updatedScope = updated.Services.CreateScope();
        var plan = updatedScope.ServiceProvider.GetRequiredService<PlanDbContext>();
        Assert.Empty(await plan.Database.GetPendingMigrationsAsync());
        Assert.False(plan.Database.HasPendingModelChanges());
        var resource = await plan.EstimateRowMaterials.AsNoTracking().SingleAsync(m => m.Id == materialId);
        Assert.Equal((target, ruleId, 3m), (resource.NomenclatureId!.Value, resource.ResourceMatchId!.Value, resource.Quantity));

        var rules = await plan.ResourceMatches.AsNoTracking().ToListAsync();
        var migrated = Assert.Single(rules, m => m.Kind == ResourceMatchKind.NameAndUnit);
        Assert.Equal("1000 шт", migrated.SourceUnit);
        Assert.Equal(target, migrated.NomenclatureId);
        Assert.Equal(LegacyResourceMatchStatus.Migrated, Assert.Single(rules, m => m.Id == ruleId).LegacyStatus);

        var snapshot = await WithBackupAsync(updated, (backup, tx) => backup.ReadAsync(tx, [], default));
        Assert.Single(snapshot);
        await plan.ResourceMatches.ExecuteDeleteAsync();
        var report = await WithBackupAsync(updated, (backup, tx) => backup.RestoreAsync(snapshot, tx, [], default));
        Assert.Single(report.Restored);

        var restored = await plan.ResourceMatches.AsNoTracking().ToListAsync();
        Assert.Equal(migrated.KeyHash, Assert.Single(restored, m => m.Id == migrated.Id).KeyHash);
        Assert.Equal("1000 шт", Assert.Single(restored, m => m.Id == migrated.Id).SourceUnit);
        Assert.Equal(LegacyResourceMatchStatus.Migrated, Assert.Single(restored, m => m.Id == ruleId).LegacyStatus);
    }

    private static async Task<T> WithBackupAsync<T>(
        MaterialIdentityMigrationHost host, Func<IModuleSchemaBackup, DbTransaction, Task<T>> action)
    {
        using var scope = host.Services.CreateScope();
        var services = scope.ServiceProvider;
        var db = services.GetRequiredService<AppDbContext>();
        await using var tx = await db.Database.BeginTransactionAsync();
        var result = await action(services.GetRequiredService<IModuleSchemaBackup>(), tx.GetDbTransaction());
        await tx.CommitAsync();
        return result;
    }

    private sealed class MaterialIdentityMigrationHost(bool reset) : ModuleOnlyHost
    {
        protected override string ModuleCode => "plan";
        protected override string DatabaseSuffix => "material_identity";
        protected override IReadOnlyList<string> SchemasDroppedBeforeStart => reset ? ["plan", "public"] : [];
    }
}
