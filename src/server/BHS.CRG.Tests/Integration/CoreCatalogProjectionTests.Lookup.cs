using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogProjectionTests
{
    [Theory]
    [InlineData(false, "Изделие", "Марка", "Кабель", "ВВГ")]
    [InlineData(true, "Сокращение", "Классификатор", "шт", "ОКЕИ")]
    public async Task LegacyCatalog_KeepsSavedCsvMatchingByCompoundIdentity(bool isUnit, string firstKey,
        string secondKey, string firstValue, string secondValue)
    {
        using var seed = fixture.Services.CreateScope();
        var m = seed.ServiceProvider.GetRequiredService<IMediator>();
        var dataSets = seed.ServiceProvider.GetRequiredService<IDataSetService>();
        var objects = seed.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var catalogSpec = isUnit ? CoreRecordTypes.Unit : CoreRecordTypes.Nomenclature;
        if (!isUnit) await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var tags = isUnit ? "[]" : """["role.nomenclature"]""";
        var catalog = await m.Send(new CreateDocumentTypeCommand(catalogSpec.Name, catalogSpec.Code,
            DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                {"tags":{{tags}},"fields":[
                    {"key":"{{firstKey}}","type":"string","tags":["identity:1"]},
                    {"key":"{{secondKey}}","type":"string","tags":["identity:2"]}]}
                """)));
        var record = JsonSerializer.SerializeToDocument(new Dictionary<string, string>
        {
            [firstKey] = firstValue, [secondKey] = secondValue,
        });
        await objects.AddAsync(DomainObject.Create(catalog.Id, firstValue, record, CatalogScope.System, null));
        await objects.SaveChangesAsync();
        var row = await m.Send(new CreateDocumentTypeCommand("Строка", "CsvMaterialRow",
            DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                {"fields":[{"key":"Значение","type":"complex","typeId":"{{catalog.Id}}"}]}
                """)));
        var act = await m.Send(new CreateDocumentTypeCommand("Таблица материалов", "CsvMaterialAct",
            DocumentTypeKind.Document, null, JsonDocument.Parse($$"""
                {"fields":[{"key":"Строки","type":"array","typeId":"{{row.Id}}"}]}
                """)));
        var construction = await m.Send(new CreateConstructionCommand("Объект", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var actDoc = await m.Send(new AddDocumentToSetCommand(set.Id, act.Id));
        var file = await dataSets.UploadFileAsync(new UploadFileInput(Encoding.UTF8.GetBytes($"A,B\n{firstValue},{secondValue}\n"),
            "materials.csv", "text/csv", "test", "System", null), default);
        var candidate = Assert.Single(await dataSets.DetectSourceCandidatesAsync(file.Id, TestAccess.All, default));
        var source = await dataSets.CreateSourceAsync(file.Id,
            new CreateSourceInput("Материал", candidate.SheetOrPath, null), TestAccess.All, default);
        await dataSets.CreateBindingAsync(new CreateBindingInput(actDoc.Id, source.Id, "Строки", new()
        {
            ["Значение"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"{{firstKey}}":"A","{{secondKey}}":"B"},"typeId":"{{catalog.Id}}"}"""
        }), default);

        await AssertCsvMatch();
        var result = await m.Send(new ProjectCoreCatalogCommand(catalogSpec));
        Assert.Contains("действующий ключ поиска", result.Reason);
        await AssertCsvMatch();

        async Task AssertCsvMatch()
        {
            using var read = fixture.Services.CreateScope();
            var builder = read.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
            var query = read.ServiceProvider.GetRequiredService<IMediator>();
            var instance = DocumentView.From((await query.Send(new GetDocumentInstanceQuery(actDoc.Id)))!);
            var output = await builder.BuildAsync(instance, TestAccess.All, await builder.LoadSchemasAsync(default), default);
            var rows = Assert.IsType<JsonElement>(output.Context.Data["Строки"]);
            var value = Assert.Single(rows.EnumerateArray()).GetProperty("Значение");
            Assert.Equal(firstValue, value.GetProperty(firstKey).GetString());
            Assert.Equal(secondValue, value.GetProperty(secondKey).GetString());
            Assert.DoesNotContain(output.Resolution, warning => warning.Message.Contains("не найдено в каталоге"));
        }
    }

    [Theory]
    [InlineData("ЕдПоставщика", "IndependentSupplierUnits", "ЕдПоставщика", true, false)]
    [InlineData("Uom", "SupplierUom", "Uom", true, false)]
    [InlineData("Uom", "SupplierUom", "Uom", true, true)]
    [InlineData("Ref01", "SupplierValues", "в короткой форме уже есть поля выбора", false, false)]
    [InlineData("Ref01", "SupplierValues", "в короткой форме уже есть поля выбора", false, true)]
    public async Task LegacyNomenclature_KeepsInvoiceChoicesFromIndependentSupplierUnitCatalog(
        string unitKey, string unitTypeCode, string reason, bool recognized, bool hasCanonicalUnit)
    {
        using var seed = fixture.Services.CreateScope();
        var m = seed.ServiceProvider.GetRequiredService<IMediator>();
        var types = seed.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = seed.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var coreUnits = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var units = DocumentType.Create(unitTypeCode, unitTypeCode, DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[{"key":"Наименование","type":"string","tags":["identity"]}]}"""),
            TypeOwner.Core, TypeVisibility.Shared);
        var canonicalUnit = hasCanonicalUnit
            ? $$""",{"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{coreUnits.Id}}"}""" : "";
        var materials = CreateType("IndependentSupplierMaterials", null, $$"""
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"{{unitKey}}","type":"complex","typeId":"{{units.Id}}","required":true}{{canonicalUnit}}]}
            """);
        await types.AddAsync(units);
        await types.AddAsync(materials);
        await types.SaveChangesAsync();
        var piece = DomainObject.Create(units.Id, "шт", JsonDocument.Parse("""{"Наименование":"шт"}"""),
            CatalogScope.System, null);
        var kilogram = DomainObject.Create(units.Id, "кг", JsonDocument.Parse("""{"Наименование":"кг"}"""),
            CatalogScope.System, null);
        await records.AddAsync(piece);
        await records.AddAsync(kilogram);
        await records.AddAsync(DomainObject.Create(materials.Id, "Кабель", JsonDocument.Parse($$"""
            {"Наименование":"Кабель","{{unitKey}}":{"$ref":"catalog","entryId":"{{piece.Id}}" } }
            """), CatalogScope.System, null));
        await records.AddAsync(DomainObject.Create(materials.Id, "Старый кабель", JsonDocument.Parse("""
            {"Наименование":"Старый кабель"}
            """), CatalogScope.System, null));
        await records.SaveChangesAsync();

        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.Contains(reason, result.Reason);
        using var read = fixture.Services.CreateScope();
        var intake = read.ServiceProvider.GetRequiredService<INomenclatureIntake>();
        var form = Assert.Single(await intake.DescribeAsync(), kind => kind.TypeId == materials.Id);
        Assert.Empty(form.Refusals);
        var unit = Assert.Single(form.Fields, field => field.Key == unitKey);
        Assert.True(unit.Required);
        Assert.Equal([new IntakeOption(kilogram.Id, "кг"), new IntakeOption(piece.Id, "шт")],
            unit.Options.OrderBy(option => option.Name));
        Assert.DoesNotContain(FunctionalTag.NomenclatureUnit, form.Mapped ?? []);

        using var http = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        var inventory = (await http.GetFromJsonAsync<CoreCatalogInventory[]>("/api/document-types/core-catalog-inventory"))!;
        var nomenclature = Assert.Single(inventory, catalog => catalog.RootId == materials.Id);
        Assert.Contains(reason, nomenclature.Reason);
        CoreCatalogUnitValue[] expected = recognized ? [new("empty", 1, 0), new("reference", 1, 0)]
            : hasCanonicalUnit ? [new("empty", 2, 0)] : [new("unknown", 2, 0)];
        Assert.Equal(expected,
            nomenclature.Units.OrderBy(group => group.Kind));
    }

    [Fact]
    public async Task WorkInventory_UsesTypedUnitWhenProjectionStopsBeforeFieldMatching()
    {
        var seed = new WorkTypeSeed(fixture);
        var units = (await seed.SendAsync(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var work = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode, "Старый классификатор", $$"""
            {"fields":[{"key":"Код","type":"string"},{"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"Ед","type":"complex","typeId":"{{units.Id}}"}]}
            """);
        var metre = await seed.RecordAsync(units.Id, "м");
        await seed.RecordAsync(work.Id, "Прокладка кабеля", $$"""
            {"Код":"01","Наименование":"Прокладка кабеля","Ед":{"$ref":"catalog","entryId":"{{metre.Id}}" } }
            """);
        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        var inventory = (await http.GetFromJsonAsync<CoreCatalogInventory[]>("/api/document-types/core-catalog-inventory"))!;
        var item = Assert.Single(inventory, catalog => catalog.RootId == work.Id);
        Assert.Contains("один компонент", item.Reason);
        Assert.Equal(new CoreCatalogUnitValue("reference", 1, 0), Assert.Single(item.Units));
        var choices = await http.GetFromJsonAsync<JsonElement>("/api/work-types?purpose=choice");
        var row = Assert.Single(choices.EnumerateArray());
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
        using var seed = fixture.Services.CreateScope();
        var m = seed.ServiceProvider.GetRequiredService<IMediator>();
        var types = seed.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = seed.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var manufacturers = DocumentType.Create(catalogTitle, "Manufacturers", DocumentTypeKind.Composite, null,
            JsonDocument.Parse("""{"fields":[]}"""), manufacturerOwner, TypeVisibility.Shared);
        var materials = CreateType("MaterialsWithManufacturer", null, $$"""
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"ЕдиницаИзмерения","type":"complex","typeId":"{{units.Id}}"},
                {"key":"Производитель","title":"{{fieldTitle}}","type":"complex","typeId":"{{manufacturers.Id}}","required":true}]}
            """);
        await types.AddAsync(manufacturers);
        await types.AddAsync(materials);
        await types.SaveChangesAsync();
        var unit = DomainObject.Create(units.Id, "шт", JsonDocument.Parse("""{"Наименование":"шт"}"""), CatalogScope.System, null);
        var plant = DomainObject.Create(manufacturers.Id, "Завод", JsonDocument.Parse("{}"), CatalogScope.System, null);
        await records.AddAsync(unit);
        await records.AddAsync(plant);
        await records.AddAsync(DomainObject.Create(materials.Id, "Кабель", JsonDocument.Parse($$"""
            {"Наименование":"Кабель","ЕдиницаИзмерения":{"$ref":"catalog","entryId":"{{unit.Id}}"},
                "Производитель":{"$ref":"catalog","entryId":"{{plant.Id}}" } }
            """), CatalogScope.System, null));
        await records.AddAsync(DomainObject.Create(materials.Id, "Муфта", JsonDocument.Parse($$"""
            {"Наименование":"Муфта","Производитель":{"$ref":"catalog","entryId":"{{plant.Id}}" } }
            """), CatalogScope.System, null));
        await records.SaveChangesAsync();

        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, CorePermissions.CatalogRead);
        var inventory = (await http.GetFromJsonAsync<CoreCatalogInventory[]>("/api/document-types/core-catalog-inventory"))!;
        var nomenclature = Assert.Single(inventory, catalog => catalog.RootId == materials.Id);
        Assert.Equal([new CoreCatalogUnitValue("empty", 1, 0), new CoreCatalogUnitValue("reference", 1, 0)],
            nomenclature.Units.OrderBy(group => group.Kind));
        var projection = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        if (manufacturerOwner == TypeOwner.Core)
        {
            Assert.Null(nomenclature.Reason);
            Assert.Null(projection.Reason);
        }
        else
        {
            Assert.Contains("принадлежит модулю", nomenclature.Reason);
            Assert.Equal(nomenclature.Reason, projection.Reason);
        }
    }
}
