using System.Data.Common;
using System.IO.Compression;
using System.Text.Json;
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
using Npgsql;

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
            var backup = scope.ServiceProvider.GetRequiredService<BackupService>();
            var (exported, _) = await backup.ExportAsync(BackupScope.Full);
            await using (exported) await exported.CopyToAsync(oldArchive);
            await db.GetService<IMigrator>().MigrateAsync(migrations[at - 1]);
            await PutHistoricalPlanAsync(oldArchive, db);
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

    private static async Task PutHistoricalPlanAsync(MemoryStream archive, PlanDbContext db)
    {
        archive.Position = 0;
        using var zip = new ZipArchive(archive, ZipArchiveMode.Update, leaveOpen: true);
        var entry = zip.GetEntry("manifest.json")!;
        BackupManifest manifest;
        await using (var json = entry.Open())
            manifest = (await JsonSerializer.DeserializeAsync<BackupManifest>(json))!;

        // Ядро и файлы остаются из полной копии. Данные plan берём из реальной схемы на момент старой миграции.
        var module = Assert.Single(manifest.ModuleData!);
        var physical = (await db.Database.SqlQuery<string>($"""
            SELECT tablename::text AS "Value" FROM pg_catalog.pg_tables WHERE schemaname = 'plan'
            """).ToListAsync()).ToHashSet(StringComparer.Ordinal);
        using var names = new NpgsqlCommandBuilder();
        var tables = new List<BackupModuleTable>();
        foreach (var table in module.Tables.Where(table => physical.Contains(table.Table)))
        {
            var name = names.QuoteIdentifier(table.Table);
            var rows = await db.Database.SqlQueryRaw<string>($"""
                SELECT to_jsonb(t)::text AS "Value" FROM plan.{name} AS t
                """).ToListAsync();
            tables.Add(table with { Rows = [.. rows.Select(row => JsonSerializer.Deserialize<JsonElement>(row))] });
        }

        entry.Delete();
        await using var replacement = zip.CreateEntry("manifest.json").Open();
        await JsonSerializer.SerializeAsync(replacement, manifest with { ModuleData = [module with { Tables = [.. tables] }] });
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
