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
    public async Task HistorySuggestion_ResolvesUuidAliasWithoutVisibleCardInBothDirections(bool nameInHistory)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvUuidWithoutCard",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var alias = Guid.NewGuid().ToString();
        var maker = await m.Send(new CreateCommonDataEntryCommand("Завод", makers.Id, J("{}"), CatalogScope.System, null,
            Aliases: [alias]));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id));
        var byName = await ReadCatalogCsvRowAsync(scope, seed.SetId, seed.ActTypeId, nameInHistory ? "Кабель ВВГ" : "Кабель", alias);
        var byId = await ReadCatalogCsvRowAsync(scope, seed.SetId, seed.ActTypeId, nameInHistory ? "Кабель" : "Кабель ВВГ", "Завод", makers.Id);
        Assert.EndsWith($" | {alias}", byName.Key, StringComparison.Ordinal);
        Assert.EndsWith($" | {maker.Id}", byId.Key, StringComparison.Ordinal);
        var (previous, current) = nameInHistory ? (byName, byId) : (byId, byName);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], cert.Id));
        if (!nameInHistory)
        {
            var foreign = await m.Send(new CreateDocumentTypeCommand("Другой справочник", "CsvOtherUuidWithoutCard",
                DocumentTypeKind.Composite, null, J("{'fields':[]}")));
            var (_, foreignType) = await CreateCatalogCsvTypesAsync(scope, foreign.Id);
            var otherCert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт другого справочника");
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new($"кабель другой | {alias}", "Кабель другой", foreignType)], otherCert.Id));
        }
        var retiredUuid = Guid.NewGuid();
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"муфта старая | {retiredUuid}", "Муфта старая", seed.MaterialTypeId)], cert.Id));
        var found = await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId },
                new($"муфта | {retiredUuid}", "Муфта") { MaterialTypeId = seed.MaterialTypeId }]));
        Assert.Equal(2, found.Count);
        Assert.All(found, suggestion => Assert.Equal(cert.Id, suggestion.QualityDocumentId));
    }

    [Fact]
    public async Task HistorySuggestion_KeepsSetPriorityWhenDeferredNameTiesSystem()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvScopedHistory",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id));
        var local = await AddCertAsync(scope, seed.CertTypeId, "Паспорт комплекта");
        var system = await AddCertAsync(scope, seed.CertTypeId, "Общий паспорт");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("кабель ввг | север", "Кабель ВВГ", seed.MaterialTypeId)], local.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new("кабель внг | ", "Кабель ВНГ", seed.MaterialTypeId)], system.Id));
        var result = Assert.Single(await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new("кабель | ", "Кабель") { MaterialTypeId = seed.MaterialTypeId }])));
        Assert.Equal(local.Id, result.QualityDocumentId);
        Assert.Equal(1, result.Score);
    }

    [Theory]
    [InlineData("typed", true)]
    [InlineData("uuid", true)]
    [InlineData("untyped", true)]
    [InlineData("typed", false)]
    [InlineData("uuid", false)]
    public async Task HistorySuggestion_ResolvesNamesOnlyWhenTheyCanWinAnExactTie(string aliasKind, bool aliasInSet)
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvExactPriority",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var alias = aliasKind == "uuid" ? Guid.NewGuid().ToString() : "север";
        var maker = await m.Send(new CreateCommonDataEntryCommand("Завод", makers.Id, J("{}"), CatalogScope.System, null,
            Aliases: [alias]));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id));
        var local = await AddCertAsync(scope, seed.CertTypeId, "Паспорт комплекта");
        var system = await AddCertAsync(scope, seed.CertTypeId, "Общий паспорт");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель ввг | {(aliasInSet ? alias : maker.Id.ToString())}", "Кабель ВВГ",
                aliasKind == "untyped" ? null : seed.MaterialTypeId)], local.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new($"кабель внг | {(aliasInSet ? maker.Id.ToString() : alias)}", "Кабель ВНГ", seed.MaterialTypeId),
                new($"муфта силовая | {maker.Id}", "Муфта силовая", seed.MaterialTypeId)], system.Id));
        var cable = new SuggestMaterial($"кабель | {maker.Id}", "Кабель") { MaterialTypeId = seed.MaterialTypeId };
        var single = await SuggestAsync([cable], aliasInSet ? 1 : 0);
        Assert.Equal(local.Id, Assert.Single(single).QualityDocumentId);
        Assert.Equal(1, single[0].Score);

        if (aliasKind == "typed" && aliasInSet)
        {
            var batch = await SuggestAsync([cable, new("муфта | север", "Муфта") { MaterialTypeId = seed.MaterialTypeId }], 1);
            Assert.Equal(new[] { local.Id, system.Id }, batch.Select(result => result.QualityDocumentId));
        }

        async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(SuggestMaterial[] materials, int expectedReads)
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            var suggested = await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId, materials));
            Assert.Equal(expectedReads, probe.CatalogNameReads);
            return suggested;
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_OptionalArticleKeepsPriorityAndConflictingArticleSkipsNames(bool conflictingArticle)
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvOptionalArticleMaker",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var maker = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null));
        var other = await m.Send(new CreateCommonDataEntryCommand("Восток", makers.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id, includeArticle: true));
        var local = await AddCertAsync(scope, seed.CertTypeId, "Паспорт комплекта");
        var system = await AddCertAsync(scope, seed.CertTypeId, "Общий паспорт");
        var article = conflictingArticle ? Guid.NewGuid().ToString() : "";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель ввг | север | {Guid.NewGuid()}", "Кабель ВВГ", seed.MaterialTypeId),
                new("муфта силовая | восток | ", "Муфта силовая")], local.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new($"кабель внг | {maker.Id} | {article}", "Кабель ВНГ", seed.MaterialTypeId)], system.Id));
        var cable = new SuggestMaterial($"кабель | {maker.Id} | {article}", "Кабель") { MaterialTypeId = seed.MaterialTypeId };

        var single = Assert.Single(await SuggestAsync([cable], conflictingArticle ? 0 : 1));
        Assert.Equal(conflictingArticle ? system.Id : local.Id, single.QualityDocumentId);
        Assert.Equal(1, single.Score);
        if (!conflictingArticle)
        {
            var coupling = new SuggestMaterial($"муфта | {other.Id} | ", "Муфта") { MaterialTypeId = seed.MaterialTypeId };
            var batch = await SuggestAsync([cable, coupling], 1);
            Assert.Equal(2, batch.Count);
            Assert.Equal(single, Assert.Single(batch, row => row.MaterialKey == cable.Key));
        }

        async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(SuggestMaterial[] materials, int expectedReads)
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            var result = await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId, materials));
            Assert.Equal(expectedReads, probe.CatalogNameReads);
            return result;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HistorySuggestion_ResolvesUuidAliasAcrossTypedAndUntypedCsv(bool aliasWithoutType, bool aliasInHistory)
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvMixedUuidAlias",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var alias = Guid.NewGuid().ToString();
        var maker = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null, Aliases: [alias]));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id));
        var historyHasType = aliasInHistory != aliasWithoutType;
        var typed = await ReadCatalogCsvRowAsync(scope, seed.SetId, seed.ActTypeId, historyHasType ? "Кабель ВВГ" : "Кабель",
            aliasWithoutType ? "Север" : alias, aliasWithoutType ? makers.Id : null);
        var legacyAct = await m.Send(new CreateDocumentTypeCommand("Акт с простым CSV", "CsvUntypedMakerAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'ПростойCSV','type':'array'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, legacyAct.Id));
        var legacyLabel = historyHasType ? "Кабель" : "Кабель ВВГ";
        await BindAsync(scope, act.Id, "ПростойCSV", $"N,M\n{legacyLabel},{(aliasWithoutType ? alias : "Север")}\n",
            new() { ["Наименование"] = "N", ["Производитель"] = "M" });
        var untyped = Assert.Single(await ReadQualityMaterialsAsync(scope, act.Id));
        Assert.Equal(seed.MaterialTypeId, typed.MaterialTypeId);
        Assert.Null(untyped.MaterialTypeId);
        Assert.EndsWith($" | {alias}", (aliasWithoutType ? untyped : typed).Key, StringComparison.Ordinal);
        Assert.EndsWith(aliasWithoutType ? $" | {maker.Id}" : " | север", (aliasWithoutType ? typed : untyped).Key, StringComparison.Ordinal);
        var (previous, current) = historyHasType ? (typed, untyped) : (untyped, typed);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], cert.Id));

        Assert.Equal(cert.Id, Assert.Single(await SuggestAsync()).QualityDocumentId);
        if (aliasWithoutType)
        {
            var child = await m.Send(new CreateDocumentTypeCommand("Производители по поставкам", "CsvMixedUuidAliasChild",
                DocumentTypeKind.Composite, makers.Id, J("{'fields':[]}")));
            await m.Send(new CreateCommonDataEntryCommand("Восток", child.Id, J("{}"), CatalogScope.System, null, Aliases: [alias]));
            Assert.Empty(await SuggestAsync());
        }

        async Task<IReadOnlyList<LinkSuggestion>> SuggestAsync()
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            var result = await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId,
                [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }]));
            Assert.Equal(1, probe.CatalogNameReads);
            return result;
        }
    }

    [Theory]
    [InlineData(false, null)]
    [InlineData(true, null)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HistorySuggestion_ExactMissingUuidSurvivesAnAliasInASiblingCatalog(bool parentInHistory, bool? articleInHistory)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var parent = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvRetiredMaker",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var child = await m.Send(new CreateDocumentTypeCommand("Производители А", "CsvRetiredMakerA",
            DocumentTypeKind.Composite, parent.Id, J("{'fields':[]}")));
        var sibling = await m.Send(new CreateDocumentTypeCommand("Производители Б", "CsvRetiredMakerB",
            DocumentTypeKind.Composite, parent.Id, J("{'fields':[]}")));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(parent.Id, articleInHistory.HasValue));
        var (childAct, childType) = await CreateCatalogCsvTypesAsync(scope, child.Id, articleInHistory.HasValue);
        var retiredUuid = Guid.NewGuid().ToString();
        var article = Guid.NewGuid().ToString();
        var previous = await ReadCatalogCsvRowAsync(scope, seed.SetId, parentInHistory ? seed.ActTypeId : childAct,
            "Кабель синий", retiredUuid, article: articleInHistory == true ? article : null);
        var current = await ReadCatalogCsvRowAsync(scope, seed.SetId, parentInHistory ? childAct : seed.ActTypeId,
            "Кабель синий гибкий", retiredUuid, article: articleInHistory == false ? article : null);
        Assert.Equal(parentInHistory ? seed.MaterialTypeId : childType, previous.MaterialTypeId);
        Assert.Equal(parentInHistory ? childType : seed.MaterialTypeId, current.MaterialTypeId);
        if (articleInHistory is { } storedArticle)
        {
            Assert.EndsWith($" | {article}", (storedArticle ? previous : current).Key, StringComparison.Ordinal);
            Assert.EndsWith($" | {retiredUuid} | ", (storedArticle ? current : previous).Key, StringComparison.Ordinal);
        }
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], cert.Id));
        await AssertExactMatchAsync();
        await m.Send(new CreateCommonDataEntryCommand("Завод Б", sibling.Id, J("{}"), CatalogScope.System, null, Aliases: [retiredUuid]));
        await AssertExactMatchAsync();

        async Task AssertExactMatchAsync()
        {
            var result = Assert.Single(await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
                [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }])));
            Assert.Equal(cert.Id, result.QualityDocumentId);
            Assert.Equal(0.67, result.Score);
        }
    }

    [Fact]
    public async Task HistorySuggestion_ReadsRelatedCatalogNamesOnceForMixedBatch()
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "SingleHistoryNameRead",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var maker = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель ввг | {maker.Id}", "Кабель ВВГ", seed.MaterialTypeId),
                new("шкаф отделка | восток", "Шкаф", seed.MaterialTypeId), new("труба стальная | ", "Труба")], cert.Id));

        var typed = new SuggestMaterial("кабель | север", "Кабель") { MaterialTypeId = seed.MaterialTypeId };
        var legacy = new SuggestMaterial("ввг | север", "ВВГ");
        await AssertReadsAsync([typed], 1, 1);
        await AssertReadsAsync([legacy], 1, 1);
        await AssertReadsAsync([typed, legacy], 2, 1);
        await AssertReadsAsync([new("труба | ", "Труба"), new("муфта | ", "Муфта")], 1, 0);

        async Task AssertReadsAsync(SuggestMaterial[] materials, int expectedSuggestions, int expectedReads)
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            var result = await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId, materials));
            Assert.Equal(expectedSuggestions, result.Count);
            Assert.All(result, match => Assert.Equal(cert.Id, match.QualityDocumentId));
            Assert.Equal(expectedReads, probe.CatalogNameReads);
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

    private static async Task<(Guid Act, Guid Material)> CreateCatalogCsvTypesAsync(IServiceScope scope, Guid maker, bool includeArticle = false)
    {
        var m = M(scope);
        var material = await m.Send(new CreateDocumentTypeCommand("Исходный материал", "CsvStoredMaterial",
            DocumentTypeKind.Composite, null, J(CatalogMaterialSchema(maker, includeArticle))));
        var act = await m.Send(new CreateDocumentTypeCommand("Исходный акт", "CsvStoredAct", DocumentTypeKind.Document, null,
            J($$"""{'fields':[{'key':'Материалы','type':'array','typeId':'{{material.Id}}'}]}""")));
        return (act.Id, material.Id);
    }

    private static async Task<QualityMaterialRow> ReadCatalogCsvRowAsync(IServiceScope scope, Guid setId, Guid documentType,
        string label, string maker, Guid? referenceTarget = null, string? article = null)
    {
        var act = await M(scope).Send(new AddDocumentToSetCommand(setId, documentType));
        var column = referenceTarget is null ? "M"
            : $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{referenceTarget}}"}""";
        var mapping = new Dictionary<string, string> { ["Наименование"] = "N", ["Производитель"] = column };
        if (article is not null) mapping.Add("Артикул", "A");
        await BindAsync(scope, act.Id, "Материалы", $"N,M,A\n{label},{maker},{article}\n", mapping);
        return Assert.Single(await ReadQualityMaterialsAsync(scope, act.Id));
    }

    private static string CatalogMaterialSchema(Guid maker, bool includeArticle = false) => $$"""
        {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
          {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},{{(includeArticle ? "{'key':'Артикул','type':'string','tags':['identity:3','nomenclature.article']}," : "")}}
          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
        """;
}
