using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class RestoreWorkCatalogTypesTests
{
    public enum ConcurrentUnitWrite
    {
        None, ExtendSchema, CreateBeforeLock, CreateAfterHolderCheck, ReferenceBeforeLock, ReferenceAfterHolderCheck,
        CsvBeforeLock, CsvAfterHolderCheck
    }

    [Theory]
    [InlineData("id", false, false, ConcurrentUnitWrite.None)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.None)]
    [InlineData(WorkModule.ModuleCode, true, false, ConcurrentUnitWrite.None)]
    [InlineData(WorkModule.ModuleCode, true, false, ConcurrentUnitWrite.None, "N")]
    [InlineData(WorkModule.ModuleCode, false, true, ConcurrentUnitWrite.None)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.ExtendSchema)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.CreateBeforeLock)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.CreateAfterHolderCheck)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.ReferenceBeforeLock)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.ReferenceBeforeLock, "N")]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.ReferenceAfterHolderCheck)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.CsvBeforeLock)]
    [InlineData(WorkModule.ModuleCode, false, false, ConcurrentUnitWrite.CsvAfterHolderCheck)]
    public async Task LegacyCopyWithoutUnits_PreservesStartupAndWorkLookupAfterRollback(
        string module, bool keepUnits, bool useLegacyIdentity, ConcurrentUnitWrite concurrentWrite, string referenceFormat = "D")
    {
        await using var host = new WorkCatalogRestoreHost(module);
        await host.InitializeAsync();
        await host.ResetDatabaseAsync();
        await using var copy = new MemoryStream();
        using var schema = JsonDocument.Parse(useLegacyIdentity
            ? """
            {"fields":[{"key":"Шифр","type":"string","tags":["identity:1"]},
              {"key":"Описание","type":"string","tags":["identity:2"]}]}
            """
            : """
            {"fields":[{"key":"Код","type":"number","tags":["identity:1"]},
              {"key":"Наименование","type":"string","tags":["identity:2"]}]}
            """);
        Guid legacyWorkId;
        using (var seed = host.Services.CreateScope())
        {
            var work = await seed.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
                "Старый вид работы", CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
            legacyWorkId = work.Id;
            var (snapshot, _) = await seed.ServiceProvider.GetRequiredService<BackupService>().ExportAsync();
            await using (snapshot) await snapshot.CopyToAsync(copy);
        }

        await host.ResetDatabaseAsync();
        using var target = host.Services.CreateScope();
        await target.ServiceProvider.ProjectModuleTypesAsync();
        var db = target.ServiceProvider.GetRequiredService<AppDbContext>();
        var unit = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == CoreRecordTypes.UnitCode);
        var workBefore = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == CoreRecordTypes.WorkTypeCode);
        var linkedSchema = $$"""{"fields":[{"key":"Ед","type":"complex","typeId":"{{unit.Id.ToString(referenceFormat)}}"}]}""";
        Guid? localFormId = null;
        if (keepUnits)
            localFormId = (await target.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
                "Форма с местной единицей", "LegacyCopyUnitHolder", DocumentTypeKind.Composite, null,
                JsonDocument.Parse(linkedSchema)))).Id;
        const string extension = "Примечание";
        host.BeforeTypeDelete.TypeId = unit.Id;
        if (concurrentWrite == ConcurrentUnitWrite.ExtendSchema)
        {
            host.BeforeTypeDelete.Edit = async ct =>
            {
                var draft = JsonNode.Parse(unit.Schema.RootElement.GetRawText())!;
                draft["fields"]!.AsArray().Add(new JsonObject { ["key"] = extension, ["type"] = "string" });
                using var updatedSchema = JsonDocument.Parse(draft.ToJsonString());
                await using var edit = host.Services.CreateAsyncScope();
                await edit.ServiceProvider.GetRequiredService<IMediator>()
                    .Send(new UpdateDocumentTypeSchemaCommand(unit.Id, updatedSchema), ct);
            };
        }

        const string cardName = "Параллельная единица";
        var writeFirst = concurrentWrite is ConcurrentUnitWrite.CreateBeforeLock or ConcurrentUnitWrite.ReferenceBeforeLock;
        var writeDuringRestore = concurrentWrite is ConcurrentUnitWrite.CreateAfterHolderCheck or ConcurrentUnitWrite.ReferenceAfterHolderCheck;
        var writeSchema = concurrentWrite is ConcurrentUnitWrite.ReferenceBeforeLock or ConcurrentUnitWrite.ReferenceAfterHolderCheck;
        using var editor = writeFirst || writeDuringRestore
            ? await GrantedSignIn.WithPermissionsAsync(host, writeSchema ? CorePermissions.TypesEdit : CorePermissions.CatalogEdit) : null;
        Guid? holderId = null;
        if (writeSchema)
        {
            using var empty = JsonDocument.Parse("""{"fields":[]}""");
            holderId = (await target.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
                "Форма для параллельной правки", "ConcurrentUnitHolder", DocumentTypeKind.Composite, null, empty))).Id;
        }
        var writeAttempted = false;
        if (editor is not null)
        {
            async Task Write(CancellationToken ct)
            {
                using var response = holderId is { } id
                    ? await editor.PutAsJsonAsync($"/api/document-types/{id}/schema", new { schema = linkedSchema }, ct)
                    : await editor.PostAsJsonAsync("/api/common-data/", new
                    {
                        displayName = cardName, compositeTypeId = unit.Id, scope = "System",
                        data = """{"Наименование":"Параллельная единица"}""",
                    }, ct);
                Assert.Equal(writeFirst ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
                writeAttempted = true;
            }
            if (writeFirst) host.BeforeTypeDelete.BeforeLock = Write;
            else host.BeforeTypeDelete.Edit = Write;
        }

        var csv = await ArrangeCsvWriteAsync(host, db, unit.Id, concurrentWrite);
        copy.Position = 0;
        var report = await target.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(copy);
        var restored = await db.DocumentTypes.AsNoTracking().ToListAsync();
        if (editor is not null)
        {
            Assert.True(writeAttempted);
            if (holderId is { } id)
            {
                var saved = Assert.Single(restored, type => type.Id == id);
                Assert.Equal(writeFirst, saved.Schema.RootElement.GetProperty("fields").GetArrayLength() > 0);
                if (!writeFirst)
                {
                    using var retry = await editor.PutAsJsonAsync($"/api/document-types/{id}/schema", new { schema = linkedSchema });
                    Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
                }
            }
            else
                Assert.Equal(writeFirst, await db.DomainObjects.AnyAsync(row => row.CompositeTypeId == unit.Id
                    && row.DisplayName == cardName));
        }
        var editedSchema = concurrentWrite == ConcurrentUnitWrite.ExtendSchema;
        if (csv is not null)
        {
            var stored = await db.DataSetSources.AsNoTracking().SingleAsync(row => row.Id == csv.Id);
            Assert.Equal(concurrentWrite == ConcurrentUnitWrite.CsvBeforeLock ? unit.Id : (Guid?)null, stored.MaterializeTypeId);
        }
        if (keepUnits || editedSchema || writeFirst || concurrentWrite == ConcurrentUnitWrite.CsvBeforeLock)
        {
            Assert.False(report.Success);
            var reason = editedSchema ? "изменился во время восстановления" : "держит";
            Assert.Contains(report.Warnings, warning => warning.Contains(unit.Name) && warning.Contains(reason));
            var retained = Assert.Single(restored, type => type.Id == unit.Id);
            if (localFormId is { } formId)
                Assert.True(DocumentTypeSchemaReader.ReferencesType(
                    Assert.Single(restored, type => type.Id == formId).Schema, retained.Id));
            if (editedSchema)
                Assert.Contains(retained.Schema.RootElement.GetProperty("fields").EnumerateArray(),
                    field => field.GetProperty("key").GetString() == extension);
            Assert.Contains(restored, type => type.Id == workBefore.Id);
            Assert.DoesNotContain(restored, type => type.Id == legacyWorkId);
            return;
        }

        Assert.True(report.Success, string.Join("; ", report.Warnings));
        Assert.DoesNotContain(restored, type => type.Code == CoreRecordTypes.UnitCode);
        var workAfter = Assert.Single(restored, type => type.Code == CoreRecordTypes.WorkTypeCode);
        Assert.Equal(legacyWorkId, workAfter.Id);
        Assert.True(JsonElement.DeepEquals(schema.RootElement, workAfter.Schema.RootElement));
        Assert.Empty(target.ServiceProvider.GetRequiredService<IRestoreAftercare>().PreviousCatalogRollbackConflicts(restored));
    }

    private static async Task<DataSetSource?> ArrangeCsvWriteAsync(WorkCatalogRestoreHost host, AppDbContext db,
        Guid unitId, ConcurrentUnitWrite concurrentWrite)
    {
        if (concurrentWrite is not (ConcurrentUnitWrite.CsvBeforeLock or ConcurrentUnitWrite.CsvAfterHolderCheck)) return null;
        var file = DataSetFile.Create("Тестовые единицы", DataSetFormat.Csv, "test/units.csv", CatalogScope.System, null);
        var source = file.AddSource("Единицы", "csv", """[{"name":"Name","sampleValues":["шт"]}]""", 1);
        db.DataSetFiles.Add(file);
        await db.SaveChangesAsync();

        async Task WriteAsync(CancellationToken ct)
        {
            using var editor = host.Services.CreateScope();
            var service = editor.ServiceProvider.GetRequiredService<IDataSetService>();
            var mapping = new Dictionary<string, string> { ["Наименование"] = "Name" };
            if (concurrentWrite == ConcurrentUnitWrite.CsvBeforeLock)
                Assert.Equal(unitId, (await service.SetMaterializationAsync(source.Id, unitId, mapping, null, null, ct))?.MaterializeTypeId);
            else
                await Assert.ThrowsAsync<ConflictException>(() => service.SetMaterializationAsync(source.Id, unitId, mapping, null, null, ct));
        }
        if (concurrentWrite == ConcurrentUnitWrite.CsvBeforeLock) host.BeforeTypeDelete.BeforeLock = WriteAsync;
        else host.BeforeTypeDelete.Edit = WriteAsync;
        return source;
    }

    [Fact]
    public async Task LegacyCopyWithUnits_CannotOpenConflictingPreviousProjectionOnTarget()
    {
        await using var host = new WorkCatalogRestoreHost("id,work");
        await host.InitializeAsync();
        await host.ResetDatabaseAsync();
        await using var copy = new MemoryStream();
        Guid importedUnits;
        using (var seed = host.Services.CreateScope())
        {
            var m = seed.ServiceProvider.GetRequiredService<IMediator>();
            using var empty = JsonDocument.Parse("""{"fields":[]}""");
            importedUnits = (await m.Send(new CreateDocumentTypeCommand("Локальный ОКЕИ", CoreRecordTypes.UnitCode,
                DocumentTypeKind.Composite, null, empty, TypeOwner.Core))).Id;
            await m.Send(new CreateDocumentTypeCommand(CoreRecordTypes.WorkType.Name, "ИмяВидаРаботыЗанято",
                DocumentTypeKind.Composite, null, empty, TypeOwner.Core));
            var (snapshot, _) = await seed.ServiceProvider.GetRequiredService<BackupService>().ExportAsync();
            await using (snapshot) await snapshot.CopyToAsync(copy);
        }

        await host.ResetDatabaseAsync();
        using var target = host.Services.CreateScope();
        using var schema = JsonDocument.Parse("""
            {"fields":[{"key":"Код","type":"number","tags":["identity:1"]},
              {"key":"Наименование","type":"string","tags":["identity:2"]}]}
            """);
        var legacy = await target.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
            "Старый вид работы", CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
        await target.ServiceProvider.ProjectModuleTypesAsync();
        var db = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.DocumentTypes.AnyAsync(type => type.Code == CoreRecordTypes.UnitCode));

        copy.Position = 0;
        var report = await target.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(copy);

        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains(CoreRecordTypes.WorkTypeCode)
            && warning.Contains("Код") && warning.Contains("откате"));
        var restored = await db.DocumentTypes.AsNoTracking().ToListAsync();
        Assert.DoesNotContain(restored, type => type.Id == importedUnits || type.Code == "ИмяВидаРаботыЗанято");
        var work = Assert.Single(restored, type => type.Code == CoreRecordTypes.WorkTypeCode);
        Assert.Equal(legacy.Id, work.Id);
        Assert.True(JsonElement.DeepEquals(schema.RootElement, work.Schema.RootElement));
        Assert.Empty(target.ServiceProvider.GetRequiredService<IRestoreAftercare>().PreviousCatalogRollbackConflicts(restored));
    }

    [Fact]
    public async Task LegacyOpenWorkType_AllowsVariantAndLineDetailsProjection()
    {
        await using var host = new WorkCatalogRestoreHost();
        await host.InitializeAsync();
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var unit = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        using var schema = JsonDocument.Parse($$"""
            {"fields":[{"key":"Шифр","type":"string","tags":["identity"]},
              {"key":"Ед","type":"complex","typeId":"{{unit.Id}}"}]}
            """);
        var work = await m.Send(new CreateDocumentTypeCommand("Старый классификатор", CoreRecordTypes.WorkTypeCode,
            DocumentTypeKind.Composite, null, schema, TypeOwner.Core));

        Assert.Contains("один компонент", (await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.WorkType))).Reason);
        await scope.ServiceProvider.ProjectModuleTypesAsync();

        var types = await scope.ServiceProvider.GetRequiredService<AppDbContext>().DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id);
        Assert.Equal(SchemaEditLevel.Open, types[work.Id].EditLevel);
        Assert.True(JsonElement.DeepEquals(schema.RootElement, types[work.Id].Schema.RootElement));
        var variant = Assert.Single(types.Values, type => type.Code == CoreRecordTypes.WorkVariantCode);
        Assert.Equal(work.Id, DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.WorkVariantWorkTypeKey, types)?.TypeId);
        var line = Assert.Single(types.Values, type => type.Code == WorkRecordTypes.LineDetailsCode);
        Assert.Equal(variant.Id, DocumentTypeSchemaReader.Field(line.Id, "Вариант", types)?.TypeId);
        using var http = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogRead);
        using var response = await http.GetAsync("/api/work-variants?purpose=choice");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyWorkCopy_ReportsDeferredLineProjectionAndPreservesLegacyType(bool incompatibleTarget)
    {
        await using var host = new WorkCatalogRestoreHost();
        await host.InitializeAsync();
        await host.ResetDatabaseAsync();
        await using var copy = new MemoryStream();
        var (code, name, field, module) = incompatibleTarget
            ? (CoreRecordTypes.WorkVariantCode, "Старые варианты работ", "ВидРаботы", "id")
            : (WorkRecordTypes.LineDetailsCode, "Старые сведения строки", "Сведение", WorkModule.ModuleCode);
        Guid legacyId;
        using (var seed = host.Services.CreateScope())
        {
            var m = seed.ServiceProvider.GetRequiredService<IMediator>();
            var legacy = await m.Send(new CreateDocumentTypeCommand(name, code,
                DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""{"fields":[{"key":"{{field}}","type":"string"}]}"""),
                module));
            legacyId = legacy.Id;
            await seed.ServiceProvider.ProjectModuleTypesAsync();
            var (snapshot, _) = await seed.ServiceProvider.GetRequiredService<BackupService>().ExportAsync();
            await using (snapshot) await snapshot.CopyToAsync(copy);
        }

        await host.ResetDatabaseAsync();
        using var target = host.Services.CreateScope();
        await target.ServiceProvider.ProjectModuleTypesAsync();
        copy.Position = 0;
        var report = await target.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(copy);
        Assert.True(report.Success, string.Join("; ", report.Warnings));
        var warning = Assert.Single(report.Warnings, warning => warning.Contains(WorkRecordTypes.LineDetailsCode)
            && warning.Contains("отложена"));
        Assert.Contains(name, warning);
        if (incompatibleTarget) Assert.Contains("несовместимый вид или владельца", warning);
        Assert.Null(await target.ServiceProvider.GetRequiredService<IModuleTypes>().FindAsync(WorkRecordTypes.LineDetailsCode));
        var db = target.ServiceProvider.GetRequiredService<AppDbContext>();
        var restored = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == code);
        Assert.Equal(legacyId, restored.Id);
        Assert.Contains(restored.Schema.RootElement.GetProperty("fields").EnumerateArray(),
            entry => entry.GetProperty("key").GetString() == field);
    }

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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task ForeignCopy_ReplacesUnitsWhenSharedWorkTypeIsUpdated(bool retainedHolder, bool sharedSubtype)
    {
        await using var host = new WorkCatalogRestoreHost();
        await host.InitializeAsync();
        await host.ResetDatabaseAsync();

        const string subtypeCode = "ПодтипЗаводскихЕдиниц";
        const string subtypeName = "Подтип единиц из общей копии";
        Guid workId;
        Guid? subtypeId = null;
        await using var baseline = new MemoryStream();
        await using (var seed = host.Services.CreateAsyncScope())
        {
            var m = seed.ServiceProvider.GetRequiredService<IMediator>();
            using var schema = JsonDocument.Parse("""{"fields":[{"key":"Комментарий","type":"string"}]}""");
            var work = await m.Send(new CreateDocumentTypeCommand("Старый вид работы", CoreRecordTypes.WorkTypeCode,
                DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
            workId = work.Id;
            if (sharedSubtype)
            {
                var subtype = await m.Send(new CreateDocumentTypeCommand(subtypeName, subtypeCode,
                    DocumentTypeKind.Composite, null, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core));
                subtypeId = subtype.Id;
            }
            var (snapshot, _) = await seed.ServiceProvider.GetRequiredService<BackupService>().ExportAsync();
            await using (snapshot) await snapshot.CopyToAsync(baseline);
        }

        await host.ResetDatabaseAsync();
        Guid sourceUnitId;
        await using var copy = new MemoryStream();
        await using (var source = host.Services.CreateAsyncScope())
        {
            var backup = source.ServiceProvider.GetRequiredService<BackupService>();
            baseline.Position = 0;
            var initial = await backup.ImportAsync(baseline);
            Assert.True(initial.Success, string.Join("; ", initial.Warnings));
            sourceUnitId = await ReadUnitsOfSharedWorkTypeAsync(source.ServiceProvider, workId);
            if (subtypeId is { } sourceSubtype)
                await source.ServiceProvider.GetRequiredService<IMediator>().Send(new UpdateDocumentTypeCommand(
                    sourceSubtype, subtypeName, subtypeCode, sourceUnitId));
            var (snapshot, _) = await backup.ExportAsync();
            await using (snapshot) await snapshot.CopyToAsync(copy);
        }

        await host.ResetDatabaseAsync();
        await using var target = host.Services.CreateAsyncScope();
        var targetBackup = target.ServiceProvider.GetRequiredService<BackupService>();
        baseline.Position = 0;
        var restoredBaseline = await targetBackup.ImportAsync(baseline);
        Assert.True(restoredBaseline.Success, string.Join("; ", restoredBaseline.Warnings));
        var localUnitId = await ReadUnitsOfSharedWorkTypeAsync(target.ServiceProvider, workId);
        Assert.NotEqual(sourceUnitId, localUnitId);
        if (subtypeId is { } targetSubtype)
            await target.ServiceProvider.GetRequiredService<IMediator>().Send(new UpdateDocumentTypeCommand(
                targetSubtype, subtypeName, subtypeCode, localUnitId));
        if (retainedHolder)
        {
            using var schema = JsonDocument.Parse($$"""
                {"fields":[{"key":"Единица","type":"complex","typeId":"{{localUnitId}}"}]}
                """);
            await target.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
                "Локальная форма с единицей", "ЛокальнаяФормаСЕдиницей", DocumentTypeKind.Composite,
                null, schema, TypeOwner.Core));
        }

        copy.Position = 0;
        var report = await targetBackup.ImportAsync(copy);
        if (retainedHolder)
        {
            Assert.False(report.Success);
            Assert.Contains(report.Warnings, warning => warning.Contains("public.document_types.Schema"));
        }
        else
        {
            Assert.True(report.Success, string.Join("; ", report.Warnings));
        }
        var expectedUnitId = retainedHolder ? localUnitId : sourceUnitId;
        Assert.Equal(expectedUnitId, await ReadUnitsOfSharedWorkTypeAsync(target.ServiceProvider, workId));
        if (subtypeId is { } id)
        {
            var db = target.ServiceProvider.GetRequiredService<AppDbContext>();
            var subtype = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == id);
            Assert.Equal(expectedUnitId, subtype.ParentId);
        }
    }

    private static async Task<Guid> ReadUnitsOfSharedWorkTypeAsync(IServiceProvider services, Guid workId)
    {
        var db = services.GetRequiredService<AppDbContext>();
        var all = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id);
        var unit = Assert.Single(all.Values, type => type.Code == CoreRecordTypes.UnitCode);
        Assert.Equal(CoreRecordTypes.WorkTypeCode, all[workId].Code);
        Assert.Equal(unit.Id, DocumentTypeSchemaReader.Field(workId, CoreRecordTypes.UnitCode, all)?.TypeId);
        return unit.Id;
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
