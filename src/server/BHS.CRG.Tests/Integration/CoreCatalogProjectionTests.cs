using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Modules;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed partial class CoreCatalogProjectionTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Theory]
    [InlineData(true, false, "complex")]
    [InlineData(true, true, "complex")]
    [InlineData(false, false, "complex")]
    [InlineData(false, true, "complex")]
    [InlineData(true, true, "doc-ref")]
    [InlineData(false, true, "doc-ref")]
    public async Task SystemWorkUnit_ChecksAnExtraUnitFieldAgainstTheStoredAssignment(
        bool previouslyProjected, bool extraFirst, string extraKind)
    {
        var seed = new WorkTypeSeed(fixture);
        var units = (await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var declaration = previouslyProjected ? CoreRecordTypes.WorkType : CoreRecordTypes.WorkType with
        {
            Fields = CoreRecordTypes.WorkType.Fields.Take(6).Select(field => field with { ReferenceOnly = false }).ToArray(),
        };
        var work = (await seed.SendAsync(new ProjectModuleTypeCommand(declaration)))!;
        var metre = await seed.RecordAsync(units.Id, "м");
        var box = await seed.RecordAsync(units.Id, "уп.");
        var schema = JsonNode.Parse(work.Schema.RootElement.GetRawText())!;
        const string extra = "ЕдиницаУчётаТары";
        var oldFields = schema["fields"]!.AsArray();
        oldFields.Insert(extraFirst ? 0 : oldFields.Count, new JsonObject
        {
            ["key"] = extra, ["type"] = extraKind, ["typeId"] = units.Id.ToString(),
        });
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var saved = await editor.PutAsJsonAsync($"/api/document-types/{work.Id}/schema", new { schema = schema.ToJsonString() });
        saved.EnsureSuccessStatusCode();
        await seed.RecordAsync(work.Id, "Трасса", JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["Код"] = "01", ["Наименование"] = "Трасса", [CoreRecordTypes.UnitCode] = WorkTypeSeed.Ref(metre),
            [extra] = WorkTypeSeed.Ref(box),
        }));

        var inventory = Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()),
            item => item.Catalog == CoreRecordTypes.WorkTypeCode);
        Assert.Contains(extra, Assert.Single(inventory.Types).ExtensionFields);
        Assert.Equal(new CoreCatalogUnitValue("reference", 1, 0), Assert.Single(inventory.Units));
        var projection = await seed.SendAsync(new ProjectCoreCatalogCommand(CoreRecordTypes.WorkType));
        Assert.Equal(inventory.Reason, projection.Reason);
        if (!previouslyProjected && extraFirst)
        {
            Assert.Contains("изменила бы действующую единицу", inventory.Reason);
            return;
        }
        Assert.Null(projection.Reason);
        using var scope = fixture.Services.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var fields = DocumentTypeSchemaReader.EffectiveFields(work.Id, all.ToDictionary(type => type.Id));
        Assert.True(Assert.Single(fields, field => field.Key == CoreRecordTypes.OnecKey).Locked);
        Assert.True(Assert.Single(fields, field => field.Key == CoreRecordTypes.UnitCode).ReferenceOnly);
        Assert.Contains(fields, field => field.Key == extra && !field.ReferenceOnly);
    }

    [Fact]
    public async Task RoleUnderAnotherCode_IsProtectedInPlaceWithArchivedChild()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var units = await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var root = CreateType("SkladItems", null, """
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Подпись","title":"Подпись","type":"string","tags":["identity"]},
                {"key":"СтарыйАртикул","title":"Артикул поставщика","type":"string","tags":["nomenclature.article"]},
                {"key":"Примечание","title":"Примечание","type":"text"}]}
            """);
        root.SetAbstract(true);
        var child = CreateType("SkladAnchors", root.Id, """{"fields":[]}""");
        await types.AddAsync(root);
        await types.AddAsync(child);
        await types.SaveChangesAsync();
        var now = DateTimeOffset.UtcNow;
        var row = DomainObject.Restore(Guid.NewGuid(), child.Id, "Анкер", JsonDocument.Parse(
            """{"Подпись":"Анкер","СтарыйАртикул":"A-1","Примечание":"сохранить","КлючВ1С":"1c-anchor","СтароеПоле":"лишнее"}"""),
            CatalogScope.System, null, now, now, ["Крепёж"], now);
        await records.AddAsync(row);
        await records.SaveChangesAsync();

        var projected = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.False(projected.NeedsCreation);
        Assert.Null(projected.Reason);
        var all = await types.GetAllAsync();
        var saved = Assert.IsType<DocumentType>(RoleResolution.Role(FunctionalTag.RoleNomenclature, all).Root);
        Assert.Equal(root.Id, saved.Id);
        Assert.Equal("SkladItems", saved.Code);
        Assert.True(saved.IsAbstract);
        Assert.DoesNotContain(all, type => type.Code == CoreRecordTypes.NomenclatureCode);
        Assert.Equal(TypeOwner.Core, saved.Module);
        Assert.Equal(SchemaEditLevel.Extendable, saved.EditLevel);
        Assert.Contains(saved.Schema.RootElement.GetProperty("fields").EnumerateArray(), field =>
            field.GetProperty("key").GetString() == "СтарыйАртикул"
            && field.GetProperty("origin").GetString() == "module");
        Assert.Equal(units!.Id, DocumentTypeSchemaReader.EffectiveFields(child.Id, all.ToDictionary(t => t.Id))
            .Single(field => field.Key == CoreRecordTypes.UnitCode).TypeId);
        var persisted = Assert.IsType<DomainObject>(await records.GetByIdAsync(row.Id));
        Assert.True(persisted.IsArchived);
        Assert.Equal("сохранить", persisted.Data.RootElement.GetProperty("Примечание").GetString());
        Assert.Contains("Крепёж", persisted.Aliases);
        var inventory = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()),
            entry => entry.Catalog == CoreRecordTypes.NomenclatureCode);
        Assert.Contains(inventory.Types, type => type.Id == root.Id && type.ExtensionFields.Contains("Примечание"));
        Assert.Contains(inventory.Types, type => type.Id == child.Id && type.Archived == 1);
        Assert.Null((await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature))).Reason);

        var editor = JsonNode.Parse(saved.Schema.RootElement.GetRawText())!.AsObject();
        editor["tags"] = new JsonArray();
        var roleRefusal = await Assert.ThrowsAsync<ConflictException>(() => m.Send(
            new UpdateDocumentTypeSchemaCommand(saved.Id, JsonDocument.Parse(editor.ToJsonString()))).AsTask());
        Assert.Contains("Роль системного справочника", roleRefusal.Message);
        editor = JsonNode.Parse(saved.Schema.RootElement.GetRawText())!.AsObject();
        var fields = editor["fields"]!.AsArray();
        fields.Remove(fields.Single(node => node!["key"]!.GetValue<string>() == CoreRecordTypes.OnecKey));
        var fieldRefusal = await Assert.ThrowsAsync<ConflictException>(() => m.Send(
            new UpdateDocumentTypeSchemaCommand(saved.Id, JsonDocument.Parse(editor.ToJsonString()))).AsTask());
        Assert.Contains("Ключ в 1С", fieldRefusal.Message);

        await Assert.ThrowsAsync<ConflictException>(() => m.Send(new UpdateDocumentTypeSchemaCommand(
            child.Id, JsonDocument.Parse("""{"fields":[],"excludedFields":["КлючВ1С"]}"""))).AsTask());
        await Assert.ThrowsAsync<ConflictException>(() => m.Send(new CreateDocumentTypeCommand(
            "Вид с дубликатом", "DuplicateCoreCatalogField", DocumentTypeKind.Composite, saved.Id,
            JsonDocument.Parse("""{"fields":[{"key":"СтарыйАртикул","type":"string"}]}"""))).AsTask());

        await Assert.ThrowsAsync<ConflictException>(() => m.Send(new MigrateFieldKeyCommand(
            child.Id, CoreRecordTypes.OnecKey, "ДругойКлюч")).AsTask());
        var audit = await m.Send(new ApplyAuditFixesCommand(
            [new(row.Id, "remove", CoreRecordTypes.OnecKey), new(row.Id, "remove", "СтароеПоле")]));
        Assert.Equal(1, audit.Applied);
        Assert.Equal(1, audit.Skipped);
        var repaired = (await records.GetByIdAsync(row.Id))!.Data.RootElement;
        Assert.Equal("1c-anchor", repaired.GetProperty(CoreRecordTypes.OnecKey).GetString());
        Assert.False(repaired.TryGetProperty("СтароеПоле", out _));
    }

    [Fact]
    public async Task LegacyTagsAndWorkIdentities_AreAdoptedWithoutDuplicateKeys()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var units = await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""
                {"fields":[{"key":"Наименование","title":17,"type":"string","tags":["identity",null,15]},
                            {"key":"Пометка","type":"string","origin":42}]}
                """)));
        Assert.Null((await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Unit))).Reason);
        var inventory = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()),
            catalog => catalog.Catalog == CoreRecordTypes.UnitCode);
        Assert.Contains("Пометка", Assert.Single(inventory.Types).ExtensionFields);

        var works = CreateType(CoreRecordTypes.WorkTypeCode, null, $$"""
            {"fields":[{"key":"КодЗаказчика","type":"string","tags":["identity:1"]},
              {"key":"ИмяЗаказчика","type":"string","tags":["identity:2"]},
              {"key":"ЕдЗаказчика","type":"complex","typeId":"{{units.Id}}"}]}
            """);
        await types.AddAsync(works);
        await types.SaveChangesAsync();
        Assert.Null((await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.WorkType))).Reason);
        var all = await types.GetAllAsync();
        var saved = Assert.Single(all, type => type.Id == works.Id);
        var keys = WorkTypeKeys.Of(saved, all, [units.Id]);
        Assert.Equal("КодЗаказчика", keys.Code);
        Assert.Equal("ИмяЗаказчика", keys.Name);
        Assert.Equal("ЕдЗаказчика", keys.Unit);
    }

    [Fact]
    public async Task InventoryRequiresCatalogReadAndFiltersTheIncomingSummary()
    {
        const string url = "/api/document-types/core-catalog-inventory";
        using (var scope = fixture.Services.CreateScope())
        {
            var m = scope.ServiceProvider.GetRequiredService<IMediator>();
            var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
            var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
            var holder = CreateType("CatalogHolder", null, """{"fields":[]}""");
            await types.AddAsync(holder);
            await types.SaveChangesAsync();
            var rows = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
            var unit = DomainObject.Create(units.Id, "Штука", JsonDocument.Parse("{}"), CatalogScope.System, null);
            await rows.AddAsync(unit);
            await rows.AddAsync(DomainObject.Create(holder.Id, "Ссылка",
                JsonDocument.Parse($$"""{"Единица":{"$ref":"catalog","entryId":"{{unit.Id}}"} }"""),
                CatalogScope.System, null));
            await rows.SaveChangesAsync();
        }

        using var schemaEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        Assert.Equal(HttpStatusCode.Forbidden, (await schemaEditor.GetAsync(url)).StatusCode);

        using var catalogEditor = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        using var response = await catalogEditor.GetAsync(url);
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        var data = await response.Content.ReadFromJsonAsync<JsonElement>();
        Assert.All(data.EnumerateArray(), item => Assert.True(
            !item.TryGetProperty("incomingReferrers", out var incoming) || incoming.ValueKind == JsonValueKind.Null));

        using var documentReader = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead, "id.document.read");
        var detailed = await documentReader.GetFromJsonAsync<JsonElement>(url);
        var unitInventory = Assert.Single(detailed.EnumerateArray(),
            item => item.GetProperty("catalog").GetString() == CoreRecordTypes.UnitCode);
        Assert.Equal(1, unitInventory.GetProperty("incomingReferrers").GetInt32());
    }

    [Theory]
    [InlineData("ЕдТекст", "ЕдТекст", true, false, false)]
    [InlineData("ЕдиницаУчета", "Учетная величина", false, false, false)]
    [InlineData("Мера", "Единица измерения", false, true, false)]
    [InlineData("ЕдиницаУчета", "Единица измерения", false, false, true)]
    [InlineData("Мера", "Единица измерения", false, true, true)]
    public async Task TextUnits_LeaveLegacyDefinitionAvailableAndAppearInInventory(
        string unitKey, string title, bool tagged, bool hasCanonicalField, bool customType)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var fieldType = "\"type\":\"string\"";
        if (customType)
        {
            var primitive = await m.Send(new CreatePrimitiveTypeCommand("Строка единицы", "LegacyUnitText", "string", null,
                JsonDocument.Parse("{}")));
            fieldType = $"\"type\":\"primitive\",\"typeId\":\"{primitive.Id}\"";
        }
        var tag = tagged ? ",\"tags\":[\"nomenclature.unit\"]" : "";
        var canonical = hasCanonicalField
            ? $$""",{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"}""" : "";
        var root = CreateType("SkladItems", null, $$"""
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"{{unitKey}}","title":"{{title}}",{{fieldType}},"required":true{{tag}}}{{canonical}}]}
            """);
        var before = root.Schema.RootElement.GetRawText();
        await types.AddAsync(root);
        await types.SaveChangesAsync();
        var item = DomainObject.Create(root.Id, "Анкер", JsonDocument.Parse($$"""{"{{unitKey}}":"шт."}"""),
            CatalogScope.System, null);
        await records.AddAsync(item);
        await records.SaveChangesAsync();
        // Ссылка из другой карточки семейства остаётся по исходному ID.
        var holder = DomainObject.Create(root.Id, "Ссылка",
            JsonDocument.Parse($$"""{"Материал":{"$ref":"catalog","entryId":"{{item.Id}}"} }"""),
            CatalogScope.System, null);
        await records.AddAsync(holder);
        await records.SaveChangesAsync();

        var projected = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.Contains(unitKey, projected.Reason);
        Assert.Contains("хранит текстовые единицы", projected.Reason);
        Assert.Equal(before, (await types.GetByIdAsync(root.Id))!.Schema.RootElement.GetRawText());
        var inventory = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()),
            entry => entry.Catalog == CoreRecordTypes.NomenclatureCode);
        Assert.Equal(root.Id, inventory.RootId);
        Assert.Equal(projected.Reason, inventory.Reason);
        Assert.Contains(inventory.Units, group => group.Kind == "text" && group.Active == 1);
        Assert.Equal(1, inventory.OutgoingReferences);
    }

    [Fact]
    public async Task LegacyNomenclature_AdoptsArticleAndUnitSubtypeWithoutCreatingParallelFields()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var supplierUnits = DocumentType.Create("Единицы поставщика", "SupplierUnits", DocumentTypeKind.Composite,
            units.Id, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        var root = CreateType("SupplierMaterials", null, $$"""
            {"tags":["role.nomenclature"],"fields":[
              {"key":"Наименование","tags":["identity"]},
              {"key":"КодПоставщика","title":"Артикул поставщика","type":"string","required":true},
              {"key":"ЕдПоставщика","type":"complex","typeId":"{{supplierUnits.Id}}","required":true}]}
            """);
        await types.AddAsync(supplierUnits);
        await types.AddAsync(root);
        await types.SaveChangesAsync();

        Assert.Null((await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature))).Reason);
        var all = await types.GetAllAsync();
        var projected = all.Single(type => type.Id == root.Id);
        var fields = DocumentTypeSchemaReader.EffectiveFields(projected.Id, all.ToDictionary(type => type.Id));
        Assert.DoesNotContain(fields, field => field.Key is "Артикул" or CoreRecordTypes.UnitCode);
        Assert.Equal(supplierUnits.Id, fields.Single(field => field.Key == "ЕдПоставщика").TypeId);
        Assert.Equal("КодПоставщика", CoreDirectories.TaggedKey(projected, all, FunctionalTag.NomenclatureArticle));
        Assert.Equal("ЕдПоставщика", CoreDirectories.TaggedKey(projected, all, FunctionalTag.NomenclatureUnit));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LegacyWorkVariant_DoesNotStopProjectionWhenDependenciesAreCreated(bool hasUnmappedRows, bool unitsAlreadyExist)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        if (unitsAlreadyExist) await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var variant = await m.Send(new CreateDocumentTypeCommand("Старые варианты работ", CoreRecordTypes.WorkVariantCode,
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""
                {"fields":[{"key":"Наименование","title":"Прежнее название","type":"string"}]}
                """), TypeOwner.Core));
        if (hasUnmappedRows)
        {
            var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
            await records.AddAsync(DomainObject.Create(variant.Id, "В лотке", JsonDocument.Parse("""{"Наименование":"В лотке"}"""),
                CatalogScope.System, null));
            await records.SaveChangesAsync();
        }

        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(restoreWarnings: warnings);

        using var read = fixture.Services.CreateScope();
        var all = await read.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var saved = Assert.Single(all, type => type.Code == CoreRecordTypes.WorkVariantCode);
        Assert.Equal(variant.Id, saved.Id);
        Assert.Equal(hasUnmappedRows ? SchemaEditLevel.Open : SchemaEditLevel.Extendable, saved.EditLevel);
        var fields = DocumentTypeSchemaReader.EffectiveFields(saved.Id, all.ToDictionary(type => type.Id));
        Assert.Equal("Прежнее название", fields.Single(field => field.Key == CoreRecordTypes.WorkVariantNameKey).Title);
        if (hasUnmappedRows && !unitsAlreadyExist)
        {
            Assert.DoesNotContain(all, type => type.Code is CoreRecordTypes.UnitCode or CoreRecordTypes.WorkTypeCode);
            Assert.Contains(warnings, warning => warning.Contains("отката") && warning.Contains(CoreRecordTypes.WorkVariantCode));
            return;
        }
        var workType = Assert.Single(all, type => type.Code == CoreRecordTypes.WorkTypeCode);
        Assert.Equal(!hasUnmappedRows, fields.Any(field => field.Key == CoreRecordTypes.WorkVariantWorkTypeKey && field.TypeId == workType.Id));
    }

    [Fact]
    public async Task LegacyNomenclature_DoesNotShadowRequiredFieldsDeclaredBySubtype()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var root = CreateType("LegacyMaterials", null, """
            {"tags":["role.nomenclature"],"fields":[{"key":"Наименование","tags":["identity"]}]}
            """);
        root.SetAbstract(true);
        var subtype = CreateType("LegacyCable", root.Id, $$"""
            {"fields":[{"key":"АртикулПоставщика","type":"string","required":true},
                {"key":"ЕдПоставщика","type":"complex","typeId":"{{units.Id}}","required":true}]}
            """);
        await types.AddAsync(root);
        await types.AddAsync(subtype);
        await types.SaveChangesAsync();
        var originalSchema = root.Schema.RootElement.GetRawText();

        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));

        Assert.Contains("LegacyCable", result.Reason);
        Assert.False(result.NeedsCreation);
        Assert.Equal(originalSchema, (await types.GetByIdAsync(root.Id))!.Schema.RootElement.GetRawText());
    }

    [Fact]
    public async Task LegacyConcreteNomenclature_KeepsInvoiceIntakeOnRequiredArticle()
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var root = CreateType("LegacyInvoiceMaterials", null, """
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","tags":["identity"]},
                {"key":"Артикул","type":"string"},
                {"key":"АртикулПоставщика","type":"string","required":true}]}
            """);
        await types.AddAsync(root);
        await types.SaveChangesAsync();

        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.Contains("АртикулПоставщика", result.Reason);
        using var read = fixture.Services.CreateScope();
        var intake = read.ServiceProvider.GetRequiredService<INomenclatureIntake>();
        var form = Assert.Single(await intake.DescribeAsync(), kind => kind.TypeId == root.Id);
        Assert.Empty(form.Refusals);
        Assert.Contains(form.Fields, field => field.Key == "АртикулПоставщика" && field.Required);
        Assert.DoesNotContain(FunctionalTag.NomenclatureArticle, form.Mapped ?? []);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task LegacyConcreteNomenclature_KeepsOptionalArticleInIntakeKey(bool canonicalRequired)
    {
        using var scope = fixture.Services.CreateScope();
        var m = scope.ServiceProvider.GetRequiredService<IMediator>();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var root = CreateType("LegacyInvoiceMaterials", null, $$"""
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","tags":["identity:1"]},
                {"key":"Артикул","type":"string","required":{{JsonSerializer.Serialize(canonicalRequired)}}},
                {"key":"АртикулПоставщика","type":"string","tags":["identity:2"]}]}
            """);
        await types.AddAsync(root);
        await types.SaveChangesAsync();

        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.Contains("АртикулПоставщика", result.Reason);
        using var read = fixture.Services.CreateScope();
        var intake = read.ServiceProvider.GetRequiredService<INomenclatureIntake>();
        var form = Assert.Single(await intake.DescribeAsync(), kind => kind.TypeId == root.Id);
        Assert.Empty(form.Refusals);
        Assert.Contains(form.Fields, field => field.Key == "АртикулПоставщика" && field.Identity && !field.Required);
        Assert.DoesNotContain(FunctionalTag.NomenclatureArticle, form.Mapped ?? []);
    }

    private static DocumentType CreateType(string code, Guid? parent, string schema) =>
        DocumentType.Create(code, code, DocumentTypeKind.Composite, parent, JsonDocument.Parse(schema),
            "id", TypeVisibility.Shared);
}

public sealed class CoreCatalogProjectionStartupTests
{
    private sealed class IdOnlyCatalogHost : ModuleOnlyHost
    {
        protected override string ModuleCode => "id";
        protected override string DatabaseSuffix => "unf02";
        protected override IReadOnlyList<string> SchemasDroppedBeforeStart => ["public"];
    }

    private sealed class LegacyWorkCatalogHost : ModuleOnlyHost
    {
        protected override string ModuleCode => "work";
        protected override string DatabaseSuffix => "unflegacywork";
        protected override bool UseConnectionPooling => false;
    }

    [Theory]
    [InlineData(CoreRecordTypes.WorkVariantCode, DocumentTypeKind.Document, TypeOwner.Core,
        """{"fields":[{"key":"Наименование","type":"string"}]}""")]
    [InlineData(BHS.CRG.Modules.Work.WorkRecordTypes.LineDetailsCode, DocumentTypeKind.Composite, "work",
        """{"fields":[{"key":"Наименование","type":"string"}]}""")]
    [InlineData(CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite, TypeOwner.Core,
        """{"fields":[{"key":"Код","type":"number"}]}""")]
    [InlineData(CoreRecordTypes.WorkTypeCode, DocumentTypeKind.Composite, TypeOwner.Core,
        """
        {"fields":[{"key":"Шифр","type":"string","tags":["identity"]},
                   {"key":"НужнаЗона","type":"boolean","tags":["work.requiresLocation"]}]}
        """)]
    public async Task RestartWithWork_PreservesIncompatibleLegacyDefinition(string code, DocumentTypeKind kind,
        string module, string schema)
    {
        var lineCode = BHS.CRG.Modules.Work.WorkRecordTypes.LineDetailsCode;
        using var legacySchema = JsonDocument.Parse(schema);
        Guid legacyId;
        await using (var first = new LegacyWorkCatalogHost())
        {
            await first.InitializeAsync();
            await first.ResetDatabaseAsync();
            using var seed = first.Services.CreateScope();
            var m = seed.ServiceProvider.GetRequiredService<IMediator>();
            var legacy = await m.Send(new CreateDocumentTypeCommand("Старый тип", code, kind, null,
                legacySchema, module));
            legacyId = legacy.Id;
        }

        await using var restart = new LegacyWorkCatalogHost();
        using var restarted = restart.Services.CreateScope();
        Assert.Equal("work", Assert.Single(restarted.ServiceProvider.GetRequiredService<ModuleRegistry>().Enabled).Code);
        var all = await restarted.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        Assert.DoesNotContain(all, type => type.Code == CoreRecordTypes.UnitCode);
        var saved = Assert.Single(all, type => type.Code == code);
        Assert.Equal(legacyId, saved.Id);
        Assert.Equal(kind, saved.Kind);
        Assert.Equal(TypeStorage.SharedObject, saved.Storage);
        Assert.Equal(SchemaEditLevel.Open, saved.EditLevel);
        Assert.True(JsonElement.DeepEquals(legacySchema.RootElement, saved.Schema.RootElement));
        var moduleTypes = restarted.ServiceProvider.GetRequiredService<BHS.CRG.Modules.Ports.IModuleTypes>();
        Assert.Null(await moduleTypes.FindAsync(lineCode));
    }

    [Fact]
    public async Task FreshInstallation_ProjectsCoreCatalogsBeforeDependents()
    {
        await using var host = new IdOnlyCatalogHost();
        using var scope = host.Services.CreateScope();
        Assert.True(host.SchemaDroppedBeforeStart);
        Assert.Equal("id", Assert.Single(scope.ServiceProvider.GetRequiredService<ModuleRegistry>().Enabled).Code);
        var all = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var units = Assert.Single(all, type => type.Code == CoreRecordTypes.UnitCode);
        var work = Assert.Single(all, type => type.Code == CoreRecordTypes.WorkTypeCode);
        var variant = Assert.Single(all, type => type.Code == CoreRecordTypes.WorkVariantCode);
        var nomenclature = Assert.IsType<DocumentType>(RoleResolution.Role(FunctionalTag.RoleNomenclature, all).Root);
        Assert.All(new[] { units, work, variant, nomenclature }, type => Assert.Equal(TypeOwner.Core, type.Module));
        var byId = all.ToDictionary(type => type.Id);
        Assert.All(new[] { work, nomenclature }, type => Assert.Contains(
            DocumentTypeSchemaReader.EffectiveFields(type.Id, byId),
            field => field.ReferenceOnly && field.TypeId == units.Id));
        Assert.Contains(DocumentTypeSchemaReader.EffectiveFields(variant.Id, byId), field => field.TypeId == work.Id);
        Assert.All(new[] { units, work, nomenclature }, type => Assert.Contains(
            DocumentTypeSchemaReader.EffectiveFields(type.Id, byId),
            field => field.Key == CoreRecordTypes.OnecKey && field.Locked));
    }
}
