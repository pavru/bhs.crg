using System.IO.Compression;
using System.Text.Json;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Work;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class RestoreWorkCatalogTypesTests(WorkCatalogRestoreHost host) : IClassFixture<WorkCatalogRestoreHost>
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ForeignCopy_ReplacesCatalogsHeldByFactoryWorkLine(bool includeSourceWorkLine)
    {
        await host.ResetDatabaseAsync();
        BackupManifest manifest;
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
        var sourceVariant = Assert.Single(manifest.DocumentTypes, type => type.Code == CoreRecordTypes.WorkVariantCode);
        var sourceLine = Assert.Single(manifest.DocumentTypes, type => type.Code == WorkRecordTypes.LineDetailsCode);
        if (!includeSourceWorkLine)
            manifest = manifest with { DocumentTypes = manifest.DocumentTypes.Where(type => type.Id != sourceLine.Id).ToArray() };

        await host.ResetDatabaseAsync();
        await using var target = host.Services.CreateAsyncScope();
        await target.ServiceProvider.ProjectModuleTypesAsync();
        var db = target.ServiceProvider.GetRequiredService<AppDbContext>();
        var initial = await db.DocumentTypes.AsNoTracking().ToListAsync();
        var initialLine = Assert.Single(initial, type => type.Code == WorkRecordTypes.LineDetailsCode);
        Assert.NotEqual(sourceLine.Id, initialLine.Id);
        Assert.NotEqual(sourceUnits.Id, Assert.Single(initial, type => type.Code == CoreRecordTypes.UnitCode).Id);

        await using var copy = new MemoryStream();
        using (var zip = new ZipArchive(copy, ZipArchiveMode.Create, leaveOpen: true))
        await using (var entry = zip.CreateEntry("manifest.json").Open())
            await JsonSerializer.SerializeAsync(entry, manifest);
        copy.Position = 0;
        var report = await target.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(copy);
        Assert.True(report.Success, string.Join("; ", report.Warnings));

        var restored = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id);
        var line = Assert.Single(restored.Values, type => type.Code == WorkRecordTypes.LineDetailsCode);
        Assert.NotEqual(initialLine.Id, line.Id);
        Assert.Equal(includeSourceWorkLine, line.Id == sourceLine.Id);
        Assert.Contains(DocumentTypeSchemaReader.EffectiveFields(line.Id, restored), field => field.TypeId == sourceUnits.Id);
        Assert.Contains(DocumentTypeSchemaReader.EffectiveFields(line.Id, restored), field => field.TypeId == sourceVariant.Id);
    }
}

public sealed class WorkCatalogRestoreHost : ModuleOnlyHost
{
    protected override string ModuleCode => WorkModule.ModuleCode;
    protected override string DatabaseSuffix => "unfworkrestore";
}
