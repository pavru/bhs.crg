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
