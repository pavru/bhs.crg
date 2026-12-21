using System.IO.Compression;
using System.Text.Json;
using System.Text.Json.Serialization;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Settings;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
using Microsoft.AspNetCore.Hosting;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FullBackup_RestoresOntoLiveSystem_WithSameMaterialLinkedById(bool differentId)
    {
        using var setup = fixture.Services.CreateScope();
        var seed = await CreateWarehouseLinkAsync(setup);
        await RunProjectionAsync(fixture);
        await RenameWarehouseFieldAsync(setup, seed);

        using (var replay = fixture.Services.CreateScope())
        {
            var m = replay.ServiceProvider.GetRequiredService<IMediator>();
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new(seed.Link.MaterialKey, "Уточнённая подпись", seed.TypeId)], seed.Link.QualityDocumentId));
        }
        await AssertWarehouseSnapshotAsync(fixture, seed.Link.Id);

        var backup = await ExportManifestAsync(setup);
        var copyId = differentId ? Guid.NewGuid() : seed.Link.Id;
        var saved = Assert.Single(backup.MaterialQualityLinks!) with { Id = copyId };
        Assert.Empty(Assert.IsType<int[]>(saved.ArticleSlots));
        var legacyLink = saved with { MaterialTypeId = null, ArticleSlots = null, ConfirmedArticleSlots = null };
        var legacy = backup with { AppVersion = "3.6.16", MaterialQualityLinks = [legacyLink] };

        for (var restore = 0; restore < 2; restore++)
        {
            Assert.True((await RestoreLegacyManifestAsync(fixture, legacy)).Success);
            await RunProjectionAsync(fixture);
            await AssertWarehouseSnapshotAsync(fixture, seed.Link.Id);
        }

        var changed = legacyLink with { QualityDocumentId = seed.OtherCertificateId };
        Assert.True((await RestoreLegacyManifestAsync(fixture, legacy with { MaterialQualityLinks = [changed] })).Success);
        // После замены сертификата старт вправе захватить роль по текущей схеме, а не взять роль прежней связи.
        using (var check = fixture.Services.CreateScope())
        {
            var db = check.ServiceProvider.GetRequiredService<AppDbContext>();
            var link = Assert.Single(await db.MaterialQualityLinks.AsNoTracking().ToListAsync());
            Assert.Equal(seed.Link.Id, link.Id);
            Assert.Equal(seed.OtherCertificateId, link.QualityDocumentId);
            var snapshot = Assert.Single(await LinkHistory(check).ReadAsync([link.Id], default)).Value;
            Assert.Equal([0], Assert.IsType<int[]>(snapshot.ArticleSlots));
        }

        // Копия с явно сохранённым пустым массивом заменяет [0] на местном ID.
        var modern = await ImportManifestZipAsync(backup with
        {
            MaterialQualityLinks = [saved with { MaterialTypeId = seed.TypeId }],
        });
        Assert.True(modern.Success, string.Join(", ", modern.Warnings));
        await AssertWarehouseSnapshotAsync(fixture, seed.Link.Id, seed.TypeId);
        using var final = fixture.Services.CreateScope();
        var links = final.ServiceProvider.GetRequiredService<AppDbContext>().MaterialQualityLinks;
        Assert.Equal(seed.Link.QualityDocumentId, (await links.AsNoTracking().SingleAsync()).QualityDocumentId);
        Assert.Single(await LinkHistory(final).ReadAsync([seed.Link.Id, copyId], default));
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(true, "2I")]
    [InlineData(true, "2J")]
    public async Task HistorySuggestion_RestoresConfirmedArticleWhenSchemaAllowsTheSameUuidAsAReference(
        bool restoreLegacy, string? localSnapshot)
    {
        using var setup = fixture.Services.CreateScope();
        var mediator = setup.ServiceProvider.GetRequiredService<IMediator>();
        var catalog = await mediator.Send(new CreateDocumentTypeCommand("Каталог", "HistoryArticleDirectory",
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""{"fields":[]}""")));
        var card = await mediator.Send(new CreateCommonDataEntryCommand("Карточка", catalog.Id, JsonDocument.Parse("{}"),
            CatalogScope.System, null));
        var seed = await CreateWarehouseLinkAsync(setup, "Артикул поставщика", card.Id);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        if (restoreLegacy)
        {
            var old = await ExportManifestAsync(setup);
            Assert.Null(Assert.Single(old.MaterialQualityLinks!).ArticleSlots);
            if (localSnapshot is null)
                await db.MaterialQualityLinks.Where(link => link.Id == seed.Link.Id).ExecuteDeleteAsync();
            await AddReferenceTypeAsync();
            if (localSnapshot == "2I")
            {
                await LinkHistory(setup).StageAsync(new Dictionary<Guid, MaterialLinkSnapshot?>
                    { [seed.Link.Id] = new(null, [0]) }, default);
                await db.SaveChangesAsync();
            }
            if (localSnapshot == "2J")
            {
                await RunProjectionAsync(fixture);
                var local = (await LinkHistory(setup).ReadAsync([seed.Link.Id], default))[seed.Link.Id];
                Assert.Equal([0], local.ArticleSlots);
                Assert.Empty(Assert.IsType<int[]>(local.ConfirmedArticleSlots));
            }
            Assert.True((await RestoreLegacyManifestAsync(fixture, old with { AppVersion = "3.6.16" })).Success);
        }
        else
        {
            await RunProjectionAsync(fixture);
            await AddReferenceTypeAsync();
        }
        await AssertHistoryAsync();

        var full = await ExportManifestAsync(setup);
        var saved = Assert.Single(full.MaterialQualityLinks!);
        Assert.Null(saved.MaterialTypeId);
        Assert.Equal([0], saved.ConfirmedArticleSlots);
        var olderFull = full with { MaterialQualityLinks = [saved with { ConfirmedArticleSlots = null }] };
        Assert.True((await RestoreLegacyManifestAsync(fixture, olderFull)).Success);
        await AssertHistoryAsync();

        await db.ServiceState.Where(row => row.Key == $"quality-link:{seed.Link.Id:N}").ExecuteDeleteAsync();
        Assert.True((await RestoreLegacyManifestAsync(fixture, full)).Success);
        await AssertHistoryAsync();

        async Task AddReferenceTypeAsync() =>
            await mediator.Send(new CreateDocumentTypeCommand("Материал со ссылкой", "HistoryArticleReferenceMaterial",
                DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                    {"fields":[{"key":"Код","type":"complex","typeId":"{{catalog.Id}}","tags":["identity:1"]},
                      {"key":"Наименование","type":"string","tags":["identity:2"]},
                      {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
                    """)));

        async Task AssertHistoryAsync()
        {
            using var read = fixture.Services.CreateScope();
            var snapshot = (await LinkHistory(read).ReadAsync([seed.Link.Id], default))[seed.Link.Id];
            Assert.Null(snapshot.MaterialTypeId);
            Assert.Equal([0], snapshot.ConfirmedArticleSlots);
            var matches = await read.ServiceProvider.GetRequiredService<IMediator>().Send(new SuggestLinksFromHistoryQuery(
                seed.SetId, [new(IdentityKey.From([$"{card.Id:N}", "кабель"]), "Кабель") { MaterialTypeId = seed.TypeId }]));
            Assert.Equal(seed.Link.QualityDocumentId, Assert.Single(matches).QualityDocumentId);
        }
    }

    [Fact]
    public async Task HistorySuggestion_LegacyWarehouseCodeKeepsItsRoleAcrossRestarts()
    {
        LinkSeed seed;
        BackupManifest legacy;
        await using (var initial = new MaterialHistoryHost("linkhistory"))
        {
            await initial.InitializeAsync();
            using var setup = initial.Services.CreateScope();
            seed = await CreateWarehouseLinkAsync(setup);
            Assert.Empty(await LinkHistory(setup).ReadAsync([seed.Link.Id], default));
            legacy = (await ExportManifestAsync(setup)) with { AppVersion = "3.6.16" };
        }

        await CheckAndRenameAsync("linkhistory");
        await AssertAfterRestartAsync("linkhistory");

        await using (var restored = new MaterialHistoryHost("linkrestore"))
        {
            await restored.InitializeAsync();
            var report = await RestoreLegacyManifestAsync(restored, legacy);
            Assert.True(report.Success, string.Join(", ", report.Warnings));
            // Снимок уже создан проекцией после восстановления, до любого перезапуска хоста.
            await AssertWarehouseSnapshotAsync(restored, seed.Link.Id);
        }
        await CheckAndRenameAsync("linkrestore");
        await AssertAfterRestartAsync("linkrestore");

        async Task CheckAndRenameAsync(string database)
        {
            await using var host = new MaterialHistoryHost(database);
            await AssertWarehouseSnapshotAsync(host, seed.Link.Id);
            using var scope = host.Services.CreateScope();
            await RenameWarehouseFieldAsync(scope, seed);
        }

        async Task AssertAfterRestartAsync(string database)
        {
            await using var host = new MaterialHistoryHost(database);
            await AssertWarehouseSnapshotAsync(host, seed.Link.Id);
            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            Assert.Equal(1, await db.ServiceState.CountAsync(row => row.Key.StartsWith("quality-link:")));
            var code = seed.Link.MaterialKey.Split(IdentityKey.Separator)[0];
            var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
            Assert.Empty(await mediator.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
                [new(IdentityKey.From([code, "кабель"]), "Кабель") { MaterialTypeId = seed.TypeId }])));
        }
    }

    [Fact]
    public async Task LegacyBackup_PreservesWarehouseRoleWhenSchemaChangesDuringFileCheck()
    {
        const string scanPath = "quality/concurrent-restore.pdf";
        using var setup = fixture.Services.CreateScope();
        var seed = await CreateWarehouseLinkAsync(setup);
        var backup = await ExportManifestAsync(setup);
        var legacy = backup with
        {
            AppVersion = "3.6.16",
            QualityDocuments = backup.QualityDocuments!.Select(doc => doc.Id == seed.Link.QualityDocumentId
                ? doc with { ScanBlobPath = scanPath, ScanFileName = "Сертификат.pdf", ScanMimeType = "application/pdf" }
                : doc).ToArray(),
        };
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        await db.MaterialQualityLinks.Where(link => link.Id == seed.Link.Id).ExecuteDeleteAsync();
        MaterialLinkSnapshot? committedSnapshot = null;
        var schemaChanged = false;
        var storage = new DuringMissingScanCheck(scanPath, async () =>
        {
            using var edit = fixture.Services.CreateScope();
            committedSnapshot = (await LinkHistory(edit).ReadAsync([seed.Link.Id], default)).GetValueOrDefault(seed.Link.Id);
            await RenameWarehouseFieldAsync(edit, seed);
            schemaChanged = true;
        });

        var report = await RestoreLegacyManifestAsync(fixture, legacy, storage);

        Assert.True(report.Success, string.Join(", ", report.Warnings));
        Assert.True(schemaChanged);
        Assert.Empty(Assert.IsType<int[]>(Assert.IsType<MaterialLinkSnapshot>(committedSnapshot).ArticleSlots));
        await RunProjectionAsync(fixture);
        await AssertWarehouseSnapshotAsync(fixture, seed.Link.Id);
    }

    [Fact]
    public async Task MaterialLinkDeletedByLegacyVersion_DoesNotHoldNamesakeDuringRestore()
    {
        using var setup = fixture.Services.CreateScope();
        var seed = await CreateWarehouseLinkAsync(setup);
        await RunProjectionAsync(fixture);
        var db = setup.ServiceProvider.GetRequiredService<AppDbContext>();
        await LinkHistory(setup).StageAsync(new Dictionary<Guid, MaterialLinkSnapshot?>
        {
            [seed.Link.Id] = new(seed.TypeId, []),
        }, default);
        db.ServiceState.Add(ServiceStateEntity.Create("test:unrelated", JsonDocument.Parse("{}")));
        await db.SaveChangesAsync();

        // Удаление SQL соответствует результату удаления связи в 3.6.16, обходя новый SaveChangesAsync.
        await db.MaterialQualityLinks.Where(link => link.Id == seed.Link.Id).ExecuteDeleteAsync();
        Assert.Single(await LinkHistory(setup).ReadAsync([seed.Link.Id], default));

        var backup = await ExportManifestAsync(setup);
        Assert.Empty(backup.MaterialQualityLinks!);
        var newTypeId = Guid.NewGuid();
        var replacement = backup.DocumentTypes.Select(type => type.Id == seed.TypeId
            ? type with { Id = newTypeId } : type).ToArray();
        var report = await ImportManifestZipAsync(backup with { DocumentTypes = replacement });
        Assert.True(report.Success, string.Join(", ", report.Warnings));
        Assert.True(await db.DocumentTypes.AnyAsync(type => type.Id == newTypeId));
        Assert.False(await db.DocumentTypes.AnyAsync(type => type.Id == seed.TypeId));
        Assert.Empty(await LinkHistory(setup).ReadAsync([seed.Link.Id], default));
        Assert.True(await db.ServiceState.AnyAsync(row => row.Key == "test:unrelated"));
    }

    private static async Task<LinkSeed> CreateWarehouseLinkAsync(IServiceScope scope, string title = "Код склада", Guid? code = null)
    {
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var type = await m.Send(new CreateDocumentTypeCommand("Материал", "WarehouseMaterial",
            DocumentTypeKind.Composite, null, WarehouseSchema(title)));
        var certType = await m.Send(new CreateDocumentTypeCommand("Сертификат", "WarehouseCertificate",
            DocumentTypeKind.Document, null, JsonDocument.Parse("""{"fields":[]}""")));
        var construction = await m.Send(new CreateConstructionCommand("Стройка", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var certificate = await AddCertificateAsync("Паспорт шкафа");
        var other = await AddCertificateAsync("Другой паспорт");
        var link = MaterialQualityLink.Create(CatalogScope.Set, set.Id, $"{code ?? Guid.NewGuid():N} | шкаф", certificate.Id);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.MaterialQualityLinks.Add(link);
        await db.SaveChangesAsync();
        return new(type.Id, set.Id, link, other.Id);

        async Task<QualityDocument> AddCertificateAsync(string title) =>
            await m.Send(new CreateQualityDocumentCommand(certType.Id, title, JsonDocument.Parse("{}"),
                CatalogScope.System, null, QualityDocSource.Manual, null, null, null));
    }

    private static async Task RenameWarehouseFieldAsync(IServiceScope scope, LinkSeed seed) =>
        await scope.ServiceProvider.GetRequiredService<IMediator>().Send(
            new UpdateDocumentTypeSchemaCommand(seed.TypeId, WarehouseSchema("Артикул поставщика")));

    private static JsonDocument WarehouseSchema(string title) => JsonDocument.Parse($$"""
        {"fields":[{"key":"Код","title":"{{title}}","type":"string","tags":["identity:1"]},
          {"key":"Наименование","type":"string","tags":["identity:2"]},
          {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
        """);

    private static MaterialLinkHistory LinkHistory(IServiceScope scope) =>
        scope.ServiceProvider.GetRequiredService<MaterialLinkHistory>();

    private static async Task RunProjectionAsync(IntegrationTestFixture host)
    {
        using var scope = host.Services.CreateScope();
        await scope.ServiceProvider.ProjectModuleTypesAsync();
    }

    private static async Task AssertWarehouseSnapshotAsync(IntegrationTestFixture host, Guid linkId, Guid? typeId = null)
    {
        using var scope = host.Services.CreateScope();
        var snapshot = Assert.Single(await LinkHistory(scope).ReadAsync([linkId], default)).Value;
        Assert.Equal(typeId, snapshot.MaterialTypeId);
        Assert.Empty(Assert.IsType<int[]>(snapshot.ArticleSlots));
    }

    private static async Task<BackupManifest> ExportManifestAsync(IServiceScope scope)
    {
        var (stream, _) = await Backup(scope).ExportAsync(BackupScope.Full);
        await using var input = stream;
        using var zip = new ZipArchive(input, ZipArchiveMode.Read);
        await using var manifest = zip.GetEntry("manifest.json")!.Open();
        return (await JsonSerializer.DeserializeAsync<BackupManifest>(manifest))!;
    }

    private static async Task<RestoreReport> RestoreLegacyManifestAsync(
        IntegrationTestFixture host, BackupManifest manifest, IBlobStorage? storage = null)
    {
        using var bytes = new MemoryStream();
        using (var zip = new ZipArchive(bytes, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var entry = zip.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(entry, manifest,
                new JsonSerializerOptions { DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull });
        }
        bytes.Position = 0;
        using var scope = host.Services.CreateScope();
        var backup = storage is null ? Backup(scope) :
            ActivatorUtilities.CreateInstance<BackupService>(scope.ServiceProvider, storage);
        return await backup.ImportAsync(bytes);
    }

    private sealed record LinkSeed(Guid TypeId, Guid SetId, MaterialQualityLink Link, Guid OtherCertificateId);

    private sealed class DuringMissingScanCheck(string path, Func<Task> editSchema) : FakeBlobStorage
    {
        public override async Task<long?> GetSizeAsync(string blobPath, CancellationToken ct = default)
        {
            if (blobPath == path) await editSchema();
            return await base.GetSizeAsync(blobPath, ct);
        }
    }

    private sealed class MaterialHistoryHost(string suffix) : IntegrationTestFixture
    {
        protected override string HostConnectionString { get; } = TestDatabases.ConnectionString(suffix);

        protected override void ConfigureWebHost(IWebHostBuilder builder)
        {
            base.ConfigureWebHost(builder);
            builder.UseSetting("ConnectionStrings:Postgres", HostConnectionString);
            builder.ConfigureAppConfiguration((_, cfg) => cfg.AddInMemoryCollection(
                new Dictionary<string, string?> { ["ConnectionStrings:Postgres"] = HostConnectionString }));
        }
    }
}
