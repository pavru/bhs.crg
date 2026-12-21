using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Application.QualityDocs.SuggestLinksFromHistoryHandler;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData("same")]
    [InlineData("descendant")]
    [InlineData("different")]
    public async Task HistorySuggestion_TextManufacturersRespectBothCsvCatalogs(string relation)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var first = await m.Send(new CreateDocumentTypeCommand("Производители А", "CsvTextMakerA",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var second = await m.Send(new CreateDocumentTypeCommand("Производители Б", "CsvTextMakerB",
            DocumentTypeKind.Composite, relation == "descendant" ? first.Id : null, J("{'fields':[]}")));
        if (relation != "descendant")
            await m.Send(new CreateCommonDataEntryCommand("Завод А", first.Id, J("{}"),
                CatalogScope.System, null, Aliases: ["Север"]));
        if (relation != "same")
            await m.Send(new CreateCommonDataEntryCommand("Завод Б", second.Id, J("{}"),
                CatalogScope.System, null, Aliases: ["Север"]));

        var seed = await SeedAsync(scope, MaterialSchema(first.Id));
        var storedMaterial = await m.Send(new CreateDocumentTypeCommand("Исходный материал", "CsvStoredMaterial",
            DocumentTypeKind.Composite, null, J(MaterialSchema(relation == "same" ? first.Id : second.Id))));
        var storedAct = await m.Send(new CreateDocumentTypeCommand("Исходный акт", "CsvStoredAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{storedMaterial.Id}}'}]}
                """)));
        var previous = await LoadRowAsync(storedAct.Id, "Кабель ВВГ");
        var current = await LoadRowAsync(seed.ActTypeId, "Кабель");
        Assert.Equal(storedMaterial.Id, previous.MaterialTypeId);
        Assert.Equal(seed.MaterialTypeId, current.MaterialTypeId);
        Assert.Equal("кабель ввг | север", previous.Key);
        Assert.Equal("кабель | север", current.Key);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Сертификат поставки");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], cert.Id));

        var result = await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }]));
        if (relation == "different")
            Assert.Empty(result);
        else
            Assert.Equal(cert.Id, Assert.Single(result).QualityDocumentId);

        async Task<QualityMaterialRow> LoadRowAsync(Guid documentType, string label)
        {
            var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, documentType));
            await BindAsync(scope, act.Id, "Материалы", $"N,M\n{label},Север\n",
                new() { ["Наименование"] = "N", ["Производитель"] = "M" });
            return Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistorySuggestion_NameIndexSkipsOtherCatalogsInMixedBatch(bool nameInHistory)
    {
        const int batchSize = 400;
        var parent = Type("Производители");
        var first = Type("Справочник А", parent: parent.Id);
        var second = Type("Справочник Б", parent: parent.Id);
        var firstProduct = Type("Кабель А", MaterialSchema(first.Id));
        var secondProduct = Type("Кабель Б", MaterialSchema(second.Id));
        var broadProduct = Type("Кабель без уточнения", MaterialSchema(parent.Id));
        DocumentType[] types = [parent, first, second, firstProduct, secondProduct, broadProduct];
        var firstMaker = Guid.NewGuid();
        var secondMaker = Guid.NewGuid();
        var referenceTypes = new Dictionary<Guid, Guid> { [firstMaker] = first.Id, [secondMaker] = second.Id };
        var units = new HashSet<Guid>();
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, units), types.ToDictionary(type => type.Id),
            units, referenceTypes);
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>
        {
            [new(1, firstMaker, first.Id)] = new HashSet<string> { "север" },
            [new(1, secondMaker, second.Id)] = new HashSet<string> { "север" },
        };

        var history = Enumerable.Range(0, batchSize).Select(index => Row(index, index > 0, saved: true)).ToArray();
        var probes = Enumerable.Range(0, batchSize).Select(index => Row(index, index == 0, saved: false)).ToArray();
        Assert.Equal(batchSize, history.Select(row => row.Evidence.SourceParts[0]).Distinct().Count());
        var candidateIndex = new HistoryCandidateIndex(history, names, schema);
        var matches = probes.Select(probe => candidateIndex.Find(probe.Evidence)).ToArray();
        Assert.Equal(2 * (batchSize - 1), matches.Sum(candidates => candidates.Length));
        Assert.Equal(batchSize - 1, matches[0].Length);
        Assert.All(matches.Skip(1), candidates => Assert.Same(history[0], Assert.Single(candidates)));

        // «Север» однозначен в каждом дочернем справочнике и неоднозначен в общем.
        var broadName = ReadEvidence("кабель | север", schema, new(broadProduct.Id, null));
        if (nameInHistory)
            Assert.Empty(new HistoryCandidateIndex([new(Guid.NewGuid(), broadName)], names, schema).Find(probes[0].Evidence));
        else
            Assert.Empty(candidateIndex.Find(broadName));

        HistoryRow Row(int index, bool useSecond, bool saved)
        {
            var maker = useSecond ? secondMaker : firstMaker;
            var type = useSecond ? secondProduct : firstProduct;
            var key = $"кабель {(saved ? "поставка" : "запрос")} {index} | {(saved == nameInHistory ? "север" : maker.ToString())}";
            return new(Guid.NewGuid(), ReadEvidence(key, schema, new(type.Id, null)));
        }

        static DocumentType Type(string name, string schema = "{'fields':[]}", Guid? parent = null) =>
            DocumentType.Create(name, name, DocumentTypeKind.Composite, parent, J(schema), TypeOwner.Core, TypeVisibility.Shared);
    }

    private static string MaterialSchema(Guid maker) => $$"""
        {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
          {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},
          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
        """;
}
