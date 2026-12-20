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
        var makerB = await m.Send(new CreateCommonDataEntryCommand("Завод B", branchB.Id, J("{}"), CatalogScope.System, null,
            Aliases: ["Старый завод"]));
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(makersB.Id, "Форма изделия")));
        await m.Send(new CreateDocumentTypeCommand("Материал с единицей", "HistoryShapeMaterialA",
            DocumentTypeKind.Composite, null, MaterialSchema(makersA.Id, "Единица измерения")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-АССОРТИМЕНТ");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 изделие | круглая муфта | {makerB.Id}"), new(IdentityKey.From(["x21 изделие", null, makerB.Id.ToString()])),
             new($"x22 изделие | метр погонный | {makerA.Id}"),
             new("x23 изделие | круглая муфта | старый завод"), new($"x24 изделие | круглая муфта | {makerB.Id}")], certificate.Id));

        var product = $"x20 | муфта | {makerB.Id}";
        var unit = $"x22 | упаковка | {makerA.Id}";
        var wrongProduct = $"x21 | прямоугольная колодка | {makerB.Id}";
        var oldNameInHistory = $"x23 | круглая муфта | {makerB.Id}";
        const string oldNameInRequest = "x24 | круглая муфта | старый завод";
        var result = await ReadHistoryAsync(scope, seed.SetId, product, unit, wrongProduct, oldNameInHistory, oldNameInRequest);
        Assert.Equal([product, unit, oldNameInHistory, oldNameInRequest], result.Select(suggestion => suggestion.MaterialKey));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_UsesTheSelectedSchemaForOldTextInAReferenceSlot(bool legacyUnit)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makersA = await m.Send(new CreateDocumentTypeCommand("Производители A", "HistoryOldTextMakerA",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var makersB = await m.Send(new CreateDocumentTypeCommand("Производители B", "HistoryOldTextMakerB",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var target = await m.Send(new CreateDocumentTypeCommand(legacyUnit ? "Справочник единиц" : "Модели",
            legacyUnit ? "HistoryModelsUom" : "HistoryOldTextModels", DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var makerB = await m.Send(new CreateCommonDataEntryCommand("Завод B", makersB.Id, J("{}"), CatalogScope.System, null));
        var model = await m.Send(new CreateCommonDataEntryCommand("Муфта", target.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope);
        var textField = legacyUnit ? "'title':'Форма изделия','type':'string'" : "'title':'Единица измерения','type':'string'";
        await m.Send(new CreateDocumentTypeCommand("Материал с текстовым полем", "HistoryOldTextMaterialA",
            DocumentTypeKind.Composite, null, MaterialSchema(makersA.Id, textField)));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId,
            MaterialSchema(makersB.Id, $"'type':'complex','typeId':'{target.Id}'")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-ПРЕЖНЕЕ-ИМЯ");
        var historicalValue = legacyUnit ? "метр погонный" : "муфта";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 изделие | {historicalValue} | {makerB.Id}"), new(IdentityKey.From(["x21 изделие", "муфта", null]))],
            certificate.Id));
        if (legacyUnit)
        {
            Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, $"x99 | метр погонный | {makerB.Id}"));
            Assert.Equal(certificate.Id, Assert.Single(await ReadHistoryAsync(scope, seed.SetId,
                $"x20 | упаковка | {makerB.Id}")).QualityDocumentId);
        }
        else
        {
            var result = Assert.Single(await ReadHistoryAsync(scope, seed.SetId, $"x20 | {model.Id} | {makerB.Id}"));
            Assert.Equal(certificate.Id, result.QualityDocumentId);
            Assert.Equal(1.0, result.Score);
            Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, IdentityKey.From(["x21", model.Id.ToString(), null])));
        }

        static JsonDocument MaterialSchema(Guid maker, string measure) => J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Мера',{{measure}},'tags':['identity:2']},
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
    public void HistorySuggestion_BatchChecksOnlyCandidatesWithCompatibleReferencesAndRequiredLiterals()
    {
        const int batchSize = 400;
        var sameReference = Guid.NewGuid();
        var differentReference = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var unrelated = Enumerable.Range(0, batchSize).Select(i => new HistoryRow(documentId, Evidence($"история {i}", sameReference)));
        var exact = new HistoryRow(documentId, Evidence("общая форма", sameReference));
        var compatible = new HistoryRow(documentId, Evidence("общая форма", sameReference, Guid.NewGuid().ToString()));
        var names = new Dictionary<(int Slot, Guid Id), IReadOnlySet<string>>();
        var index = new HistoryCandidateIndex(unrelated.Append(exact).Append(compatible).ToArray(), names);
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(i => index.Find(Evidence($"запрос {i}", sameReference)).Length));
        Assert.Same(compatible, Assert.Single(index.Find(Evidence("общая форма", sameReference))));

        var distinctReferences = Enumerable.Range(0, batchSize).Select(_ => new HistoryRow(documentId, Evidence("", Guid.NewGuid())));
        var referenceIndex = new HistoryCandidateIndex(distinctReferences.ToArray(), names);
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(_ => referenceIndex.Find(Evidence("", differentReference)).Length));

        static KeyEvidence Evidence(string required, Guid id, string? literal = null) => new([], new() { [2] = id },
            new() { [0] = ["кабель"] }, literal is null ? [] : new() { [1] = literal }, required);
    }
}
