using System.IO.Compression;
using System.Text.Json;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class RestoreWorkCatalogTypesTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ForeignCopy_ReplacesCatalogsHeldByFactoryWorkLine(bool includeSourceWorkLine, bool disableWork)
    {
        BackupManifest manifest;
        Guid initialLineId;
        await using (var host = new WorkCatalogRestoreHost())
        {
            await host.InitializeAsync();
            await host.ResetDatabaseAsync();
            await using (var scope = host.Services.CreateAsyncScope())
            {
                await scope.ServiceProvider.ProjectModuleTypesAsync();
                var (source, _) = await scope.ServiceProvider.GetRequiredService<BackupService>().ExportAsync();
                await using (source)
                using (var zip = new ZipArchive(source))
                await using (var entry = zip.GetEntry("manifest.json")!.Open())
                    manifest = (await JsonSerializer.DeserializeAsync<BackupManifest>(entry))!;
            }
            var sourceUnits = Assert.Single(manifest.DocumentTypes, type => type.Code == CoreRecordTypes.UnitCode);
            var sourceLine = Assert.Single(manifest.DocumentTypes, type => type.Code == WorkRecordTypes.LineDetailsCode);
            if (!includeSourceWorkLine)
                manifest = manifest with { DocumentTypes = manifest.DocumentTypes.Where(type => type.Id != sourceLine.Id).ToArray() };

            await host.ResetDatabaseAsync();
            await using var target = host.Services.CreateAsyncScope();
            await target.ServiceProvider.ProjectModuleTypesAsync();
            var initial = await target.ServiceProvider.GetRequiredService<AppDbContext>().DocumentTypes.AsNoTracking().ToListAsync();
            initialLineId = Assert.Single(initial, type => type.Code == WorkRecordTypes.LineDetailsCode).Id;
            Assert.NotEqual(sourceLine.Id, initialLineId);
            Assert.NotEqual(sourceUnits.Id, Assert.Single(initial, type => type.Code == CoreRecordTypes.UnitCode).Id);
            if (!disableWork)
            {
                await RestoreAndVerifyAsync(target.ServiceProvider, manifest, initialLineId);
                return;
            }
        }

        await using var restarted = new WorkCatalogRestoreHost("id");
        await restarted.InitializeAsync();
        await using var disabledScope = restarted.Services.CreateAsyncScope();
        Assert.False(disabledScope.ServiceProvider.GetRequiredService<ModuleRegistry>().IsEnabled(WorkModule.ModuleCode));
        await RestoreAndVerifyAsync(disabledScope.ServiceProvider, manifest, initialLineId);
    }

    private static async Task RestoreAndVerifyAsync(IServiceProvider services, BackupManifest manifest, Guid initialLineId)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var workEnabled = services.GetRequiredService<ModuleRegistry>().IsEnabled(WorkModule.ModuleCode);
        var sourceUnits = Assert.Single(manifest.DocumentTypes, type => type.Code == CoreRecordTypes.UnitCode);
        var sourceVariant = Assert.Single(manifest.DocumentTypes, type => type.Code == CoreRecordTypes.WorkVariantCode);
        var importedLine = manifest.DocumentTypes.SingleOrDefault(type => type.Code == WorkRecordTypes.LineDetailsCode);
        await using var copy = new MemoryStream();
        using (var zip = new ZipArchive(copy, ZipArchiveMode.Create, leaveOpen: true))
        await using (var entry = zip.CreateEntry("manifest.json").Open())
            await JsonSerializer.SerializeAsync(entry, manifest);
        copy.Position = 0;
        var report = await services.GetRequiredService<BackupService>().ImportAsync(copy);
        Assert.True(report.Success, string.Join("; ", report.Warnings));

        var restored = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id);
        Assert.DoesNotContain(initialLineId, restored.Keys);
        Assert.Contains(sourceUnits.Id, restored.Keys);
        Assert.Contains(sourceVariant.Id, restored.Keys);
        if (!workEnabled && importedLine is null)
        {
            Assert.DoesNotContain(restored.Values, type => type.Code == WorkRecordTypes.LineDetailsCode);
            return;
        }
        var line = Assert.Single(restored.Values, type => type.Code == WorkRecordTypes.LineDetailsCode);
        if (importedLine is not null) Assert.Equal(importedLine.Id, line.Id);
        Assert.Contains(DocumentTypeSchemaReader.EffectiveFields(line.Id, restored), field => field.TypeId == sourceUnits.Id);
        Assert.Contains(DocumentTypeSchemaReader.EffectiveFields(line.Id, restored), field => field.TypeId == sourceVariant.Id);
    }
}

public sealed class WorkCatalogRestoreHost(string moduleCode = WorkModule.ModuleCode) : ModuleOnlyHost
{
    protected override string ModuleCode => moduleCode;
    protected override string DatabaseSuffix => "unfworkrestore";
    protected override bool UseConnectionPooling => false;
}
