using System.IO.Compression;
using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Work;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed partial class RestoreWorkCatalogTypesTests(WorkCatalogRestoreHost host) : IClassFixture<WorkCatalogRestoreHost>
{
    private const string CardName = "Параллельная единица";
    private const string GroupName = "Параллельно сохранённая группа";
    private const string HolderCode = "ConcurrentUnitHolder";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyOpenWorkType_AllowsVariantAndLineDetailsProjection(bool extend)
    {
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

        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        Assert.Contains(warnings, warning => warning.Contains(CoreRecordTypes.WorkTypeCode) && warning.Contains("один компонент"));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var types = await db.DocumentTypes.AsNoTracking().ToDictionaryAsync(type => type.Id);
        Assert.Equal(SchemaEditLevel.Open, types[work.Id].EditLevel);
        Assert.True(JsonElement.DeepEquals(schema.RootElement, types[work.Id].Schema.RootElement));
        var variant = Assert.Single(types.Values, type => type.Code == CoreRecordTypes.WorkVariantCode);
        Assert.Equal(work.Id, DocumentTypeSchemaReader.Field(variant.Id, CoreRecordTypes.WorkVariantWorkTypeKey, types)?.TypeId);
        var line = Assert.Single(types.Values, type => type.Code == WorkRecordTypes.LineDetailsCode);
        Assert.Equal(work.Id, DocumentTypeSchemaReader.Field(line.Id, "ВидРаботы", types)?.TypeId);
        Assert.Equal(variant.Id, DocumentTypeSchemaReader.Field(line.Id, "Вариант", types)?.TypeId);
        Assert.Equal(unit.Id, DocumentTypeSchemaReader.Field(line.Id, "Единица", types)?.TypeId);

        if (extend)
        {
            var draft = JsonNode.Parse(line.Schema.RootElement.GetRawText())!;
            draft["fields"]!.AsArray().Add(new JsonObject { ["key"] = "ДопускЗаказчика", ["type"] = "string" });
            using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
            using var saved = await editor.PutAsJsonAsync($"/api/document-types/{line.Id}/schema",
                new { schema = draft.ToJsonString() });
            Assert.Equal(HttpStatusCode.OK, saved.StatusCode);
            line = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == line.Id);
            Assert.Contains(DocumentTypeSchemaReader.OwnFields(line.Schema), field => field.Key == "ДопускЗаказчика");
        }
        var repeatedWarnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: repeatedWarnings);
        Assert.Equal(warnings, repeatedWarnings);
        var repeatedLine = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == WorkRecordTypes.LineDetailsCode);
        Assert.Equal((line.Id, line.UpdatedAt), (repeatedLine.Id, repeatedLine.UpdatedAt));
        Assert.True(JsonElement.DeepEquals(line.Schema.RootElement, repeatedLine.Schema.RootElement));

        using var http = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogRead);
        using var response = await http.GetAsync("/api/work-variants?purpose=choice");
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
    }

    [Theory]
    [InlineData(false, TypeStorage.ModuleTable, false)]
    [InlineData(true, TypeStorage.ModuleTable, false)]
    [InlineData(true, TypeStorage.SharedObject, false)]
    [InlineData(false, TypeStorage.ModuleTable, true)]
    public async Task LegacyLineDetailsReportsConflictOrSkipAndKeepsStoredSchema(
        bool hasTargets, TypeStorage storage, bool previousProjectorOnly)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        if (hasTargets) await CreateLineTargetsAsync();

        const string name = "Старые сведения строки";
        const string code = WorkRecordTypes.LineDetailsCode;
        using var schema = JsonDocument.Parse(previousProjectorOnly
            ? """{"fields":[{"key":"Комментарий","type":"text","origin":"module","title":"Прежняя подпись","moduleTitle":42}]}"""
            : """{"fields":[{"key":"Комментарий","type":"string"}]}""");
        var legacy = DocumentType.Create(name, code, DocumentTypeKind.Composite, null, schema,
            WorkModule.ModuleCode, TypeVisibility.Shared, storage: storage);
        // Состояние уже установленной старой версии. Импорт проверяется отдельно
        // и может удалить свободную новую цепочку до запуска проектора.
        db.DocumentTypes.Add(legacy);
        await db.SaveChangesAsync();
        var before = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == code);
        Assert.Equal((legacy.Id, storage, SchemaEditLevel.Open), (before.Id, before.Storage, before.EditLevel));

        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == code);
        Assert.Equal((before.Id, before.Storage, before.EditLevel, before.UpdatedAt),
            (saved.Id, saved.Storage, saved.EditLevel, saved.UpdatedAt));
        Assert.True(JsonElement.DeepEquals(schema.RootElement, saved.Schema.RootElement));
        Assert.Equal(hasTargets, await db.DocumentTypes.AnyAsync(type => type.Code == CoreRecordTypes.UnitCode));
        Assert.Equal(hasTargets, await db.DocumentTypes.AnyAsync(type => type.Code == CoreRecordTypes.WorkVariantCode));
        if (storage == TypeStorage.ModuleTable)
            Assert.Contains(warnings, warning => warning.Contains("отката") && warning.Contains(code)
                && warning.Contains(previousProjectorOnly
                    ? "Прежний проектор ожидает строку в свойстве «moduleTitle» поля «Комментарий»." : "Комментарий"));
        else
            Assert.Contains(warnings, warning => warning.Contains(code) && warning.Contains(nameof(TypeStorage.SharedObject))
                && warning.Contains("Сохранённая схема остаётся в силе."));

        if (!previousProjectorOnly) return;
        await CreateLineTargetsAsync();
        var lineSpec = Assert.Single(ModuleTypeProjector.PreviousCatalogSpecs(
            scope.ServiceProvider.GetRequiredService<ModuleRegistry>()), spec => spec.Code == code);
        var projected = Assert.IsType<DocumentType>(await m.Send(new ProjectModuleTypeCommand(lineSpec)));
        Assert.Equal((legacy.Id, SchemaEditLevel.Extendable), (projected.Id, projected.EditLevel));

        async Task CreateLineTargetsAsync()
        {
            foreach (var spec in new[] { CoreRecordTypes.Unit, CoreRecordTypes.WorkType, CoreRecordTypes.WorkVariant })
                Assert.NotNull(await m.Send(new ProjectModuleTypeCommand(spec)));
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task CatalogCardAndNamesakeRestoreKeepOnlyTheWinningWrite(bool writeFirst)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var unit = await ProjectUnitAsync(scope);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit, CorePermissions.UnitsEdit);
        async Task Write(CancellationToken ct)
        {
            using var response = await editor.PostAsJsonAsync("/api/common-data/", new
            {
                displayName = CardName,
                compositeTypeId = unit.Id,
                scope = "System",
                data = "{}",
            }, ct);
            Assert.Equal(writeFirst ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
        }

        ArrangeWrite(unit.Id, writeFirst, Write);
        var (report, copyId) = await RestoreNamesakeAsync(scope, unit);

        await AssertResultAsync(scope, report, unit.Id, copyId, writeFirst ? "public.domain_objects.CompositeTypeId" : null);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var cards = await db.DomainObjects.AsNoTracking().Where(row => row.DisplayName == CardName).ToListAsync();
        if (writeFirst) Assert.Equal(unit.Id, Assert.Single(cards).CompositeTypeId);
        else Assert.Empty(cards);
    }

    [Theory]
    [InlineData(true, "D", false)]
    [InlineData(true, "N", false)]
    [InlineData(false, "N", false)]
    [InlineData(true, "N", true)]
    [InlineData(false, "N", true)]
    public async Task SchemaReferenceAndNamesakeRestoreKeepOnlyTheWinningWrite(bool writeFirst, string idFormat, bool grouped)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        var unit = await ProjectUnitAsync(scope);
        var form = await CreateTypeAsync(scope, HolderCode);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        var linked = SchemaWithField(new { key = "Ед", type = "complex", typeId = unit.Id.ToString(idFormat) }, grouped);
        async Task Write(CancellationToken ct)
        {
            using var response = await editor.PutAsJsonAsync(
                $"/api/document-types/{form.Id}/schema", new { schema = linked }, ct);
            Assert.Equal(writeFirst ? HttpStatusCode.OK : HttpStatusCode.Conflict, response.StatusCode);
        }

        ArrangeWrite(unit.Id, writeFirst, Write);
        var (report, copyId) = await RestoreNamesakeAsync(scope, unit);

        await AssertResultAsync(scope, report, unit.Id, copyId, writeFirst ? "public.document_types.Schema" : null);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == form.Id);
        var refersToUnit = grouped
            ? TypeOwnershipRules.SupportsOf(saved).Any(support => support.TypeId == unit.Id)
            : DocumentTypeSchemaReader.ReferencesType(saved.Schema, unit.Id);
        Assert.Equal(writeFirst, refersToUnit);
        if (!writeFirst)
        {
            using var retry = await editor.PutAsJsonAsync($"/api/document-types/{form.Id}/schema", new { schema = linked });
            Assert.Equal(HttpStatusCode.Conflict, retry.StatusCode);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task RestoreKeepsNamesakeEditedAfterHolderCheck(bool editGroup)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        // Заводское определение закрывает редактирование метаданных. Группу
        // меняем через штатный редактор открытого типа, схему — у единицы.
        var unit = editGroup ? await CreateTypeAsync(scope, "RestoreGroupNamesake") : await ProjectUnitAsync(scope);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        var fieldCount = unit.Schema.RootElement.GetProperty("fields").GetArrayLength();
        var draft = JsonNode.Parse(unit.Schema.RootElement.GetRawText())!;
        draft["fields"]!.AsArray().Add(new JsonObject { ["key"] = "Примечание", ["type"] = "string" });
        var changedSchema = draft.ToJsonString();
        async Task Write(CancellationToken ct)
        {
            using var response = editGroup
                ? await editor.PutAsJsonAsync($"/api/document-types/{unit.Id}/group", new { group = GroupName }, ct)
                : await editor.PutAsJsonAsync($"/api/document-types/{unit.Id}/schema", new { schema = changedSchema }, ct);
            Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        }

        ArrangeWrite(unit.Id, writeFirst: false, Write);
        var (report, copyId) = await RestoreNamesakeAsync(scope, unit);

        await AssertResultAsync(scope, report, unit.Id, copyId, "изменился во время восстановления", unit.Code);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == unit.Id);
        Assert.Equal(editGroup ? GroupName : null, saved.Group);
        var fields = saved.Schema.RootElement.GetProperty("fields").EnumerateArray().ToArray();
        Assert.Equal(fieldCount + (editGroup ? 0 : 1), fields.Length);
        if (!editGroup)
            Assert.Contains(fields, field => field.GetProperty("key").GetString() == "Примечание");
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task SchemaWriteKeepsObjectDefaultWithExternalUuid(bool create, bool grouped)
    {
        await host.ResetDatabaseAsync();
        using var scope = host.Services.CreateScope();
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.TypesEdit);
        var value = new { Артикул = "17", type = "doc-ref", typeId = Guid.NewGuid() };
        var schema = SchemaWithField(new { key = "Material", type = "number", defaultValue = value }, grouped);

        var existing = create ? null : await CreateTypeAsync(scope, HolderCode);
        using var response = existing is not null
            ? await editor.PutAsJsonAsync($"/api/document-types/{existing.Id}/schema", new { schema })
            : await editor.PostAsJsonAsync("/api/document-types/", new
            {
                name = HolderCode, code = HolderCode, kind = "Composite", module = "core", schema,
            });

        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == HolderCode);
        var fieldContainer = grouped ? stored.Schema.RootElement.GetProperty("groups")[0] : stored.Schema.RootElement;
        var storedDefault = fieldContainer.GetProperty("fields")[0].GetProperty("defaultValue");
        Assert.True(JsonElement.DeepEquals(JsonSerializer.SerializeToElement(value), storedDefault));
    }

    [Fact]
    public async Task GroupEditOnPreviouslyReadTypeKeepsRestoredSchema()
    {
        await host.ResetDatabaseAsync();
        using var editor = host.Services.CreateScope();
        using var importing = host.Services.CreateScope();
        var form = await CreateTypeAsync(editor, HolderCode);
        using var replacement = JsonDocument.Parse("""{"fields":[{"key":"Примечание","type":"string"}]}""");

        var report = await RestoreTypeAsync(importing, form, form.Id, replacement.RootElement);
        Assert.True(report.Success, string.Join(" | ", report.Warnings));
        Assert.Empty(form.Schema.RootElement.GetProperty("fields").EnumerateArray());

        var mediator = editor.ServiceProvider.GetRequiredService<IMediator>();
        var updated = await mediator.Send(new SetDocumentTypeGroupCommand(form.Id, GroupName));
        Assert.Equal(GroupName, updated.Group);
        Assert.True(JsonElement.DeepEquals(replacement.RootElement, updated.Schema.RootElement));
        var db = editor.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == form.Id);
        Assert.Equal(GroupName, stored.Group);
        Assert.True(JsonElement.DeepEquals(replacement.RootElement, stored.Schema.RootElement));
    }

    private void ArrangeWrite(Guid typeId, bool writeFirst, Func<CancellationToken, Task> write)
    {
        host.BeforeTypeDelete.TypeId = typeId;
        host.BeforeTypeDelete.BeforeLock = writeFirst ? write : null;
        host.BeforeTypeDelete.AfterHolderCheck = writeFirst ? null : write;
    }

    private static string SchemaWithField<T>(T field, bool grouped)
    {
        var fields = new[] { field };
        return grouped
            ? JsonSerializer.Serialize(new { groups = new[] { new { name = GroupName, fields } } })
            : JsonSerializer.Serialize(new { fields });
    }

    private static async Task<DocumentType> ProjectUnitAsync(IServiceScope scope) =>
        Assert.IsType<DocumentType>(await scope.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)));

    private static async Task<DocumentType> CreateTypeAsync(IServiceScope scope, string code,
        DocumentTypeKind kind = DocumentTypeKind.Composite, string schema = """{"fields":[]}""")
    {
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        return await mediator.Send(new CreateDocumentTypeCommand(
            code, code, kind, null, JsonDocument.Parse(schema)));
    }

    private static async Task<(RestoreReport Report, Guid CopyId)> RestoreNamesakeAsync(
        IServiceScope scope, DocumentType unit)
    {
        var copyId = Guid.NewGuid();
        var report = await RestoreTypeAsync(scope, unit, copyId, unit.Schema.RootElement);
        return (report, copyId);
    }

    internal static Task<RestoreReport> RestoreTypeAsync(
        IServiceScope scope, DocumentType current, Guid copyId, JsonElement schema, BackupDataSetSource[]? sources = null)
        => RestoreManifestAsync(scope, ReplacementManifest(current, copyId, schema) with { DataSetSources = sources });

    private static BackupManifest ReplacementManifest(DocumentType current, Guid copyId, JsonElement schema)
    {
        return CatalogCopy(CopyDefinition(current) with { Id = copyId, Schema = schema });
    }

    private static async Task<RestoreReport> RestoreManifestAsync(
        IServiceScope scope, BackupManifest manifest, long? continueAtVersion = null)
    {
        using var stream = new MemoryStream();
        await PackManifestAsync(stream, manifest);
        return await scope.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(stream, continueAtVersion: continueAtVersion);
    }

    private static async Task PackManifestAsync(MemoryStream stream, BackupManifest manifest)
    {
        using (var zip = new ZipArchive(stream, ZipArchiveMode.Create, leaveOpen: true))
        {
            await using var entry = zip.CreateEntry("manifest.json").Open();
            await JsonSerializer.SerializeAsync(entry, manifest);
        }
        stream.Position = 0;
    }

    private async Task AssertResultAsync(IServiceScope scope, RestoreReport report, Guid localId, Guid copyId, string? conflict,
        string code = CoreRecordTypes.UnitCode)
    {
        Assert.True(report.Success == (conflict is null), string.Join(" | ", report.Warnings));
        Assert.Null(host.BeforeTypeDelete.BeforeLock);
        Assert.Null(host.BeforeTypeDelete.AfterHolderCheck);
        if (conflict is not null) Assert.Contains(report.Warnings, warning => warning.Contains(conflict));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var saved = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Code == code);
        Assert.Equal(conflict is null ? copyId : localId, saved.Id);
    }
}
