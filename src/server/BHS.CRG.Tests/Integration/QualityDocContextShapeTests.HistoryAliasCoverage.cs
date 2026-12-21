using System.Collections.ObjectModel;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Application.QualityDocs.SuggestLinksFromHistoryHandler;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task HistorySuggestion_DropsStoredCoverageOfAmbiguousUuidAlias(bool hyphens, bool validFallback)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var parent = await CreateDirectoryAsync("Производители", null);
        var local = await CreateDirectoryAsync("Заводы А", parent);
        var sibling = await CreateDirectoryAsync("Заводы Б", parent);
        var retired = Guid.NewGuid().ToString(hyphens ? "D" : "N");
        var maker = await m.Send(new CreateCommonDataEntryCommand("Завод А", local, J("{}"),
            CatalogScope.System, null, Aliases: [retired]));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(parent));
        var (act, material) = await CreateCatalogCsvTypesAsync(scope, local);
        var oldLabel = validFallback ? "Кабель синий алюминиевый бухта" : "Кабель синий";
        var currentLabel = validFallback ? "Синий кабель алюминиевый" : "Синий кабель гибкий";
        var previous = await ReadCatalogCsvRowAsync(scope, seed.SetId, seed.ActTypeId, oldLabel, retired);
        var current = await ReadCatalogCsvRowAsync(scope, seed.SetId, act, currentLabel, retired);
        Assert.Equal(seed.MaterialTypeId, previous.MaterialTypeId);
        Assert.Equal(material, current.MaterialTypeId);
        Assert.EndsWith($" | {retired}", previous.Key, StringComparison.Ordinal);
        Assert.EndsWith($" | {retired}", current.Key, StringComparison.Ordinal);
        var oldCertificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт широкого справочника");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], oldCertificate.Id));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId,
            J($$"""{'fields':[{'key':'Материалы','type':'array','typeId':'{{material}}'}]}""")));
        await m.Send(new DeleteDocumentTypeCommand(seed.MaterialTypeId));
        await m.Send(new CreateDocumentTypeCommand("Материал другого завода", $"HC{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J(CatalogMaterialSchema(sibling))));

        Guid? fallbackId = null;
        if (validFallback)
        {
            var fallback = await AddCertAsync(scope, seed.CertTypeId, "Паспорт комплекта");
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new($"кабель синий гибкий | {maker.Id}", "Кабель синий гибкий", material)], fallback.Id));
            fallbackId = fallback.Id;
        }

        var unique = Assert.Single(await SuggestAsync(current.Key));
        Assert.Equal(oldCertificate.Id, unique.QualityDocumentId);
        Assert.Equal(validFallback ? 1 : 0.67, unique.Score);
        await m.Send(new CreateCommonDataEntryCommand("Завод Б", sibling, J("{}"),
            CatalogScope.System, null, Aliases: [retired]));

        await AssertAfterAmbiguityAsync(current.Key);
        await AssertAfterAmbiguityAsync($"{currentLabel.ToLowerInvariant()} | {maker.Id}");
        if (!validFallback)
            Assert.Empty(await SuggestAsync(current.Key, $"синий кабель | {retired}"));

        async Task<Guid> CreateDirectoryAsync(string name, Guid? parentId) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, parentId, J("{'fields':[]}")))).Id;

        async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(params string[] keys) => await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            keys.Select(key => new SuggestMaterial(key, current.Label) { MaterialTypeId = material }).ToArray()));

        async Task AssertAfterAmbiguityAsync(string key)
        {
            var suggestions = await SuggestAsync(key);
            if (fallbackId is not { } expected) Assert.Empty(suggestions);
            else
            {
                var result = Assert.Single(suggestions);
                Assert.Equal(expected, result.QualityDocumentId);
                Assert.Equal(0.67, result.Score);
            }
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_DifferentUuidAliasDoesNotSupplyScopePriority(bool hyphensInSection)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", $"HC{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var retired = Guid.NewGuid();
        var sectionSpelling = retired.ToString(hyphensInSection ? "D" : "N");
        var setSpelling = retired.ToString(hyphensInSection ? "N" : "D");
        var actualMaker = await m.Send(new CreateCommonDataEntryCommand("Производитель кабеля", makers.Id, J("{}"),
            CatalogScope.System, null, Aliases: [sectionSpelling]));
        await m.Send(new CreateCommonDataEntryCommand("Производитель шайбы", makers.Id, J("{}"),
            CatalogScope.System, null, Aliases: [setSpelling]));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id));
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var sectionId = await db.DocumentSets.Where(set => set.Id == seed.SetId).Select(set => set.SectionId).SingleAsync();
        var sectionCertificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт секции");
        var systemCertificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт общей записи");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Section, sectionId,
            [new($"кабель медь | {sectionSpelling}", "Кабель медь", seed.MaterialTypeId)], sectionCertificate.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new($"кабель медь жилы | {sectionSpelling}", "Кабель медь жилы", seed.MaterialTypeId)], systemCertificate.Id));

        await AssertSectionWinsAsync(sectionSpelling);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"муфта бронза | {setSpelling}", "Муфта бронза", seed.MaterialTypeId)], systemCertificate.Id));
        await AssertSectionWinsAsync(actualMaker.Id.ToString());
        await AssertSectionWinsAsync(sectionSpelling);

        async Task AssertSectionWinsAsync(string manufacturer)
        {
            var suggestion = Assert.Single(await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
                [new($"медь кабель | {manufacturer}", "Медь кабель") { MaterialTypeId = seed.MaterialTypeId }])));
            Assert.Equal(sectionCertificate.Id, suggestion.QualityDocumentId);
            Assert.Equal(1, suggestion.Score);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HistorySuggestion_OtherSpellingIndexSkipsDisjointArticlesBeforeComparingRows(bool hyphensInHistory)
    {
        const int batchSize = 400;
        var makers = CatalogType("Производители", "{'fields':[]}");
        var material = CatalogType("Кабель", CatalogMaterialSchema(makers.Id, includeArticle: true));
        var retired = Guid.NewGuid();
        DocumentType[] types = [makers, material];
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, new HashSet<Guid>()),
            types.ToDictionary(type => type.Id), new HashSet<Guid>(), new Dictionary<Guid, Guid>());
        var snapshots = new MaterialLinkSnapshotBuilder(types);
        var historyArticles = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var probeArticles = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var history = historyArticles.Select(article => new HistoryRow(Guid.NewGuid(), Evidence(article, true))).ToArray();
        var comparisons = 0;
        var index = new CompetingSpellingIndex(history, schema);

        Assert.All(probeArticles, article => Assert.False(index.HasCompetitor(Probe(article))));
        Assert.Equal(0, comparisons);
        Assert.True(index.HasCompetitor(Probe(historyArticles[0])));
        Assert.Equal(1, comparisons);

        KeyEvidence Evidence(Guid? article, bool saved)
        {
            var spelling = retired.ToString(hyphensInHistory == saved ? "D" : "N");
            var key = $"кабель | {spelling} | {article}";
            return ReadEvidence(key, schema, snapshots.Capture(key, material.Id));
        }

        KeyEvidence Probe(Guid article)
        {
            var evidence = Evidence(article, false);
            return evidence with
            {
                CatalogTargets = new CountedCatalogTargets(new(evidence.CatalogTargets), () => comparisons++),
            };
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void HistorySuggestion_NamePreselectionSkipsDisjointFixedValuesBeforeComparingRows(bool reverse, bool compound)
    {
        const int batchSize = 400;
        var makers = CatalogType("Производители", "{'fields':[]}");
        var schemaWithArticle = CatalogMaterialSchema(makers.Id, includeArticle: true);
        var material = CatalogType("Кабель", schemaWithArticle.Replace("{'key':'Качество'",
            "{'key':'Номер','type':'string','tags':['identity:4']},{'key':'Качество'", StringComparison.Ordinal));
        var maker = Guid.NewGuid();
        var retired = Guid.NewGuid();
        DocumentType[] types = [makers, material];
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, new HashSet<Guid>()),
            types.ToDictionary(type => type.Id), new HashSet<Guid>(), new Dictionary<Guid, Guid> { [maker] = makers.Id });
        var snapshots = new MaterialLinkSnapshotBuilder(types);
        var articles = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var numbers = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var historyValues = Values(reverse);
        var probeValues = Values(!reverse);
        var name = "север";
        var winningDocument = Guid.NewGuid();
        var comparisons = 0;

        var earlier = new EarlierNameCandidates(historyValues.Select((value, order) =>
            new HistoryRow(Guid.NewGuid(), Evidence(reverse ? maker.ToString() : name, value, order), order)), schema);
        Assert.All(probeValues, value => Assert.False(earlier.HasCandidate(
            Counted(reverse ? name : maker.ToString(), value), winningDocument, batchSize)));
        Assert.Equal(0, comparisons);
        Assert.True(earlier.HasCandidate(Counted(reverse ? name : maker.ToString(), historyValues[0]), winningDocument, 1));
        Assert.False(earlier.HasCandidate(Counted(reverse ? name : maker.ToString(), historyValues[0]), winningDocument, 0));
        Assert.True(earlier.HasCandidate(Counted(reverse ? name : maker.ToString(), (historyValues[0].Article, null)),
            winningDocument, batchSize));

        var storedSpelling = retired.ToString(reverse ? "D" : "N");
        var requestedSpelling = retired.ToString(reverse ? "N" : "D");
        var spellings = new CompetingSpellingIndex(historyValues.Select((value, order) =>
            new HistoryRow(Guid.NewGuid(), Evidence(storedSpelling, value, order), order)).ToArray(), schema);
        comparisons = 0;
        Assert.All(probeValues, value => Assert.False(spellings.HasCompetitor(Counted(requestedSpelling, value))));
        Assert.Equal(0, comparisons);
        Assert.True(spellings.HasCompetitor(Counted(requestedSpelling, historyValues[0])));
        Assert.True(spellings.HasCompetitor(Counted(requestedSpelling, (historyValues[0].Article, null))));

        (Guid Article, Guid? Number)[] Values(bool opposite) => Enumerable.Range(0, batchSize).Select(index =>
        {
            var half = index / (batchSize / 2);
            return (compound ? articles[half] : Guid.NewGuid(), (Guid?)numbers[opposite ? 1 - half : half]);
        }).ToArray();

        KeyEvidence Evidence(string manufacturer, (Guid Article, Guid? Number) value, int? order = null)
        {
            var label = order is { } index ? $"кабель поставка{index}" : "кабель";
            var key = $"{label} | {manufacturer} | {value.Article} | {value.Number}";
            return ReadEvidence(key, schema, snapshots.Capture(key, material.Id));
        }

        KeyEvidence Counted(string manufacturer, (Guid Article, Guid? Number) value)
        {
            var evidence = Evidence(manufacturer, value);
            return evidence with { CatalogTargets = new CountedCatalogTargets(new(evidence.CatalogTargets), () => comparisons++) };
        }
    }

    private sealed class CountedCatalogTargets(Dictionary<int, Guid> targets, Action compared)
        : ReadOnlyDictionary<int, Guid>(targets), IEnumerable<KeyValuePair<int, Guid>>
    {
        IEnumerator<KeyValuePair<int, Guid>> IEnumerable<KeyValuePair<int, Guid>>.GetEnumerator()
        {
            compared();
            return GetEnumerator();
        }
    }
}
