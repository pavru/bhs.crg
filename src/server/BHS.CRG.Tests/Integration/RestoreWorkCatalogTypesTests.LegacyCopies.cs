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
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Modules.Work;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class RestoreWorkCatalogTypesTests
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
        await using var host = new WorkCatalogRestoreHost(workEnabled: module == WorkModule.ModuleCode);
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
        Guid legacyRecordId;
        using (var seed = host.Services.CreateScope())
        {
            var work = await seed.ServiceProvider.GetRequiredService<IMediator>().Send(new CreateDocumentTypeCommand(
                "Старый вид работы", CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite, null, schema, TypeOwner.Core));
            legacyWorkId = work.Id;
            using var values = JsonDocument.Parse(useLegacyIdentity
                ? """{"Шифр":"W-17","Описание":"Открытая прокладка"}"""
                : """{"Код":17,"Наименование":"Открытая прокладка"}""");
            var sourceDb = seed.ServiceProvider.GetRequiredService<AppDbContext>();
            var row = DomainObject.Create(work.Id, "Открытая прокладка", values, CatalogScope.System, null);
            sourceDb.DomainObjects.Add(row);
            await sourceDb.SaveChangesAsync();
            legacyRecordId = row.Id;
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
            host.BeforeTypeDelete.AfterHolderCheck = async ct =>
            {
                var draft = JsonNode.Parse(unit.Schema.RootElement.GetRawText())!;
                draft["fields"]!.AsArray().Add(new JsonObject { ["key"] = extension, ["type"] = "string" });
                using var updatedSchema = JsonDocument.Parse(draft.ToJsonString());
                await using var edit = host.Services.CreateAsyncScope();
                var edited = edit.ServiceProvider.GetRequiredService<AppDbContext>();
                var current = await edited.DocumentTypes.SingleAsync(type => type.Id == unit.Id, ct);
                current.UpdateSchema(updatedSchema);
                await edited.SaveChangesAsync(ct);
            };
        }

        const string cardName = "Параллельная единица";
        var writeFirst = concurrentWrite is ConcurrentUnitWrite.CreateBeforeLock or ConcurrentUnitWrite.ReferenceBeforeLock;
        var writeDuringRestore = concurrentWrite is ConcurrentUnitWrite.CreateAfterHolderCheck or ConcurrentUnitWrite.ReferenceAfterHolderCheck;
        var writeSchema = concurrentWrite is ConcurrentUnitWrite.ReferenceBeforeLock or ConcurrentUnitWrite.ReferenceAfterHolderCheck;
        using var editor = writeFirst || writeDuringRestore
            ? await GrantedSignIn.WithPermissionsAsync(host, writeSchema
                ? [CorePermissions.TypesEdit]
                : [CorePermissions.CatalogEdit, CorePermissions.UnitsEdit])
            : null;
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
            else if (writeSchema) host.BeforeTypeDelete.AfterTypeLocks = Write;
            else host.BeforeTypeDelete.AfterHolderCheck = Write;
        }

        var csv = await ArrangeCsvWriteAsync(host, db, unit.Id, concurrentWrite);
        copy.Position = 0;
        var report = await target.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(copy);
        var restored = await db.DocumentTypes.AsNoTracking().ToListAsync();
        if (editor is not null)
        {
            Assert.True(writeAttempted, string.Join(" | ", report.Warnings));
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

        await target.ServiceProvider.ProjectModuleTypesAsync();
        var repeated = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == CoreRecordTypes.WorkTypeCode);
        Assert.Equal((workAfter.Id, workAfter.UpdatedAt), (repeated.Id, repeated.UpdatedAt));
        Assert.True(JsonElement.DeepEquals(schema.RootElement, repeated.Schema.RootElement));

        var classifier = target.ServiceProvider.GetRequiredService<IModuleWorkTypes>();
        Assert.Equal(legacyRecordId, Assert.Single((await classifier.GetAsync([legacyRecordId]))!).Id);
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
        else host.BeforeTypeDelete.AfterHolderCheck = WriteAsync;
        return source;
    }
}
