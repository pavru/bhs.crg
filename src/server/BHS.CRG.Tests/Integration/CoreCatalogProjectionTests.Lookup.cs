using System.Text;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class CoreCatalogProjectionTests
{
    [Fact]
    public async Task LegacyNomenclature_KeepsSavedCsvMatchingByCompoundIdentity()
    {
        using var seed = fixture.Services.CreateScope();
        var m = seed.ServiceProvider.GetRequiredService<IMediator>();
        var dataSets = seed.ServiceProvider.GetRequiredService<IDataSetService>();
        var objects = seed.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var material = await m.Send(new CreateDocumentTypeCommand("Номенклатура", "CsvMaterials",
            DocumentTypeKind.Composite, null, JsonDocument.Parse("""
                {"tags":["role.nomenclature"],"fields":[
                    {"key":"Изделие","type":"string","tags":["identity:1"]},
                    {"key":"Марка","type":"string","tags":["identity:2"]}]}
                """)));
        await objects.AddAsync(DomainObject.Create(material.Id, "Кабель",
            JsonDocument.Parse("""{"Изделие":"Кабель","Марка":"ВВГ"}"""), CatalogScope.System, null));
        await objects.SaveChangesAsync();
        var row = await m.Send(new CreateDocumentTypeCommand("Строка", "CsvMaterialRow",
            DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                {"fields":[{"key":"Материал","type":"complex","typeId":"{{material.Id}}"}]}
                """)));
        var act = await m.Send(new CreateDocumentTypeCommand("Таблица материалов", "CsvMaterialAct",
            DocumentTypeKind.Document, null, JsonDocument.Parse($$"""
                {"fields":[{"key":"Строки","type":"array","typeId":"{{row.Id}}"}]}
                """)));
        var construction = await m.Send(new CreateConstructionCommand("Объект", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var actDoc = await m.Send(new AddDocumentToSetCommand(set.Id, act.Id));
        var file = await dataSets.UploadFileAsync(new UploadFileInput(Encoding.UTF8.GetBytes("A,B\nКабель,ВВГ\n"),
            "materials.csv", "text/csv", "test", "System", null), default);
        var candidate = Assert.Single(await dataSets.DetectSourceCandidatesAsync(file.Id, TestAccess.All, default));
        var source = await dataSets.CreateSourceAsync(file.Id,
            new CreateSourceInput("Материал", candidate.SheetOrPath, null), TestAccess.All, default);
        await dataSets.CreateBindingAsync(new CreateBindingInput(actDoc.Id, source.Id, "Строки", new()
        {
            ["Материал"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Изделие":"A","Марка":"B"},"typeId":"{{material.Id}}"}"""
        }), default);

        await AssertCsvMatch();
        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.Contains("действующий ключ поиска номенклатуры", result.Reason);
        await AssertCsvMatch();

        async Task AssertCsvMatch()
        {
            using var read = fixture.Services.CreateScope();
            var builder = read.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
            var query = read.ServiceProvider.GetRequiredService<IMediator>();
            var instance = DocumentView.From((await query.Send(new GetDocumentInstanceQuery(actDoc.Id)))!);
            var output = await builder.BuildAsync(instance, TestAccess.All, await builder.LoadSchemasAsync(default), default);
            var rows = Assert.IsType<JsonElement>(output.Context.Data["Строки"]);
            var value = Assert.Single(rows.EnumerateArray()).GetProperty("Материал");
            Assert.Equal("Кабель", value.GetProperty("Изделие").GetString());
            Assert.Equal("ВВГ", value.GetProperty("Марка").GetString());
            Assert.DoesNotContain(output.Resolution, warning => warning.Message.Contains("не найдено в каталоге"));
        }
    }

    [Fact]
    public async Task LegacyNomenclature_KeepsInvoiceChoicesFromIndependentSupplierUnitCatalog()
    {
        using var seed = fixture.Services.CreateScope();
        var m = seed.ServiceProvider.GetRequiredService<IMediator>();
        var types = seed.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = seed.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit));
        var units = CreateType("IndependentSupplierUnits", null, """
            {"fields":[{"key":"Наименование","type":"string","tags":["identity"]}]}
            """);
        var materials = CreateType("IndependentSupplierMaterials", null, $$"""
            {"tags":["role.nomenclature"],"fields":[
                {"key":"Наименование","type":"string","tags":["identity"]},
                {"key":"ЕдПоставщика","type":"complex","typeId":"{{units.Id}}","required":true}]}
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
        await records.SaveChangesAsync();

        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.Contains("ЕдПоставщика", result.Reason);
        using var read = fixture.Services.CreateScope();
        var intake = read.ServiceProvider.GetRequiredService<INomenclatureIntake>();
        var form = Assert.Single(await intake.DescribeAsync(), kind => kind.TypeId == materials.Id);
        Assert.Empty(form.Refusals);
        var unit = Assert.Single(form.Fields, field => field.Key == "ЕдПоставщика");
        Assert.True(unit.Required);
        Assert.Equal([new IntakeOption(kilogram.Id, "кг"), new IntakeOption(piece.Id, "шт")],
            unit.Options.OrderBy(option => option.Name));
        Assert.DoesNotContain(FunctionalTag.NomenclatureUnit, form.Mapped ?? []);
    }
}
