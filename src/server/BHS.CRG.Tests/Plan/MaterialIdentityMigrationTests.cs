using System.Data.Common;
using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Plan.Data;
using BHS.CRG.Modules.Plan.Import;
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
        Guid ruleId, materialId, target;
        using var oldArchive = new MemoryStream();

        await using (var original = new MaterialIdentityMigrationHost(reset: true))
        {
            await original.InitializeAsync();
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

            var migrations = db.Database.GetMigrations().ToList();
            var at = migrations.FindIndex(m => m.EndsWith("_MaterialNameAndUnit", StringComparison.Ordinal));
            Assert.True(at > 0);
            await db.GetService<IMigrator>().MigrateAsync(migrations[at - 1]);
            var backup = scope.ServiceProvider.GetRequiredService<BackupService>();
            var (zip, _) = await backup.ExportAsync(BackupScope.Full);
            await using var oldZip = zip;
            await oldZip.CopyToAsync(oldArchive);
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

        // На уже работающем экземпляре восстанавливаем ZIP предыдущей версии и сразу пробуем импорт.
        await plan.ResourceMatches.ExecuteDeleteAsync();
        oldArchive.Position = 0;
        var restoredOld = await updatedScope.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(oldArchive);
        Assert.True(restoredOld.Success, string.Join("\n", restoredOld.Warnings));
        var rows = await updatedScope.ServiceProvider.GetRequiredService<IEstimateRowMatcher>().ApplyAsync(
            new EstimateRowMatchTarget(Guid.NewGuid(), null),
            [new(name, Kind: EstimateRowKind.Material, Materials: [new(name, 2m, "новое обоснование", "1000 шт")])],
            CancellationToken.None);
        Assert.Equal(target, Assert.Single(Assert.Single(rows).Materials!).NomenclatureId);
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
