using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Modules.Ports;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class CoreCatalogInventoryTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Url = "/api/document-types/core-catalog-inventory";
    private readonly WorkTypeSeed seed = new(fixture);

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task InventoryRequiresCatalogReadAndFiltersTheIncomingSummary()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единица измерения");
        var unit = await seed.RecordAsync(units.Id, "шт");
        var refFields = $$"""
            {"fields":[{"key":"Ед","type":"complex","typeId":"{{units.Id}}"},
                {"key":"ЕдУпаковки","type":"complex","typeId":"{{units.Id}}"}]}
            """;
        var holder = await seed.TypeAsync("InventoryHolder", "Потребитель единиц", refFields);
        var subtype = await seed.TypeAsync("InventoryUnitWithReference", "Подтип единицы", refFields, units.Id);
        await seed.RecordAsync(holder.Id, "Две ссылки",
            JsonSerializer.Serialize(new { Ед = WorkTypeSeed.Ref(unit), ЕдУпаковки = WorkTypeSeed.Ref(unit) }));
        await seed.RecordAsync(subtype.Id, "Внутренняя ссылка",
            JsonSerializer.Serialize(new { Ед = WorkTypeSeed.Ref(unit) }));

        using var schemaEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        Assert.Equal(HttpStatusCode.Forbidden, (await schemaEditor.GetAsync(Url)).StatusCode);

        using var catalogEditor = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        var summary = await catalogEditor.GetFromJsonAsync<CoreCatalogInventory[]>(Url);
        Assert.NotEmpty(summary!);
        Assert.All(summary!, item => Assert.Null(item.IncomingReferrers));

        using var documentReader = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead, "id.document.read");
        var detailed = await documentReader.GetFromJsonAsync<CoreCatalogInventory[]>(Url);
        var inventory = Assert.Single(detailed!, item => item.RootId == units.Id);
        Assert.Equal(1, inventory.IncomingReferrers);
        Assert.Equal(1, inventory.OutgoingReferences);
    }

    [Theory]
    [InlineData("\"title\":42")]
    [InlineData("\"title\":\"Старая подпись\",\"moduleTitle\":42")]
    public async Task UnitInventory_ReadsNumericLabelWithoutChangingSchema(string labels)
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        var schema = $$"""{"fields":[{"key":"Наименование","type":"string",{{labels}}}]}""";
        using var response = await editor.PostAsJsonAsync("/api/document-types", new
        {
            name = "Единицы со старой схемой", code = CoreRecordTypes.UnitCode, kind = "Composite", schema, module = TypeOwner.Core,
        });
        response.EnsureSuccessStatusCode();
        var id = (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        var summary = await editor.GetFromJsonAsync<CoreCatalogInventory[]>(Url);
        Assert.Null(Assert.Single(summary!, item => item.RootId == id).Reason);
        using var scope = fixture.Services.CreateScope();
        var stored = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(id);
        using var expected = JsonDocument.Parse(schema);
        Assert.True(JsonElement.DeepEquals(expected.RootElement, stored!.Schema.RootElement));
    }

    [Fact]
    public async Task UnitInventory_ExcludesNomenclatureBeforeAndAfterACompatibleRootAppears()
    {
        var code = CoreRecordTypes.UnitCode;
        var materials = await seed.TypeAsync("LegacyMaterials", "Номенклатура", """{"tags":["role.nomenclature"]}""");
        var incompatible = await seed.TypeAsync(code, "Подтип номенклатуры", parentId: materials.Id);
        await seed.RecordAsync(incompatible.Id, "Карточка номенклатуры");
        using var scope = fixture.Services.CreateScope();
        var port = scope.ServiceProvider.GetRequiredService<IModuleUnits>();
        Assert.Null(await port.SearchAsync(null, 20));
        var refused = await UnitsAsync();
        Assert.Null(refused.RootId);
        Assert.Contains("не подходит", refused.Reason);

        var root = await seed.TypeAsync(code.ToLowerInvariant(), "Единицы измерения");
        await seed.SendAsync(new UpdateDocumentTypeCommand(materials.Id, materials.Name, materials.Code, root.Id));
        var unit = await seed.RecordAsync(root.Id, "шт");
        Assert.Equal(unit.Id, Assert.Single((await port.SearchAsync(null, 20))!.Items).Id);
        var inventory = await UnitsAsync();
        Assert.Equal(root.Id, inventory.RootId);
        Assert.Equal(root.Id, Assert.Single(inventory.Types).Id);

        async Task<CoreCatalogInventory> UnitsAsync() =>
            Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()), item => item.Catalog == code);
    }

    [Fact]
    public async Task WorkInventory_UsesTypedUnitWhenProjectionStopsBeforeFieldMatching()
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы измерения");
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Код","type":"string"},{"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"Ед","type":"complex","typeId":"{{units.Id}}"}]}
            """);
        var subtype = await seed.TypeAsync("CableWork", "Кабельные работы",
            """{"fields":[{"key":"Расширение","type":"string"}]}""", parentId: work.Id);
        var metre = await seed.RecordAsync(units.Id, "м");
        await seed.RecordAsync(work.Id, "Прокладка кабеля",
            JsonSerializer.Serialize(new { Код = "01", Наименование = "Прокладка кабеля", Ед = WorkTypeSeed.Ref(metre) }));
        var archived = await seed.RecordAsync(subtype.Id, "Кабель в коробе",
            JsonSerializer.Serialize(new { Код = "02", Наименование = "Кабель в коробе", Ед = WorkTypeSeed.Ref(metre) }));
        await seed.ArchiveAsync(archived.Id);

        var inventory = Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()), item => item.RootId == work.Id);
        Assert.Contains("один компонент", inventory.Reason);
        var projection = await seed.SendAsync(new ProjectCoreCatalogCommand(CoreRecordTypes.TargetWorkType));
        Assert.Equal(new CoreCatalogProjectionResult(false, inventory.Reason), projection);
        Assert.Equal(new CoreCatalogUnitValue("reference", 1, 1), Assert.Single(inventory.Units));
        Assert.Equal(2, inventory.OutgoingReferences);
        var child = Assert.Single(inventory.Types, item => item.Id == subtype.Id);
        Assert.Equal(("Расширение", 0, 1), (Assert.Single(child.ExtensionFields), child.Active, child.Archived));

        using var scope = fixture.Services.CreateScope();
        var repository = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var unchanged = await repository.GetByIdAsync(work.Id);
        Assert.True(JsonElement.DeepEquals(work.Schema.RootElement, unchanged!.Schema.RootElement));
        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead);
        var result = await http.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice");
        var row = Assert.Single(result.EnumerateArray());
        Assert.Equal("Ед", row.GetProperty("workTypeFields").GetProperty("unit").GetString());
        Assert.Equal(metre.Id, row.GetProperty("data").GetProperty("Ед").GetProperty("entryId").GetGuid());
    }

    [Theory]
    [InlineData(TypeOwner.Core, "Производители", "Производитель")]
    [InlineData(TypeOwner.Core, "Производители единиц оборудования", "Производитель единицы оборудования")]
    [InlineData("id", "Производители", "Производитель")]
    public async Task NomenclatureInventory_DistinguishesUnitFromRequiredManufacturer(
        string manufacturerOwner, string catalogTitle, string fieldTitle)
    {
        var units = await seed.TypeAsync(CoreRecordTypes.UnitCode, "Единицы измерения");
        using var scope = fixture.Services.CreateScope();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var manufacturers = DocumentType.Create(catalogTitle, "Manufacturers", DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[]}"""), manufacturerOwner, TypeVisibility.Shared);
        await types.AddAsync(manufacturers);
        await types.SaveChangesAsync();
        var materials = await seed.TypeAsync("MaterialsWithManufacturer", "Номенклатура материалов", $$"""
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"},
                {"key":"Производитель","title":"{{fieldTitle}}","type":"complex","typeId":"{{manufacturers.Id}}","required":true}]}
            """);
        var unit = await seed.RecordAsync(units.Id, "шт");
        var plant = await seed.RecordAsync(manufacturers.Id, "Завод");
        await seed.RecordAsync(materials.Id, "Кабель", JsonSerializer.Serialize(new
        {
            Наименование = "Кабель", ЕдиницаИзмерения = WorkTypeSeed.Ref(unit), Производитель = WorkTypeSeed.Ref(plant),
        }));
        await seed.RecordAsync(materials.Id, "Муфта",
            JsonSerializer.Serialize(new { Наименование = "Муфта", Производитель = WorkTypeSeed.Ref(plant) }));

        var preview = Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()), item => item.RootId == materials.Id);
        Assert.Equal([new CoreCatalogUnitValue("empty", 1, 0), new CoreCatalogUnitValue("reference", 1, 0)],
            preview.Units.OrderBy(group => group.Kind));
        if (manufacturerOwner == TypeOwner.Core) Assert.Null(preview.Reason);
        else Assert.Contains("принадлежит модулю", preview.Reason);
    }

    [Fact]
    public async Task NomenclatureInventory_PrefersTheRoleAndReportsAmbiguousBearers()
    {
        await seed.TypeAsync(CoreRecordTypes.NomenclatureCode, "Одноимённый справочник");
        var designated = await seed.TypeAsync("LegacyMaterials", "Номенклатура заказчика",
            """{"tags":["role.nomenclature"],"fields":[]}""");
        Assert.Equal(designated.Id, (await NomenclatureAsync()).RootId);

        await seed.TypeAsync("OtherMaterials", "Другой носитель роли", """{"tags":["role.nomenclature"],"fields":[]}""");
        var ambiguous = await NomenclatureAsync();
        Assert.Null(ambiguous.RootId);
        Assert.Contains("не определяет один справочник", ambiguous.Reason);

        async Task<CoreCatalogInventory> NomenclatureAsync() =>
            Assert.Single(await seed.SendAsync(new CoreCatalogInventoryQuery()), item => item.Catalog == CoreRecordTypes.NomenclatureCode);
    }

    [Fact]
    public async Task WorkInventory_DefersNewUnitFieldUntilTheRootIsUnambiguous()
    {
        var code = CoreRecordTypes.UnitCode;
        await seed.TypeAsync(code.ToLowerInvariant(), "Ранние единицы");
        await seed.TypeAsync(code.ToUpperInvariant(), "Другие единицы");
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Виды работ");

        var ambiguous = await seed.SendAsync(new CoreCatalogInventoryQuery());
        Assert.Contains("однозначного корня", Assert.Single(ambiguous, item => item.RootId == work.Id).Reason);
        Assert.Null(Assert.Single(ambiguous, item => item.Catalog == code).RootId);

        var exact = await seed.TypeAsync(code, "Точные единицы");
        var resolved = await seed.SendAsync(new CoreCatalogInventoryQuery());
        Assert.Equal(exact.Id, Assert.Single(resolved, item => item.Catalog == code).RootId);
        Assert.Null(Assert.Single(resolved, item => item.RootId == work.Id).Reason);
    }
}
