using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HistorySuggestion_KeepsOriginalUuidWhileResolvingAnotherName(bool parentInHistory, bool nameInHistory)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await CreateCatalogAsync("Справочник производителей");
        var child = await CreateCatalogAsync("Производители оборудования", makers);
        var sibling = await CreateCatalogAsync("Производители крепежа", makers);
        var suppliers = await CreateCatalogAsync("Поставщики");
        var supplier = await m.Send(new CreateCommonDataEntryCommand("Север", suppliers, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, Schema(makers));
        var childMaterial = await m.Send(new CreateDocumentTypeCommand("Материал оборудования", "HistoryCombinationMaterial",
            DocumentTypeKind.Composite, null, J(Schema(child))));
        var childAct = await m.Send(new CreateDocumentTypeCommand("Акт оборудования", "HistoryCombinationAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Материалы','type':'array','typeId':'{{childMaterial.Id}}'}]}""")));
        var retired = Guid.NewGuid().ToString();
        var article = Guid.NewGuid().ToString();
        var previous = await ReadRowAsync(parentInHistory ? seed.ActTypeId : childAct.Id, "Кабель синий", nameInHistory, article);
        var current = await ReadRowAsync(parentInHistory ? childAct.Id : seed.ActTypeId, "Кабель синий гибкий", !nameInHistory, "");
        Assert.Equal(parentInHistory ? seed.MaterialTypeId : childMaterial.Id, previous.MaterialTypeId);
        Assert.Equal(parentInHistory ? childMaterial.Id : seed.MaterialTypeId, current.MaterialTypeId);
        Assert.Equal($"кабель синий | {retired} | {(nameInHistory ? "север" : supplier.Id.ToString())} | {article}", previous.Key);
        Assert.Equal($"кабель синий гибкий | {retired} | {(nameInHistory ? supplier.Id.ToString() : "север")} | ", current.Key);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], certificate.Id));
        await AssertMatchAsync();
        await m.Send(new CreateCommonDataEntryCommand("Завод крепежа", sibling, J("{}"), CatalogScope.System, null, Aliases: [retired]));
        await AssertMatchAsync();
        var supplierBranch = await CreateCatalogAsync("Филиалы поставщиков", suppliers);
        await m.Send(new CreateCommonDataEntryCommand("Север", supplierBranch, J("{}"), CatalogScope.System, null));
        Assert.Empty(await SuggestAsync());

        async Task<Guid> CreateCatalogAsync(string name, Guid? parent = null) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, parent, J("{'fields':[]}")))).Id;

        string Schema(Guid maker) => $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},
              {'key':'Поставщик','type':'complex','typeId':'{{suppliers}}','tags':['identity:3']},
              {'key':'Артикул','type':'string','tags':['identity:4','nomenclature.article']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;

        async Task<QualityMaterialRow> ReadRowAsync(Guid documentType, string label, bool supplierAsName, string sku)
        {
            var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, documentType));
            var supplierColumn = supplierAsName ? "S" : $$"""@@ref:{"strategy":"Name","column":"S","typeId":"{{suppliers}}"}""";
            await BindAsync(scope, document.Id, "Материалы", $"N,M,S,A\n{label},{retired},Север,{sku}\n", new()
            {
                ["Наименование"] = "N", ["Производитель"] = "M", ["Поставщик"] = supplierColumn, ["Артикул"] = "A",
            });
            return Assert.Single(await ReadQualityMaterialsAsync(scope, document.Id));
        }

        async Task AssertMatchAsync()
        {
            var result = Assert.Single(await SuggestAsync());
            Assert.Equal(certificate.Id, result.QualityDocumentId);
            Assert.Equal(0.67, result.Score);
        }

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync() => m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }])).AsTask();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_StoredCoverageIgnoresAnUnrelatedName(bool conflictingNumber)
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "HistoryStoredMaker",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var maker = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null));
        await m.Send(new CreateCommonDataEntryCommand("Восток", makers.Id, J("{}"), CatalogScope.System, null));
        var schema = CatalogMaterialSchema(makers.Id, includeArticle: true);
        if (conflictingNumber) schema = schema.Replace("Артикул", "Номер", StringComparison.Ordinal)
            .Replace(",'nomenclature.article'", "", StringComparison.Ordinal);
        var seed = await SeedAsync(scope, schema);
        var local = await AddCertAsync(scope, seed.CertTypeId, "Паспорт комплекта");
        var system = await AddCertAsync(scope, seed.CertTypeId, "Общий паспорт");
        var unrelated = await AddCertAsync(scope, seed.CertTypeId, "Другой паспорт");
        var article = conflictingNumber ? Guid.NewGuid().ToString() : "";
        if (!conflictingNumber)
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new($"кабель ввг | {maker.Id} | {Guid.NewGuid()}", "Кабель ВВГ", seed.MaterialTypeId)], local.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new($"кабель внг | {maker.Id} | {article}", "Кабель ВНГ", seed.MaterialTypeId)], system.Id));
        var cable = new SuggestMaterial($"кабель | {maker.Id} | {article}", "Кабель") { MaterialTypeId = seed.MaterialTypeId };
        var before = await SuggestAsync([cable]);
        Assert.Equal(0, probe.CatalogNameReads);

        var extraKey = conflictingNumber ? $"кабель старый | север | {Guid.NewGuid()}" : "кабель гибкий | восток | ";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(extraKey, "Другой кабель", seed.MaterialTypeId)], unrelated.Id));
        var after = await SuggestAsync([cable, new(IdentityKey.From(["муфта", null, null]), "Муфта")]);
        if (conflictingNumber) Assert.Equal(0, probe.CatalogNameReads);
        Assert.Equal(conflictingNumber ? system.Id : local.Id, after.QualityDocumentId);
        Assert.Equal(before, after);
        Assert.Equal(1, after.Score);

        async Task<LinkSuggestion> SuggestAsync(SuggestMaterial[] materials)
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            return Assert.Single(await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId, materials)));
        }
    }
}
