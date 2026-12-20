using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Application.QualityDocs.SuggestLinksFromHistoryHandler;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task HistorySuggestion_UsesTheActualManufacturerTypeToSeparateUnitsAndProductText()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makersA = await m.Send(new CreateDocumentTypeCommand("Производители A", "HistoryShapeMakerA",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var makersB = await m.Send(new CreateDocumentTypeCommand("Производители B", "HistoryShapeMakerB",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var branchB = await m.Send(new CreateDocumentTypeCommand("Филиалы B", "HistoryShapeMakerBBranch",
            DocumentTypeKind.Composite, makersB.Id, J("{'fields':[]}")));
        var makerA = await m.Send(new CreateCommonDataEntryCommand("Завод A", makersA.Id, J("{}"), CatalogScope.System, null));
        var makerB = await m.Send(new CreateCommonDataEntryCommand("Завод B", branchB.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(makersB.Id, "Форма изделия")));
        await m.Send(new CreateDocumentTypeCommand("Материал с единицей", "HistoryShapeMaterialA",
            DocumentTypeKind.Composite, null, MaterialSchema(makersA.Id, "Единица измерения")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-АССОРТИМЕНТ");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 изделие | круглая муфта | {makerB.Id}"), new(IdentityKey.From(["x21 изделие", null, makerB.Id.ToString()])),
             new($"x22 изделие | метр погонный | {makerA.Id}")], certificate.Id));

        var product = $"x20 | муфта | {makerB.Id}";
        var unit = $"x22 | упаковка | {makerA.Id}";
        var wrongProduct = $"x21 | прямоугольная колодка | {makerB.Id}";
        var result = await ReadHistoryAsync(scope, seed.SetId, product, unit, wrongProduct);
        Assert.Equal([product, unit], result.Select(suggestion => suggestion.MaterialKey));
        Assert.All(result, suggestion =>
        {
            Assert.Equal(certificate.Id, suggestion.QualityDocumentId);
            Assert.Equal(1.0, suggestion.Score);
        });

        static JsonDocument MaterialSchema(Guid maker, string title) => J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Форма','title':'{{title}}','type':'string','tags':['identity:2']},
              {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
    }

    [Fact]
    public async Task HistorySuggestion_OldUuidRemainsAReferenceWhenAnotherSchemaUsesTheSlotForText()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "HistoryShapeOldMaker",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var seed = await SeedAsync(scope, $$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makers.Id}}','tags':['identity:2']},
              {'key':'Профиль','type':'string','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new CreateDocumentTypeCommand("Материал с текстовым производителем", "HistoryShapeTextMaker",
            DocumentTypeKind.Composite, null, J("""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Производитель','type':'string','tags':['identity:2']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-ПРЕЖНЯЯ-ССЫЛКА");
        var oldId = Guid.NewGuid();
        var oldReference = $"кабель | {oldId} | профиль";
        var ambiguous = IdentityKey.From(["короб", oldId.ToString(), null]);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель архивный | {oldId} | профиль"), new(IdentityKey.From(["короб архивный", oldId.ToString(), null]))],
            certificate.Id));
        var result = await ReadHistoryAsync(scope, seed.SetId, oldReference, ambiguous,
            IdentityKey.From(["кабель", null, "профиль"]), $"кабель | {Guid.NewGuid()} | профиль",
            IdentityKey.From(["короб", null, null]));
        Assert.Equal([oldReference, ambiguous], result.Select(suggestion => suggestion.MaterialKey));
        Assert.All(result, suggestion => Assert.Equal(certificate.Id, suggestion.QualityDocumentId));
    }

    [Fact]
    public void HistorySuggestion_BatchChecksOnlyCandidatesWithCompatibleRequiredLiterals()
    {
        const int batchSize = 400;
        var sameReference = Guid.NewGuid();
        var differentReference = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var unrelated = Enumerable.Range(0, batchSize).Select(i => new HistoryRow(documentId, Evidence($"история {i}", sameReference)));
        var exact = new HistoryRow(documentId, Evidence("общая форма", sameReference));
        var compatible = new HistoryRow(documentId, Evidence("общая форма", differentReference));
        var index = new HistoryCandidateIndex(unrelated.Append(exact).Append(compatible));
        var checks = Enumerable.Range(0, batchSize).Sum(i => index.Find(Evidence($"запрос {i}", sameReference)).Length);

        Assert.Equal(0, checks);
        Assert.Same(compatible, Assert.Single(index.Find(Evidence("общая форма", sameReference))));

        static KeyEvidence Evidence(string required, Guid id) =>
            new([], new() { [2] = id }, new() { [0] = ["кабель"] }, [], required);
    }
}
