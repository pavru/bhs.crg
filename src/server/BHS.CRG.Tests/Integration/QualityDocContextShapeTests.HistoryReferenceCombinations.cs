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
    [InlineData(false, false, false, "reference")]
    [InlineData(false, true, false, "reference")]
    [InlineData(true, false, false, "reference")]
    [InlineData(true, true, false, "reference")]
    [InlineData(false, false, true, "reference")]
    [InlineData(false, true, true, "reference")]
    [InlineData(true, false, true, "reference")]
    [InlineData(true, true, true, "reference")]
    [InlineData(false, false, false, "unit")]
    [InlineData(false, true, false, "unit")]
    [InlineData(true, false, false, "unit")]
    [InlineData(true, true, false, "unit")]
    [InlineData(false, true, false, "foreignUnit")]
    [InlineData(true, false, false, "foreignUnit")]
    public async Task HistorySuggestion_KeepsOriginalUuidWhileResolvingAnotherName(
        bool parentInHistory, bool nameInHistory, bool unit, string aliasKind)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await CreateCatalogAsync("Справочник производителей");
        var compatibleTargets = aliasKind != "foreignUnit";
        var child = await CreateCatalogAsync("Производители оборудования", compatibleTargets ? makers : null);
        var sibling = await CreateCatalogAsync("Производители крепежа", makers);
        var aliasType = aliasKind == "reference" ? sibling
            : (await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
                DocumentTypeKind.Composite, sibling, J("{'fields':[]}")))).Id;
        var directory = await CreateCatalogAsync(unit ? "Общий справочник" : "Поставщики");
        var cardType = unit ? (await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, directory, J("{'fields':[]}")))).Id : directory;
        var cardName = unit ? "Метр" : "Север";
        var card = await m.Send(new CreateCommonDataEntryCommand(cardName, cardType, J("{}"), CatalogScope.System, null));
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
        var normalizedName = cardName.ToLowerInvariant();
        Assert.Equal($"кабель синий | {retired} | {(nameInHistory ? normalizedName : card.Id.ToString())} | {article}", previous.Key);
        Assert.Equal($"кабель синий гибкий | {retired} | {(nameInHistory ? card.Id.ToString() : normalizedName)} | ", current.Key);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], certificate.Id));
        await AssertSuggestionAsync();
        await m.Send(new CreateCommonDataEntryCommand("Исторический алиас", aliasType, J("{}"), CatalogScope.System, null, Aliases: [retired]));
        await AssertSuggestionAsync();
        var otherBranch = await CreateCatalogAsync("Дочерний справочник", directory);
        await m.Send(new CreateCommonDataEntryCommand(cardName, otherBranch, J("{}"), CatalogScope.System, null));
        Assert.Empty(await SuggestAsync());

        async Task<Guid> CreateCatalogAsync(string name, Guid? parent = null) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, parent, J("{'fields':[]}")))).Id;

        string Schema(Guid maker) => $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},
              {'key':'Справочная запись','type':'complex','typeId':'{{directory}}','tags':['identity:3']},
              {'key':'Артикул','type':'string','tags':['identity:4','nomenclature.article']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;

        async Task<QualityMaterialRow> ReadRowAsync(Guid documentType, string label, bool cardAsName, string sku)
        {
            var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, documentType));
            var cardColumn = cardAsName ? "S" : $$"""@@ref:{"strategy":"Name","column":"S","typeId":"{{cardType}}"}""";
            await BindAsync(scope, document.Id, "Материалы", $"N,M,S,A\n{label},{retired},{cardName},{sku}\n", new()
            {
                ["Наименование"] = "N", ["Производитель"] = "M", ["Справочная запись"] = cardColumn, ["Артикул"] = "A",
            });
            return Assert.Single(await ReadQualityMaterialsAsync(scope, document.Id));
        }

        async Task AssertSuggestionAsync()
        {
            var suggestions = await SuggestAsync();
            if (!compatibleTargets)
            {
                Assert.Empty(suggestions);
                return;
            }
            var result = Assert.Single(suggestions);
            Assert.Equal(certificate.Id, result.QualityDocumentId);
            Assert.Equal(0.67, result.Score);
        }

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync() => m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }])).AsTask();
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
    public async Task HistorySuggestion_DistinguishesResolvedUuidAliasesWithAndWithoutHyphens(
        bool hyphensInHistory, bool oldSupplierName, bool deleteHistoryType)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await CreateCatalogAsync("Производители");
        var suppliers = await CreateCatalogAsync("Поставщики");
        var supplier = await m.Send(new CreateCommonDataEntryCommand("Север", suppliers, J("{}"), CatalogScope.System, null));
        var materialSchema = $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makers}}','tags':['identity:2']},
              {'key':'Поставщик','type':'complex','typeId':'{{suppliers}}','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;
        var seed = await SeedAsync(scope, materialSchema);
        var retired = Guid.NewGuid();
        var withHyphens = retired.ToString("D");
        var withoutHyphens = retired.ToString("N");
        var previousUuid = hyphensInHistory ? withHyphens : withoutHyphens;
        var currentUuid = hyphensInHistory ? withoutHyphens : withHyphens;
        var previousSupplier = oldSupplierName ? "Север" : supplier.Id.ToString();
        var currentLabel = oldSupplierName ? "Кабель синий гибкий" : "Синий кабель";
        var previous = await ReadRowAsync("Кабель синий", previousUuid, previousSupplier);
        Assert.Equal($"кабель синий | {previousUuid} | {previousSupplier.ToLowerInvariant()}", previous.Key);
        Assert.Equal(seed.MaterialTypeId, previous.MaterialTypeId);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(previous.Key, previous.Label, previous.MaterialTypeId)], certificate.Id));
        if (deleteHistoryType)
        {
            var replacement = await m.Send(new CreateDocumentTypeCommand("Новый тип материала", $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, null, J(materialSchema)));
            await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId,
                J($$"""{'fields':[{'key':'Материалы','type':'array','typeId':'{{replacement.Id}}'}]}""")));
            await m.Send(new DeleteDocumentTypeCommand(seed.MaterialTypeId));
        }
        var current = await ReadRowAsync(currentLabel, currentUuid, supplier.Id.ToString());
        Assert.Equal($"{currentLabel.ToLowerInvariant()} | {currentUuid} | {supplier.Id}", current.Key);
        Assert.Equal(deleteHistoryType, current.MaterialTypeId != previous.MaterialTypeId);

        await AssertSharedSuggestionAsync();
        await m.Send(new CreateCommonDataEntryCommand("Первый производитель", makers, J("{}"),
            CatalogScope.System, null, Aliases: [withoutHyphens]));
        await AssertSharedSuggestionAsync();

        await m.Send(new CreateCommonDataEntryCommand("Второй производитель", makers, J("{}"),
            CatalogScope.System, null, Aliases: [withHyphens]));
        Assert.Empty(await SuggestAsync());
        await m.Send(new CreateCommonDataEntryCommand("Третий производитель", makers, J("{}"),
            CatalogScope.System, null, Aliases: [withoutHyphens]));
        Assert.Empty(await SuggestAsync());

        async Task AssertSharedSuggestionAsync()
        {
            var shared = Assert.Single(await SuggestAsync());
            Assert.Equal(certificate.Id, shared.QualityDocumentId);
            Assert.Equal(oldSupplierName ? 0.67 : 1, shared.Score);
        }

        async Task<Guid> CreateCatalogAsync(string name) =>
            (await m.Send(new CreateDocumentTypeCommand(name, $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, null, J("{'fields':[]}")))).Id;

        async Task<QualityMaterialRow> ReadRowAsync(string label, string manufacturer, string supplierValue)
        {
            var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            await BindAsync(scope, document.Id, "Материалы", $"N,M,S\n{label},{manufacturer},{supplierValue}\n", new()
            {
                ["Наименование"] = "N", ["Производитель"] = "M", ["Поставщик"] = "S",
            });
            return Assert.Single(await ReadQualityMaterialsAsync(scope, document.Id));
        }

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync() => m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }])).AsTask();
    }

    [Theory]
    [InlineData(false, false, "Поставщик")]
    [InlineData(false, true, "Поставщик")]
    [InlineData(true, false, "Поставщик")]
    [InlineData(true, true, "Поставщик")]
    [InlineData(false, false, "Артикул")]
    [InlineData(false, true, "Артикул")]
    [InlineData(true, false, "Артикул")]
    [InlineData(true, true, "Артикул")]
    [InlineData(false, false, "Номер")]
    [InlineData(false, true, "Номер")]
    [InlineData(true, false, "Номер")]
    [InlineData(true, true, "Номер")]
    public void HistorySuggestion_OriginalUuidIndexSkipsDifferentStableValues(bool aliasInHistory, bool typed, string differingField)
    {
        const int batchSize = 400;
        var makers = CatalogType("Производители", "{'fields':[]}");
        var child = DocumentType.Create("Оборудование", "Equipment", DocumentTypeKind.Composite, makers.Id, J("{'fields':[]}"),
            TypeOwner.Core, TypeVisibility.Shared);
        var suppliers = CatalogType("Поставщики", "{'fields':[]}");
        var differentSuppliers = differingField == "Поставщик";
        var literalField = differingField == "Номер" ? "Номер" : "Артикул";
        var literalTag = differingField == "Номер" ? "" : ",'nomenclature.article'";
        var parentProduct = CatalogType("Материал без уточнения", Schema(makers.Id));
        var childProduct = CatalogType("Материал оборудования", Schema(child.Id));
        DocumentType[] types = [makers, child, suppliers, parentProduct, childProduct];
        var retired = Guid.NewGuid();
        var resolved = Guid.NewGuid();
        var historySuppliers = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var probeSuppliers = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var commonSupplier = Guid.NewGuid();
        var referenceTypes = historySuppliers.Concat(probeSuppliers).ToDictionary(id => id, _ => suppliers.Id);
        referenceTypes.Add(resolved, makers.Id);
        referenceTypes.Add(commonSupplier, suppliers.Id);
        var units = new HashSet<Guid>();
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, units), types.ToDictionary(type => type.Id),
            units, referenceTypes);
        var roles = new MaterialLinkSnapshotBuilder(types);
        var history = historySuppliers.Select((supplier, i) => new HistoryRow(Guid.NewGuid(),
            Evidence(differentSuppliers ? supplier : commonSupplier, i, true, Guid.NewGuid().ToString()))).ToArray();
        var probes = probeSuppliers.Select((supplier, i) => Evidence(differentSuppliers ? supplier : commonSupplier, i, false,
            differentSuppliers ? "" : Guid.NewGuid().ToString())).ToArray();
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var index = new HistoryCandidateIndex(history, names, schema);

        Assert.Equal(0, probes.Sum(probe => index.Find(probe).Length));
        if (differentSuppliers)
        {
            Assert.Same(history[0], Assert.Single(index.Find(Evidence(historySuppliers[0], 0, false, ""))));
            var otherSupplierAlias = Evidence(probeSuppliers[0], 0, false, "");
            otherSupplierAlias = otherSupplierAlias with
            {
                OriginalReferences = otherSupplierAlias.OriginalReferences.Append(new(2, historySuppliers[0])).ToDictionary(),
            };
            Assert.Same(history[0], Assert.Single(index.Find(otherSupplierAlias)));
        }
        else
        {
            var sameValue = Evidence(commonSupplier, 0, false, history[0].Evidence.Literals[3]);
            Assert.Same(history[0], Assert.Single(index.Find(sameValue)));
            var empty = new HistoryRow(Guid.NewGuid(), Evidence(commonSupplier, batchSize, true, ""));
            var withEmpty = new HistoryCandidateIndex([.. history, empty], names, schema);
            Assert.Same(empty, Assert.Single(withEmpty.Find(probes[0])));
        }

        string Schema(Guid maker) => $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},
              {'key':'Поставщик','type':'complex','typeId':'{{suppliers.Id}}','tags':['identity:3']},
              {'key':'{{literalField}}','type':'string','tags':['identity:4'{{literalTag}}]},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;

        KeyEvidence Evidence(Guid supplier, int index, bool saved, string literal)
        {
            var alias = aliasInHistory == saved;
            var key = $"кабель {(saved ? "поставка" : "запрос")} {index} | {(alias ? resolved : retired)} | {supplier} | {literal}";
            var type = alias ? parentProduct.Id : childProduct.Id;
            var evidence = ReadEvidence(key, schema, roles.Capture(key, typed ? type : null));
            return alias ? evidence with { OriginalReferences = new Dictionary<int, Guid> { [1] = retired } } : evidence;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void HistorySuggestion_OriginalUuidIndexUsesAnotherReferenceToRecognizeField(bool aliasInHistory, bool supplierReference)
    {
        const int batchSize = 400;
        var makers = CatalogType("Производители", "{'fields':[]}");
        var child = DocumentType.Create("Оборудование", "Equipment", DocumentTypeKind.Composite, makers.Id, J("{'fields':[]}"),
            TypeOwner.Core, TypeVisibility.Shared);
        var cableForms = CatalogType("Формы кабеля", "{'fields':[]}");
        var otherForms = CatalogType("Формы фурнитуры", "{'fields':[]}");
        var directory = CatalogType(supplierReference ? "Поставщики" : "Справочник номеров", "{'fields':[]}");
        var field = supplierReference ? "Поставщик" : "Номер";
        var textField = $$"""{'key':'{{field}}','type':'string','tags':['identity:3']}""";
        var referenceField = $$"""{'key':'{{field}}','type':'complex','typeId':'{{directory.Id}}','tags':['identity:3']}""";
        var cableField = supplierReference ? referenceField : textField;
        var cable = CatalogType("Кабель", Schema(makers.Id, cableForms.Id, cableField));
        var narrowCable = CatalogType("Кабель оборудования", Schema(child.Id, cableForms.Id, cableField));
        var fitting = CatalogType("Фурнитура", Schema(makers.Id, otherForms.Id, supplierReference ? textField : referenceField));
        DocumentType[] types = [makers, child, cableForms, otherForms, directory, cable, narrowCable, fitting];
        var retired = Guid.NewGuid();
        var resolved = Guid.NewGuid();
        var form = Guid.NewGuid();
        var units = new HashSet<Guid>();
        var historyValues = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var probeValues = Enumerable.Range(0, batchSize).Select(_ => Guid.NewGuid()).ToArray();
        var referenceTypes = new Dictionary<Guid, Guid> { [resolved] = makers.Id, [form] = cableForms.Id };
        if (supplierReference)
            foreach (var id in historyValues.Concat(probeValues)) referenceTypes.Add(id, directory.Id);
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, units), types.ToDictionary(type => type.Id),
            units, referenceTypes);
        Assert.Contains(2, schema.Slots.Mixed);

        var history = historyValues.Select((id, i) => Row(i, aliasInHistory, id.ToString())).ToArray();
        var probes = probeValues.Select((id, i) => Row(i, !aliasInHistory, id.ToString())).ToArray();
        Assert.All(history.Concat(probes), row =>
        {
            if (supplierReference) Assert.Equal(Guid.Parse(row.Evidence.SourceParts[2]), row.Evidence.References[2]);
            else Assert.Equal(row.Evidence.SourceParts[2], row.Evidence.Literals[2]);
            Assert.Equal(form, row.Evidence.References[3]);
        });
        Assert.All(aliasInHistory ? history : probes, row => Assert.Null(row.Evidence.MaterialTypeId));
        var names = new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>();
        var index = new HistoryCandidateIndex(history, names, schema);

        Assert.Equal(0, probes.Sum(probe => index.Find(probe.Evidence).Length));
        var same = Row(batchSize, !aliasInHistory, historyValues[0].ToString());
        Assert.Same(history[0], Assert.Single(index.Find(same.Evidence)));
        var empty = Row(batchSize, aliasInHistory, "");
        var withEmpty = new HistoryCandidateIndex([.. history, empty], names, schema);
        Assert.Same(empty, Assert.Single(withEmpty.Find(probes[0].Evidence)));

        static string Schema(Guid maker, Guid formType, string field) => $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{maker}}','tags':['identity:2']},
              {{field}},
              {'key':'Форма','type':'complex','typeId':'{{formType}}','tags':['identity:4']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;

        HistoryRow Row(int index, bool alias, string value)
        {
            string[] source = [$"кабель {(alias ? "широкий" : "узкий")} {index}", retired.ToString(), value, form.ToString()];
            var key = IdentityKey.From([source[0], (alias ? resolved : retired).ToString(), value, source[3]]);
            var evidence = ReadEvidence(key, schema, alias ? null : new(narrowCable.Id, null));
            if (alias)
                evidence = evidence with { SourceParts = source, OriginalReferences = new Dictionary<int, Guid> { [1] = retired } };
            return new(Guid.NewGuid(), evidence);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public void HistorySuggestion_OriginalUuidIndexSkipsAliasesResolvedToDifferentManufacturers(
        bool hyphensInHistory, bool supplierAlias)
    {
        var makers = CatalogType("Производители", "{'fields':[]}");
        var suppliers = CatalogType("Поставщики", "{'fields':[]}");
        var product = CatalogType("Кабель", $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makers.Id}}','tags':['identity:2']},
              {'key':'Поставщик','type':'complex','typeId':'{{suppliers.Id}}','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var retiredMaker = Guid.NewGuid();
        var firstMaker = Guid.NewGuid();
        var secondMaker = Guid.NewGuid();
        var supplier = Guid.NewGuid();
        var retiredSupplier = Guid.NewGuid();
        DocumentType[] types = [makers, suppliers, product];
        var noUnits = new HashSet<Guid>();
        var schema = new ReferenceEvidence(MaterialIdentity.HistorySlotsOf(types, noUnits), types.ToDictionary(type => type.Id),
            noUnits, new Dictionary<Guid, Guid> { [firstMaker] = makers.Id, [secondMaker] = makers.Id, [supplier] = suppliers.Id });
        var history = Enumerable.Range(0, 400).Select(i => new HistoryRow(Guid.NewGuid(), Evidence(i, true, firstMaker))).ToArray();
        var probes = Enumerable.Range(0, 400).Select(i => Evidence(i, false, secondMaker)).ToArray();
        var index = new HistoryCandidateIndex(history, new Dictionary<QualityReferenceNameKey, IReadOnlySet<string>>(), schema);

        Assert.Equal(0, probes.Sum(probe => index.Find(probe).Length));
        Assert.Equal(history, index.Find(Evidence(0, false, retiredMaker)));

        KeyEvidence Evidence(int index, bool saved, Guid manufacturer)
        {
            var supplierValue = supplierAlias && !saved ? retiredSupplier : supplier;
            var label = $"кабель {(saved ? "поставка" : "запрос")} {index}";
            var evidence = ReadEvidence(IdentityKey.From([label, manufacturer.ToString(), supplierValue.ToString()]),
                schema, new(product.Id, null));
            var aliases = new Dictionary<int, Guid>();
            if (manufacturer != retiredMaker) aliases.Add(1, retiredMaker);
            if (supplierAlias && saved) aliases.Add(2, retiredSupplier);
            return evidence with
            {
                SourceParts = [label, retiredMaker.ToString(hyphensInHistory == saved ? "D" : "N"),
                    (supplierAlias ? retiredSupplier : supplier).ToString()],
                OriginalReferences = aliases,
            };
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_OtherUuidSpellingWithDifferentArticleDoesNotReadNames(bool hyphensInHistory)
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", $"HC{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var seed = await SeedAsync(scope, CatalogMaterialSchema(makers.Id, includeArticle: true));
        var local = await AddCertAsync(scope, seed.CertTypeId, "Паспорт комплекта");
        var other = await AddCertAsync(scope, seed.CertTypeId, "Паспорт другого артикула");
        var retired = Guid.NewGuid();
        var storedSpelling = retired.ToString(hyphensInHistory ? "D" : "N");
        var otherSpelling = retired.ToString(hyphensInHistory ? "N" : "D");
        var article = Guid.NewGuid();
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель синий | {storedSpelling} | {article}", "Кабель синий", seed.MaterialTypeId)], local.Id));
        var before = await SuggestAsync();
        Assert.Equal(local.Id, before.QualityDocumentId);
        Assert.Equal(1, before.Score);
        Assert.Equal(0, probe.CatalogNameReads);

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель серый | {otherSpelling} | {Guid.NewGuid()}", "Кабель серый", seed.MaterialTypeId)], other.Id));
        Assert.Equal(before, await SuggestAsync());
        Assert.Equal(0, probe.CatalogNameReads);

        async Task<LinkSuggestion> SuggestAsync()
        {
            using var reader = host.Services.CreateScope();
            probe.Reset(reader.ServiceProvider.GetRequiredService<AppDbContext>());
            return Assert.Single(await M(reader).Send(new SuggestLinksFromHistoryQuery(seed.SetId,
                [new($"синий кабель | {storedSpelling} | {article}", "Синий кабель") { MaterialTypeId = seed.MaterialTypeId }])));
        }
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
