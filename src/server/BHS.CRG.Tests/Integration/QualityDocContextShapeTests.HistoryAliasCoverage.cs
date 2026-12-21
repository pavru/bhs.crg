using System.Collections.ObjectModel;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Application.QualityDocs.SuggestLinksFromHistoryHandler;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_ChecksKnownAmbiguityForCompleteRowInMixedBatch(bool hyphens)
    {
        var reads = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(reads))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var root = await CreateDirectoryAsync("Общий справочник", null);
        var parent = await CreateDirectoryAsync("Производители", root);
        var local = await CreateDirectoryAsync("Заводы А", parent);
        var sibling = await CreateDirectoryAsync("Заводы Б", parent);
        var retired = Guid.NewGuid().ToString(hyphens ? "D" : "N");
        var maker = await m.Send(new CreateCommonDataEntryCommand("Завод А", local, J("{}"),
            CatalogScope.System, null, Aliases: [retired]));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(parent));
        var (act, material) = await CreateCatalogCsvTypesAsync(scope, local);
        var widerMaterial = await m.Send(new CreateDocumentTypeCommand("Материал общего справочника", $"HC{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J(CatalogMaterialSchema(root))));
        var stored = await ReadCatalogCsvRowAsync(scope, seed.SetId, act, "Кабель синий", retired);
        Assert.Equal(material, stored.MaterialTypeId);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт завода А");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(stored.Key, stored.Label, stored.MaterialTypeId)], certificate.Id));
        var complete = await ProbeAsync("Синий кабель", retired);
        var partial = await ProbeAsync("Синий кабель гибкий", retired);
        var unique = await SuggestAsync(1, complete, partial);
        Assert.Equal(new[] { 1d, 0.67 }, unique.Select(result => result.Score));
        Assert.All(unique, result => Assert.Equal(certificate.Id, result.QualityDocumentId));

        await m.Send(new CreateCommonDataEntryCommand("Завод Б", sibling, J("{}"),
            CatalogScope.System, null, Aliases: [retired]));
        Assert.Empty(await SuggestAsync(1, complete, partial));
        Assert.Empty(await SuggestAsync(1, partial, complete));
        var flat = partial with { MaterialTypeId = null };
        Assert.Empty(await SuggestAsync(1, complete, flat));
        Assert.Empty(await SuggestAsync(1, flat, complete));
        Assert.Empty(await SuggestAsync(1, complete, partial with { MaterialTypeId = widerMaterial.Id }));
        var narrow = partial with { MaterialTypeId = material };
        Assert.Equal(new[] { 1d, 0.67 }, (await SuggestAsync(1, complete, narrow)).Select(match => match.Score));
        var actual = await ProbeAsync("Синий кабель", maker.Id.ToString());
        var result = Assert.Single(await SuggestAsync(1, complete, partial, actual));
        Assert.Equal(actual.Key, result.MaterialKey);
        Assert.Equal(certificate.Id, result.QualityDocumentId);
        Assert.Equal(1, result.Score);

        async Task<Guid> CreateDirectoryAsync(string name, Guid? parentId) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, parentId, J("{'fields':[]}")))).Id;

        async Task<SuggestMaterial> ProbeAsync(string label, string manufacturer)
        {
            var row = await ReadCatalogCsvRowAsync(scope, seed.SetId, seed.ActTypeId, label, manufacturer);
            Assert.Equal(seed.MaterialTypeId, row.MaterialTypeId);
            return new(row.Key, row.Label) { MaterialTypeId = row.MaterialTypeId };
        }

        async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(int expectedReads, params SuggestMaterial[] probes)
        {
            using var reader = host.Services.CreateScope();
            reads.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            var results = await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId, probes));
            Assert.Equal(expectedReads, reads.CatalogNameReads);
            return results;
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task HistorySuggestion_CombinesDirectCoverageAndOneSidedUuidAlias(bool hyphens, bool aliasInProbe, bool sameTarget)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var parent = await CreateDirectoryAsync("Производители", null);
        var local = await CreateDirectoryAsync("Заводы А", parent);
        var sibling = await CreateDirectoryAsync("Заводы Б", parent);
        var retired = Guid.NewGuid();
        var alias = retired.ToString(hyphens ? "D" : "N");
        var unresolved = sameTarget ? retired.ToString(hyphens ? "N" : "D") : alias;
        var seed = await SeedAsync(scope, CatalogMaterialSchema(parent));
        var unresolvedAct = sameTarget ? seed.ActTypeId : (await CreateCatalogCsvTypesAsync(scope, local)).Act;
        var first = await ReadCatalogCsvRowAsync(scope, seed.SetId, aliasInProbe ? unresolvedAct : seed.ActTypeId,
            "Кабель синий", aliasInProbe ? unresolved : alias);
        var second = await ReadCatalogCsvRowAsync(scope, seed.SetId, aliasInProbe ? seed.ActTypeId : unresolvedAct,
            "Гибкий", aliasInProbe ? alias : unresolved);
        var current = await ReadCatalogCsvRowAsync(scope, seed.SetId, aliasInProbe ? seed.ActTypeId : unresolvedAct,
            "Кабель синий гибкий медный", aliasInProbe ? alias : unresolved);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(first.Key, first.Label, first.MaterialTypeId), new(second.Key, second.Label, second.MaterialTypeId)], certificate.Id));

        await AssertCoverageAsync();
        await m.Send(new CreateCommonDataEntryCommand("Завод Б", sibling, J("{}"), CatalogScope.System, null, Aliases: [alias]));
        await AssertCoverageAsync();

        async Task<Guid> CreateDirectoryAsync(string name, Guid? parentId) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, parentId, J("{'fields':[]}")))).Id;

        async Task AssertCoverageAsync()
        {
            var match = Assert.Single(await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
                [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }])));
            Assert.Equal(certificate.Id, match.QualityDocumentId);
            Assert.Equal(0.75, match.Score);
        }
    }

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

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public void HistorySuggestion_ResolvedAliasIndexSkipsDisjointPairs(bool resolvedInHistory, bool originalUuid, bool crossSupplier)
    {
        const int batchSize = 400;
        var makers = CatalogType("Производители", "{'fields':[]}");
        var suppliers = CatalogType("Поставщики", "{'fields':[]}");
        var material = CatalogType("Кабель", CompoundMaterialSchema(makers.Id, suppliers.Id));
        var maker = Guid.NewGuid();
        var retired = Guid.NewGuid();
        var supplier = new[] { Guid.NewGuid(), Guid.NewGuid() };
        DocumentType[] types = [makers, suppliers, material];
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, new HashSet<Guid>()),
            types.ToDictionary(type => type.Id), new HashSet<Guid>(), new Dictionary<Guid, Guid>
            {
                [maker] = makers.Id, [supplier[0]] = suppliers.Id, [supplier[1]] = suppliers.Id,
            });
        var snapshots = new MaterialLinkSnapshotBuilder(types);
        var articles = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var numbers = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var comparisons = 0;
        var counter = new CountedLiteralSlots(() => comparisons++);
        var history = Enumerable.Range(0, batchSize).Select(row =>
        {
            var group = row / (batchSize / 2);
            var evidence = Evidence(resolvedInHistory, row, articles[group], group);
            return new HistoryRow(Guid.NewGuid(), evidence with { Literals = new(evidence.Literals, counter) }, row);
        }).ToArray();
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        if (!originalUuid) names.Add(new(1, maker, null), new HashSet<string> { "север" });
        var index = new HistoryCandidateIndex(history, names, schema);

        var positive = Evidence(!resolvedInHistory, null, articles[0], 0);
        Assert.Equal(history.Take(batchSize / 2), index.Find(positive));
        comparisons = 0;
        foreach (var row in Enumerable.Range(0, batchSize))
        {
            var group = row / (batchSize / 2);
            Assert.Empty(index.Find(Evidence(!resolvedInHistory, null, articles[group], 1 - group)));
        }
        Assert.Equal(0, comparisons);
        Assert.Equal(history.Take(batchSize / 2), index.Find(Evidence(!resolvedInHistory, null, articles[0], null)));

        KeyEvidence Evidence(bool resolved, int? index, Guid article, int? group)
        {
            var label = index is { } row ? $"кабель медный поставка{row}" : "кабель медный";
            var manufacturer = resolved ? maker.ToString() : originalUuid ? retired.ToString() : "север";
            var vendor = crossSupplier ? group is { } position ? supplier[position] : (Guid?)null : supplier[0];
            var number = crossSupplier ? numbers[0] : group is { } column ? numbers[column] : (Guid?)null;
            var key = $"{label} | {manufacturer} | {vendor} | {article} | {number}";
            var evidence = ReadEvidence(key, schema, snapshots.Capture(key, originalUuid || resolved ? material.Id : null));
            return originalUuid && resolved ? evidence with { OriginalReferences = new Dictionary<int, Guid> { [1] = retired } } : evidence;
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, false, true)]
    [InlineData(true, false, true)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task HistorySuggestion_BatchAfterResolvingNameUsesBothFields(bool resolvedInHistory, bool originalUuid, bool crossSupplier)
    {
        const int batchSize = 400;
        var reads = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(reads))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await CreateTypeAsync("Производители", "{'fields':[]}");
        var suppliers = await CreateTypeAsync("Поставщики", "{'fields':[]}");
        var retired = Guid.NewGuid().ToString();
        var maker = await m.Send(new CreateCommonDataEntryCommand("Север", makers, J("{}"),
            CatalogScope.System, null, Aliases: [retired]));
        var supplier = await m.Send(new CreateCommonDataEntryCommand("Поставка", suppliers, J("{}"), CatalogScope.System, null));
        var otherSupplier = crossSupplier ? await m.Send(new CreateCommonDataEntryCommand("Другая поставка", suppliers,
            J("{}"), CatalogScope.System, null)) : supplier;
        var seed = await SeedAsync(scope, CompoundMaterialSchema(makers, suppliers));
        Guid? otherType = null;
        if (originalUuid)
        {
            var branch = await CreateTypeAsync("Дочерние заводы", "{'fields':[]}", makers);
            otherType = await CreateTypeAsync("Кабель дочернего завода", CompoundMaterialSchema(branch, suppliers));
        }
        var articles = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var numbers = new[] { Guid.NewGuid(), Guid.NewGuid() };
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, Enumerable.Range(0, batchSize).Select(index =>
        {
            var group = index / (batchSize / 2);
            return new MaterialLinkInput(Key(resolvedInHistory, $"кабель медный поставка{index}", articles[group], group),
                "Поставка кабеля", resolvedInHistory ? seed.MaterialTypeId : otherType);
        }).ToArray(), certificate.Id));

        var probes = Enumerable.Range(0, batchSize).Select(index =>
        {
            var group = index / (batchSize / 2);
            return Probe($"кабель медный запрос{index}", articles[group], 1 - group);
        }).ToArray();
        var positive = Probe("кабель медный контроль", articles[0], 0);
        using var reader = host.Services.CreateScope();
        reads.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
        var result = Assert.Single(await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId, [.. probes, positive])));
        Assert.Equal(1, reads.CatalogNameReads);
        Assert.Equal(positive.Key, result.MaterialKey);
        Assert.Equal(certificate.Id, result.QualityDocumentId);

        async Task<Guid> CreateTypeAsync(string name, string schema, Guid? parent = null) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12], DocumentTypeKind.Composite,
                parent, J(schema)))).Id;

        string Key(bool resolved, string label, Guid article, int group)
        {
            var manufacturer = originalUuid ? retired : resolved ? maker.Id.ToString() : "север";
            var vendor = group == 0 ? supplier : otherSupplier;
            return $"{label} | {manufacturer} | {vendor.Id} | {article} | {numbers[crossSupplier ? 0 : group]}";
        }

        SuggestMaterial Probe(string label, Guid article, int group) =>
            new(Key(!resolvedInHistory, label, article, group), label)
            {
                MaterialTypeId = resolvedInHistory ? otherType : seed.MaterialTypeId,
            };
    }

    [Fact]
    public void HistorySuggestion_DoesNotRebuildIndexForEachSetOfEmptyFields()
    {
        const int batchSize = 400;
        const int optionalFields = 9;
        var saved = Enumerable.Range(0, batchSize).ToArray();
        var index = new RowIndex<int>(saved);
        var visits = 0;
        var values = index.Index(row =>
        {
            visits++;
            return Enumerable.Range(1, optionalFields).Select(slot => (slot, row % 2)).Prepend((0, 1));
        });
        Assert.Equal(batchSize, visits);
        var differentArticle = new RowFilter(values.GetValueOrDefault((0, 2)));
        foreach (var mask in saved)
        {
            var filters = Enumerable.Range(1, optionalFields).Where(slot => (mask & (1 << (slot - 1))) != 0)
                .Select(slot => new RowFilter(values.GetValueOrDefault((slot, 1))));
            Assert.Empty(index.Find(filters.Append(differentArticle)));
        }
        Assert.Equal(batchSize, visits);
        Assert.Equal(saved.Where(row => row % 2 == 1), index.Find([new(values[(0, 1)]), new(values[(9, 1)])]));
    }

    private static string CompoundMaterialSchema(Guid maker, Guid supplier) => $$"""
        {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
          {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},
          {'key':'Поставщик','type':'complex','typeId':'{{supplier}}','tags':['identity:3']},
          {'key':'Артикул','type':'string','tags':['identity:4','nomenclature.article']},
          {'key':'Номер','type':'string','tags':['identity:5']},
          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
        """;

    private sealed class CountedLiteralSlots(Action compared) : IEqualityComparer<int>
    {
        public bool Equals(int left, int right) => left == right;
        public int GetHashCode(int slot)
        {
            compared();
            return slot;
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
