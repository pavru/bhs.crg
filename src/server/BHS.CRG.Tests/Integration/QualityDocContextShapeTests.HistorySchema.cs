using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using Mediator;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using static BHS.CRG.Application.QualityDocs.SuggestLinksFromHistoryHandler;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public void HistorySuggestion_StopsReadingRowsAfterTheFirstCompatibleCandidate()
    {
        const int batchSize = 400;
        var history = new CountedIndexRows(batchSize);
        var index = new RowIndex<int>(history);
        var values = index.Index(row => new[] { (Slot: 0, Value: 1), (Slot: 1, Value: row == 0 ? 2 : 1) });
        var readsBeforeSearching = history.Reads;
        RowFilter[] fields = [new(values[(0, 1)]), new(values[(1, 1)])];

        for (var probe = 0; probe < batchSize; probe++)
            Assert.Equal(1, index.Find(fields).First());

        Assert.Equal(batchSize, history.Reads - readsBeforeSearching);
    }

    private sealed class CountedIndexRows(int size) : IReadOnlyList<int>
    {
        public int Count => size;
        public int Reads { get; private set; }
        public int this[int index]
        {
            get
            {
                Reads++;
                return index;
            }
        }

        public IEnumerator<int> GetEnumerator() => Enumerable.Range(0, Count).Select(index => this[index]).GetEnumerator();

        System.Collections.IEnumerator System.Collections.IEnumerable.GetEnumerator() => GetEnumerator();
    }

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
    public async Task HistorySuggestion_IgnoresDeclaredUnitUuidsEvenAfterTheOldCardIsRemoved()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Классификатор упаковок", "PackageCodes",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var first = await m.Send(new CreateCommonDataEntryCommand("Штука", units.Id, J("{}"), CatalogScope.System, null));
        var current = await m.Send(new CreateCommonDataEntryCommand("Упаковка", units.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, $$"""
            {'tags':['role.nomenclature'],'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Мера','type':'complex','typeId':'{{units.Id}}','tags':['identity:2','nomenclature.unit']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-КАБЕЛЬ");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 изделие | {first.Id}"), new("b25 изделие | штука")], certificate.Id));

        var currentKeys = new[] { $"a17 | {current.Id}", $"b25 | {current.Id}", $"x99 | {current.Id}" };
        var before = await ReadHistoryAsync(scope, seed.SetId, currentKeys);
        Assert.Equal(currentKeys.Take(2), before.Select(match => match.MaterialKey));
        Assert.All(before, match => Assert.Equal(certificate.Id, match.QualityDocumentId));
        await m.Send(new DeleteCommonDataEntryCommand(first.Id));
        Assert.Equal(before, await ReadHistoryAsync(scope, seed.SetId, currentKeys));
    }

    [Fact]
    public async Task HistorySuggestion_DoesNotLetTwoPossibleUnitNamesConfirmEachOtherAsReferences()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var packages = await m.Send(new CreateDocumentTypeCommand("Упаковки", "HistoryPackageKind",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var sets = await m.Send(new CreateDocumentTypeCommand("Комплектность", "HistoryPackageContents",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var package = await m.Send(new CreateCommonDataEntryCommand("Штука", packages.Id, J("{}"), CatalogScope.System, null));
        var contents = await m.Send(new CreateCommonDataEntryCommand("Комплект", sets.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, """
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Упаковка','title':'Единица измерения','type':'string','tags':['identity:2']},
              {'key':'Комплектность','title':'Единица измерения','type':'string','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new CreateDocumentTypeCommand("Материал со ссылками", "HistoryPackageMaterial",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Упаковка','type':'complex','typeId':'{{packages.Id}}','tags':['identity:2']},
                  {'key':'Комплектность','type':'complex','typeId':'{{sets.Id}}','tags':['identity:3']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-УПАКОВКА");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("a17 изделие | штука | комплект"), new($"b25 изделие | {package.Id} | {contents.Id}")], certificate.Id));
        var matched = $"b25 | {package.Id} | {contents.Id}";
        var result = Assert.Single(await ReadHistoryAsync(scope, seed.SetId, $"a17 | {package.Id} | {contents.Id}", matched));
        Assert.Equal(matched, result.MaterialKey);
        Assert.Equal(certificate.Id, result.QualityDocumentId);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_ReadsNamesOnlyForProbesWithoutExactCoverage(bool inherited)
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "HistoryNameReadMakers",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Наименование','type':'string'}]}")));
        var makerData = J("{}");
        if (inherited)
        {
            var owner = await m.Send(new CreateCommonDataEntryCommand("Базовая карточка", makers.Id,
                J("{'Наименование':'Север'}"), CatalogScope.System, null));
            makerData = J($$"""{'_baseRef':'{{owner.Id}}'}""");
        }
        var maker = await m.Send(new CreateCommonDataEntryCommand(inherited ? " " : "Север", makers.Id, makerData, CatalogScope.System, null));
        var seed = await SeedAsync(scope, $$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makers.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-СЕВЕР");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 изделие | {maker.Id}"), new("b25 изделие | север"), new("b26 изделие | север")], certificate.Id));

        Assert.Equal(1, await ReadAsync("a17"));
        Assert.Equal(inherited ? 4 : 2, await ReadAsync("a17", "b25", "b26"));

        async Task<int> ReadAsync(params string[] articles)
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            var result = await ReadHistoryAsync(reader, seed.SetId, articles.Select(article => $"{article} | {maker.Id}").ToArray());
            Assert.Equal(articles.Length, result.Count);
            Assert.All(result, match => Assert.Equal(certificate.Id, match.QualityDocumentId));
            return probe.CatalogReads;
        }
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
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var index = new HistoryCandidateIndex(unrelated.Append(exact).Append(compatible).ToArray(), names);
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(i => index.Find(Evidence($"запрос {i}", sameReference)).Length));
        Assert.Same(compatible, Assert.Single(index.Find(Evidence("общая форма", sameReference))));

        var distinctReferences = Enumerable.Range(0, batchSize).Select(_ => new HistoryRow(documentId, Evidence("", Guid.NewGuid())));
        var referenceIndex = new HistoryCandidateIndex(distinctReferences.ToArray(), names);
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(_ => referenceIndex.Find(Evidence("", differentReference)).Length));

        static KeyEvidence Evidence(string required, Guid id, string? literal = null) => new([], new() { [2] = id },
            new() { [0] = ["кабель"] }, literal is null ? [] : new() { [1] = literal }, required);
    }

    [Fact]
    public void HistorySuggestion_BatchSkipsDifferentTextUuidsButKeepsEmptyComponents()
    {
        const int batchSize = 400;
        var makerId = Guid.NewGuid();
        var documentId = Guid.NewGuid();
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var unrelated = Enumerable.Range(0, batchSize).Select(_ => Row(Guid.NewGuid().ToString())).ToArray();
        var ordinaryText = Row("артикул без UUID");
        var uuid = Guid.NewGuid().ToString();
        var exact = Row(uuid);
        var empty = Row("");
        var index = new HistoryCandidateIndex([.. unrelated, ordinaryText, exact], names);
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(_ => index.Find(Row(Guid.NewGuid().ToString()).Evidence).Length));

        var withEmpty = new HistoryCandidateIndex([.. unrelated, ordinaryText, exact, empty], names);
        Assert.Same(empty, Assert.Single(withEmpty.Find(exact.Evidence)));
        var withUuid = new HistoryCandidateIndex([ordinaryText, exact, empty], names);
        Assert.Same(exact, Assert.Single(withUuid.Find(empty.Evidence)));

        HistoryRow Row(string article) => new(documentId, new([article, "кабель", makerId.ToString()], new() { [2] = makerId },
            new() { [1] = ["кабель"] }, Guid.TryParse(article, out _) ? new() { [0] = article } : [], ""));
    }

    [Fact]
    public void HistorySuggestion_NameMatchDoesNotScanConflictingReferencesInAnotherSlot()
    {
        const int batchSize = 400;
        var documentId = Guid.NewGuid();
        var model = Guid.NewGuid();
        var maker = Guid.NewGuid();
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>> { [new(1, model, null)] = new HashSet<string> { "муфта" } };
        var legacy = Enumerable.Range(0, batchSize).Select(_ => new HistoryRow(documentId, OldName(Guid.NewGuid()))).ToArray();
        var references = Enumerable.Range(0, batchSize).Select(_ => new HistoryRow(documentId, Reference(Guid.NewGuid()))).ToArray();
        var matchingName = new HistoryRow(documentId, OldName(maker));
        var matchingRef = new HistoryRow(documentId, Reference(maker));
        var nameIndex = new HistoryCandidateIndex([.. legacy, matchingName], names);
        var referenceIndex = new HistoryCandidateIndex([.. references, matchingRef], names);
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(_ => nameIndex.Find(Reference(Guid.NewGuid())).Length));
        Assert.Equal(0, Enumerable.Range(0, batchSize).Sum(_ => referenceIndex.Find(OldName(Guid.NewGuid())).Length));
        Assert.Same(matchingName, Assert.Single(nameIndex.Find(Reference(maker))));
        Assert.Same(matchingRef, Assert.Single(referenceIndex.Find(OldName(maker))));

        KeyEvidence Reference(Guid manufacturer) => new(["кабель", "", ""], new() { [1] = model, [2] = manufacturer },
            new() { [0] = ["кабель"] }, [], "");
        static KeyEvidence OldName(Guid manufacturer) => new(["кабель", "муфта", ""], new() { [2] = manufacturer },
            new() { [0] = ["кабель"] }, [], "");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void HistorySuggestion_NameMatchSkipsConflictingConfirmedArticles(bool oldNameInHistory)
    {
        var manufacturers = Type("Производители", "{'fields':[]}");
        var numbers = Type("Артикулы", "{'fields':[]}");
        var commonFields = $$"""
            {'key':'Наименование','type':'string','tags':['identity:1']},
            {'key':'Производитель','type':'complex','typeId':'{{manufacturers.Id}}','tags':['identity:2']},
            {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}
            """;
        var material = Type("Кабель", $$"""
            {'fields':[{{commonFields}},{'key':'Артикул','type':'string','tags':['identity:3','nomenclature.article']}]}
            """);
        var original = new MaterialLinkSnapshotBuilder([manufacturers, material]);
        var other = Type("Фурнитура", $$"""
            {'fields':[{{commonFields}},{'key':'Артикул','type':'complex','typeId':'{{numbers.Id}}','tags':['identity:3']}]}
            """);
        DocumentType[] types = [manufacturers, numbers, material, other];
        var maker = Guid.NewGuid();
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, new HashSet<Guid>()),
            types.ToDictionary(type => type.Id), new HashSet<Guid>(), new Dictionary<Guid, Guid> { [maker] = manufacturers.Id });
        Assert.Contains(2, schema.Slots.Mixed);
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>
        {
            [new(1, maker, null)] = new HashSet<string> { "север" },
            [new(1, maker, manufacturers.Id)] = new HashSet<string> { "север" },
        };
        var document = Guid.NewGuid();

        var historical = Enumerable.Range(0, 400).Select(_ => Row(Guid.NewGuid().ToString(), saved: true)).ToArray();
        var probes = Enumerable.Range(0, 400).Select(_ => Row(Guid.NewGuid().ToString(), saved: false)).ToArray();
        Assert.All(historical, row => Assert.True(row.Evidence.Roles?.ConfirmsArticle(2)));
        var index = new HistoryCandidateIndex(historical, names, schema);
        Assert.Equal(0, probes.Sum(probe => index.Find(probe.Evidence).Length));

        var article = Guid.NewGuid().ToString();
        var matching = Row(article, saved: true);
        var empty = Row("", saved: true);
        var withControls = new HistoryCandidateIndex([.. historical, matching, empty], names, schema);
        Assert.Equal([matching, empty], withControls.Find(Row(article, saved: false).Evidence));

        HistoryRow Row(string value, bool saved)
        {
            var key = IdentityKey.From(["кабель", saved == oldNameInHistory ? "север" : maker.ToString(), value]);
            return new(document, ReadEvidence(key, schema, original.Capture(key, saved ? null : material.Id)));
        }

        static DocumentType Type(string name, string fields) => DocumentType.Create(name, name, DocumentTypeKind.Composite,
            null, J(fields), TypeOwner.Core, TypeVisibility.Shared);
    }

    [Theory]
    [InlineData(false, false, false, false, false)]
    [InlineData(true, false, false, false, false)]
    [InlineData(true, true, false, false, false)]
    [InlineData(true, true, true, false, false)]
    [InlineData(true, false, false, true, false)]
    [InlineData(false, false, false, true, true)]
    public void HistorySuggestion_NameMatchSkipsConflictingTextUuidsInBothDirections(bool mixed, bool distinguishByReferenceType,
        bool referenceIsUnit, bool explicitType, bool removedTextField)
    {
        const int batchSize = 400;
        var documentId = Guid.NewGuid();
        var maker = Guid.NewGuid();
        var makerType = Type("Производители", "{'fields':[]}");
        var articleType = Type("Номера", "{'fields':[]}");
        var cableDirectory = Type(referenceIsUnit ? "Справочник единиц кабеля" : "Цвета кабелей", "{'fields':[]}");
        var accessoryDirectory = Type(referenceIsUnit ? "Справочник единиц фурнитуры" : "Цвета фурнитуры", "{'fields':[]}");
        var savedValue = Guid.NewGuid();
        var requestedValue = referenceIsUnit ? Guid.NewGuid() : savedValue;
        var cableField = distinguishByReferenceType
            ? DistinguishingReference(cableDirectory.Id) : ",{'key':'Цвет','type':'string','tags':['identity:4']}";
        var accessoryField = distinguishByReferenceType ? DistinguishingReference(accessoryDirectory.Id) : "";
        const string textNumber = ",{'key':'Номер','type':'string','tags':['identity:3']}";
        var cableNumber = removedTextField ? "" : textNumber;
        var accessoryNumber = removedTextField ? textNumber
            : $$""",{'key':'Номер','type':'complex','typeId':'{{articleType.Id}}','tags':['identity:3']}""";
        var cable = Type("Кабель", $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makerType.Id}}','tags':['identity:2']}{{cableNumber}}{{cableField}},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var accessory = Type("Фурнитура", $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makerType.Id}}','tags':['identity:2']}{{accessoryNumber}}{{accessoryField}},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        DocumentType[] types = mixed || removedTextField
            ? [makerType, articleType, cableDirectory, accessoryDirectory, cable, accessory] : [makerType, cable];
        var unitTypes = CoreDirectories.KnownUnitTypes(types);
        if (referenceIsUnit) Assert.True(unitTypes.SetEquals([cableDirectory.Id, accessoryDirectory.Id]));
        var cards = new Dictionary<Guid, Guid> { [maker] = makerType.Id, [savedValue] = cableDirectory.Id };
        cards[requestedValue] = cableDirectory.Id;
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, unitTypes),
            types.ToDictionary(type => type.Id), unitTypes, cards);
        Assert.Equal(mixed, schema.Slots.Mixed.Contains(2));
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>
        {
            [new(1, maker, explicitType ? makerType.Id : null)] = new HashSet<string> { "север" },
        };
        var legacy = Enumerable.Range(0, batchSize).Select(_ => Row(Guid.NewGuid().ToString(), oldName: true)).ToArray();
        var current = Enumerable.Range(0, batchSize).Select(_ => Row(Guid.NewGuid().ToString(), oldName: false)).ToArray();
        Assert.All(legacy.Concat(current), row =>
        {
            Assert.Equal(row.Evidence.SourceParts[2], row.Evidence.Literals[2]);
            if (referenceIsUnit)
            {
                Assert.Empty(row.Evidence.Parts[3]);
                Assert.Null(row.Evidence.NameAt(3));
                Assert.False(row.Evidence.References.ContainsKey(3));
            }
            else if (distinguishByReferenceType) Assert.Equal(savedValue, row.Evidence.References[3]);
        });
        // Неизвестный тип обычной ссылки проверяет кэш при тех же заполненных позициях.
        var unknown = Guid.NewGuid().ToString();
        var nameIndex = new HistoryCandidateIndex(distinguishByReferenceType && !referenceIsUnit
            ? [Row(Guid.NewGuid().ToString(), oldName: true, unknown), .. legacy] : legacy, names, schema);
        var referenceIndex = new HistoryCandidateIndex(distinguishByReferenceType && !referenceIsUnit
            ? [Row(Guid.NewGuid().ToString(), oldName: false, unknown), .. current] : current, names, schema);
        Assert.Equal(0, current.Sum(row => nameIndex.Find(row.Evidence).Length));
        Assert.Equal(0, legacy.Sum(row => referenceIndex.Find(row.Evidence).Length));

        var article = Guid.NewGuid().ToString();
        var sameName = Row(article, oldName: true);
        var sameReference = Row(article, oldName: false);
        var emptyName = Row("", oldName: true);
        var emptyReference = Row("", oldName: false);
        var nameWithMatch = new HistoryCandidateIndex([.. legacy, sameName, emptyName], names, schema);
        var referenceWithMatch = new HistoryCandidateIndex([.. current, sameReference, emptyReference], names, schema);
        Assert.Equal([sameName, emptyName], nameWithMatch.Find(sameReference.Evidence));
        Assert.Equal([sameReference, emptyReference], referenceWithMatch.Find(sameName.Evidence));

        if (mixed && !explicitType)
        {
            // Без различающего поля допустимы обе схемы.
            var unresolvedReference = Row(Guid.NewGuid().ToString(), oldName: false, distinguishingValue: "");
            var resolvedName = new HistoryCandidateIndex([sameName], names, schema);
            var unresolved = new HistoryCandidateIndex([unresolvedReference], names, schema);
            Assert.Same(sameName, Assert.Single(resolvedName.Find(unresolvedReference.Evidence)));
            Assert.Same(unresolvedReference, Assert.Single(unresolved.Find(sameName.Evidence)));
        }

        HistoryRow Row(string value, bool oldName, string? distinguishingValue = null)
        {
            var defaultValue = distinguishByReferenceType ? (oldName ? savedValue : requestedValue).ToString() : "красный";
            return new(documentId, ReadEvidence(IdentityKey.From(["кабель", oldName ? "север" : maker.ToString(), value,
                distinguishingValue ?? defaultValue]), schema, explicitType ? new(cable.Id, null) : null));
        }

        string DistinguishingReference(Guid typeId) =>
            $$""",{'key':'{{(referenceIsUnit ? "Единица" : "Цвет")}}','type':'complex','typeId':'{{typeId}}','tags':['identity:4']}""";

        static DocumentType Type(string name, string fields) => DocumentType.Create(name, name, DocumentTypeKind.Composite,
            null, J(fields), TypeOwner.Core, TypeVisibility.Shared);
    }
}
