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
    [InlineData("unlisted")]
    [InlineData("descendant")]
    [InlineData("different")]
    [InlineData("ambiguous")]
    [InlineData("ambiguous", true)]
    public async Task HistorySuggestion_TextManufacturersRespectBothCsvCatalogs(string relation, bool parentInHistory = false)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var first = await m.Send(new CreateDocumentTypeCommand("Производители А", "CsvTextMakerA",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var second = await m.Send(new CreateDocumentTypeCommand("Производители Б", "CsvTextMakerB",
            DocumentTypeKind.Composite, relation is "descendant" or "ambiguous" ? first.Id : null, J("{'fields':[]}")));
        if (relation == "ambiguous")
        {
            var sibling = await m.Send(new CreateDocumentTypeCommand("Производители В", "CsvTextMakerC",
                DocumentTypeKind.Composite, first.Id, J("{'fields':[]}")));
            await m.Send(new CreateCommonDataEntryCommand("Завод В", sibling.Id, J("{}"),
                CatalogScope.System, null, Aliases: ["Север"]));
        }
        if (relation is "same" or "different")
            await m.Send(new CreateCommonDataEntryCommand("Завод А", first.Id, J("{}"),
                CatalogScope.System, null, Aliases: ["Север"]));
        if (relation is "descendant" or "different" or "ambiguous")
            await m.Send(new CreateCommonDataEntryCommand("Завод Б", second.Id, J("{}"),
                CatalogScope.System, null, Aliases: ["Север"]));

        var seed = await SeedAsync(scope, CatalogMaterialSchema(first.Id));
        var (storedAct, storedType) = await CreateCatalogCsvTypesAsync(scope, relation is "same" or "unlisted" ? first.Id : second.Id);
        var previous = await ReadCatalogCsvRowAsync(scope, seed.SetId, parentInHistory ? seed.ActTypeId : storedAct, "Кабель ВВГ", "Север");
        var current = await ReadCatalogCsvRowAsync(scope, seed.SetId, parentInHistory ? storedAct : seed.ActTypeId, "Кабель", "Север");
        Assert.Equal(parentInHistory ? seed.MaterialTypeId : storedType, previous.MaterialTypeId);
        Assert.Equal(parentInHistory ? storedType : seed.MaterialTypeId, current.MaterialTypeId);
        Assert.Equal("кабель ввг | север", previous.Key);
        Assert.Equal("кабель | север", current.Key);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Сертификат поставки");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], cert.Id));

        var result = await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }]));
        if (relation is "different" or "ambiguous")
            Assert.Empty(result);
        else
            Assert.Equal(cert.Id, Assert.Single(result).QualityDocumentId);
    }

    [Fact]
    public async Task HistorySuggestion_ForeignCsvUuidCanOnlyBeAConfirmedLocalAlias()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var local = await m.Send(new CreateDocumentTypeCommand("Производители А", "CsvLocalUuidName",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var foreign = await m.Send(new CreateDocumentTypeCommand("Производители Б", "CsvForeignUuidName",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var foreignMaker = await m.Send(new CreateCommonDataEntryCommand("Завод Б", foreign.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(local.Id));
        var (foreignAct, foreignType) = await CreateCatalogCsvTypesAsync(scope, foreign.Id);
        var b = await ReadCatalogCsvRowAsync(scope, seed.SetId, foreignAct, "Кабель ВВГ", "Завод Б", foreign.Id);
        var a = await ReadCatalogCsvRowAsync(scope, seed.SetId, seed.ActTypeId, "Кабель", foreignMaker.Id.ToString());
        Assert.Equal($"кабель ввг | {foreignMaker.Id}", b.Key);
        Assert.Equal("кабель ввг | ", b.LegacyKey);
        Assert.Equal($"кабель | {foreignMaker.Id}", a.Key);
        Assert.Null(a.LegacyKey);
        Assert.Equal(foreignType, b.MaterialTypeId);
        Assert.Equal(seed.MaterialTypeId, a.MaterialTypeId);
        var wrong = await AddCertAsync(scope, seed.CertTypeId, "Паспорт Б");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(b.Key, b.Label, b.MaterialTypeId)], wrong.Id));
        Assert.Empty(await SuggestAsync(a.Key));

        var localMaker = await m.Send(new CreateCommonDataEntryCommand("Завод А", local.Id, J("{}"), CatalogScope.System, null,
            Aliases: [foreignMaker.Id.ToString()]));
        var right = await AddCertAsync(scope, seed.CertTypeId, "Паспорт А");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель ввг | {localMaker.Id}", b.Label, a.MaterialTypeId)], right.Id));
        Assert.Equal(right.Id, Assert.Single(await SuggestAsync(a.Key)).QualityDocumentId);

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(string key) => m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(key, a.Label) { MaterialTypeId = a.MaterialTypeId }])).AsTask();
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
        var firstProduct = Type("Кабель А", CatalogMaterialSchema(first.Id));
        var secondProduct = Type("Кабель Б", CatalogMaterialSchema(second.Id));
        var broadProduct = Type("Кабель без уточнения", CatalogMaterialSchema(parent.Id));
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

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistorySuggestion_LiteralIndexSkipsOtherCatalogsWithAnEmptyArticle(bool articleInHistory)
    {
        const int batchSize = 400;
        var first = CatalogType("Справочник А", "{'fields':[]}");
        var second = CatalogType("Справочник Б", "{'fields':[]}");
        var firstProduct = CatalogType("Кабель А", CatalogMaterialSchema(first.Id, includeArticle: true));
        var secondProduct = CatalogType("Кабель Б", CatalogMaterialSchema(second.Id, includeArticle: true));
        DocumentType[] types = [first, second, firstProduct, secondProduct];
        var units = new HashSet<Guid>();
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, units), types.ToDictionary(type => type.Id),
            units, new Dictionary<Guid, Guid>());
        var roles = new MaterialLinkSnapshotBuilder(types);
        var history = Enumerable.Range(0, batchSize).Select(index => Row(index, index > 0, saved: true)).ToArray();
        var probes = Enumerable.Range(0, batchSize).Select(index => Row(index, index == 0, saved: false)).ToArray();
        var historySignatures = history.Select(row => row.Evidence.Signature).ToHashSet();
        Assert.All(probes, probe => Assert.DoesNotContain(probe.Evidence.Signature, historySignatures));
        var candidateIndex = new HistoryCandidateIndex(history, new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>(), schema);
        var matches = probes.Select(probe => candidateIndex.Find(probe.Evidence)).ToArray();
        Assert.Equal(2 * (batchSize - 1), matches.Sum(candidates => candidates.Length));
        Assert.Equal(history.Skip(1), matches[0]);
        Assert.All(matches.Skip(1), candidates => Assert.Same(history[0], Assert.Single(candidates)));

        HistoryRow Row(int index, bool useSecond, bool saved)
        {
            var type = useSecond ? secondProduct : firstProduct;
            var article = saved == articleInHistory ? Guid.NewGuid().ToString() : "";
            var key = $"кабель силовой {(saved ? "поставка" : "запрос")} {index} | север | {article}";
            return new(Guid.NewGuid(), ReadEvidence(key, schema, roles.Capture(key, type.Id)));
        }
    }

    private static DocumentType CatalogType(string name, string schema) =>
        DocumentType.Create(name, name, DocumentTypeKind.Composite, null, J(schema), TypeOwner.Core, TypeVisibility.Shared);

    private static async Task<(Guid Act, Guid Material)> CreateCatalogCsvTypesAsync(IServiceScope scope, Guid maker)
    {
        var m = M(scope);
        var material = await m.Send(new CreateDocumentTypeCommand("Исходный материал", "CsvStoredMaterial",
            DocumentTypeKind.Composite, null, J(CatalogMaterialSchema(maker))));
        var act = await m.Send(new CreateDocumentTypeCommand("Исходный акт", "CsvStoredAct", DocumentTypeKind.Document, null,
            J($$"""{'fields':[{'key':'Материалы','type':'array','typeId':'{{material.Id}}'}]}""")));
        return (act.Id, material.Id);
    }

    private async Task<QualityMaterialRow> ReadCatalogCsvRowAsync(IServiceScope scope, Guid setId, Guid documentType,
        string label, string maker, Guid? referenceTarget = null)
    {
        var act = await M(scope).Send(new AddDocumentToSetCommand(setId, documentType));
        var column = referenceTarget is null ? "M"
            : $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{referenceTarget}}"}""";
        await BindAsync(scope, act.Id, "Материалы", $"N,M\n{label},{maker}\n",
            new() { ["Наименование"] = "N", ["Производитель"] = column });
        return Assert.Single(await ReadQualityMaterialsAsync(act.Id));
    }

    private static string CatalogMaterialSchema(Guid maker, bool includeArticle = false) => $$"""
        {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
          {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},{{(includeArticle ? "{'key':'Артикул','type':'string','tags':['identity:3','nomenclature.article']}," : "")}}
          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
        """;
}
