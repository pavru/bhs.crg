using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task HistorySuggestion_UsesTextSimilarityWithoutCountingReferenceGuidParts()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Сертификат на наконечники");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"наконечник стальной | {unit.Id}", "Наконечник стальной · Штука")], certificate.Id));

        var unrelatedKey = $"фланец | {unit.Id}";
        var relatedKey = $"наконечник | {unit.Id}";
        var suggestion = Assert.Single(await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(unrelatedKey, "Фланец · Штука"), new(relatedKey, "Наконечник · Штука")])));
        Assert.Equal(relatedKey, suggestion.MaterialKey);
        Assert.Equal(certificate.Id, suggestion.QualityDocumentId);
        Assert.Equal(1.0, suggestion.Score);
    }

    [Fact]
    public async Task HistorySuggestion_RequiresTheSameManufacturerAndIgnoresLegacyUnits()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Справочник единиц поставщика", "BrandSupplierUom",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var unit = await AddCatalogRowAsync(scope, units.Id, "Комплект", J("{'Наименование':'Комплект'}"));
        var otherUnit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители единиц оборудования", "CertHistoryMakers",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var north = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null));
        var east = await m.Send(new CreateCommonDataEntryCommand("Восток", makers.Id, J("{}"), CatalogScope.System, null));
        var wrong = await AddCertAsync(scope, seed.CertTypeId, "QA-ВОСТОК");
        var right = await AddCertAsync(scope, seed.CertTypeId, "QA-СЕВЕР");
        var requestKey = $"a17 | {north.Id} | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 | {east.Id} | {unit.Id}", "A17 · Восток · Комплект")], wrong.Id));
        Assert.Empty(await SuggestAsync(requestKey));

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 автомат | север | {otherUnit.Id}", "A17 автомат · Север · Штука")], right.Id));
        Assert.Equal(right.Id, Assert.Single(await SuggestAsync(requestKey)).QualityDocumentId);
        Assert.Empty(await SuggestAsync($"фланец | {north.Id} | {unit.Id}"));
        Assert.Empty(await SuggestAsync($"a17 | {Guid.NewGuid()} | {unit.Id}"));
        Assert.Empty(await SuggestAsync($"a17 | {unit.Id} | {north.Id}"));
        Assert.Equal(wrong.Id, Assert.Single(await SuggestAsync($"a17 | восток | {otherUnit.Id}")).QualityDocumentId);
        Assert.Empty(await SuggestAsync($"фланец | восток | {unit.Id}"));

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 выключатель | {north.Id} | {otherUnit.Id}", "A17 выключатель · Север · Штука")], right.Id));
        var suggestion = Assert.Single(await SuggestAsync(requestKey));
        Assert.Equal(requestKey, suggestion.MaterialKey);
        Assert.Equal(right.Id, suggestion.QualityDocumentId);
        Assert.Empty(await SuggestAsync($"фланец | {north.Id} | {otherUnit.Id}"));

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(string key) => ReadHistoryAsync(scope, seed.SetId, key);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_MixedKeyRequiresAUniqueManufacturerNameAcrossTheVisibleFamily(bool alias)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvQualityUniqueMakers",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'ИНН','type':'string','tags':['identity']}]}")));
        var branch = await m.Send(new CreateDocumentTypeCommand("Филиалы", "CsvQualityMakerBranches",
            DocumentTypeKind.Composite, makers.Id, J("{'fields':[]}")));
        var north = await m.Send(new CreateCommonDataEntryCommand("Завод Север", makers.Id,
            J("{'ИНН':'001'}"), CatalogScope.System, null, Aliases: ["Завод Север", "Северный завод"]));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-СЕВЕР-001");
        var system = await AddCertAsync(scope, seed.CertTypeId, "QA-СИСТЕМНЫЙ");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
            [new("a17 автомат | завод север", null)], system.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("a17 автомат | завод север", null), new("a18 автомат | северный завод", null)], certificate.Id));
        var key = $"a17 | {north.Id}";
        Assert.Equal(certificate.Id, Assert.Single(await SuggestAsync(key)).QualityDocumentId);
        Assert.Equal(certificate.Id, Assert.Single(await SuggestAsync($"a18 | {north.Id}")).QualityDocumentId);

        var otherConstruction = await m.Send(new CreateConstructionCommand("Другой объект", Guid.NewGuid()));
        var otherSection = await m.Send(new CreateSectionCommand(otherConstruction.Id, "ЭОМ"));
        var other = await m.Send(new CreateDocumentSetCommand(otherSection.Id, "Другой комплект"));
        await m.Send(new CreateCommonDataEntryCommand("Завод Север", branch.Id,
            J("{'ИНН':'003'}"), CatalogScope.Set, other.Id));
        var foreign = await AddCertAsync(scope, seed.CertTypeId, "QA-ДРУГОЙ-КОМПЛЕКТ");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, other.Id, [new("a17 | завод север", null)], foreign.Id));
        Assert.Equal(certificate.Id, Assert.Single(await SuggestAsync(key)).QualityDocumentId);

        var namesake = await m.Send(new CreateCommonDataEntryCommand(alias ? "Завод Восток" : "ЗАВОД  СЕВЕР.", branch.Id,
            J("{'ИНН':'002'}"), CatalogScope.Set, seed.SetId, Aliases: alias ? ["ЗАВОД  СЕВЕР."] : []));
        // Тёзка ещё не фигурирует в истории и не назван в запросе.
        Assert.Empty(await SuggestAsync(key));
        await m.Send(new SetRecordArchiveCommand(namesake.Id, true));
        Assert.Empty(await SuggestAsync(key));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 выключатель | {north.Id}", null)], certificate.Id));
        Assert.Equal(certificate.Id, Assert.Single(await SuggestAsync(key)).QualityDocumentId);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"b17 крепление линия монтаж | {north.Id}", null)], certificate.Id));
        Assert.Empty(await SuggestAsync("b17 крепление линия | завод север"));

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(string current) => ReadHistoryAsync(scope, seed.SetId, current);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistorySuggestion_KeepsProductEvidenceForANomenclatureFieldNamedUnits(bool reference)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var products = await m.Send(new CreateDocumentTypeCommand("Единицы номенклатуры", "CertHistoryProducts",
            DocumentTypeKind.Composite, null, J("{'tags':['role.nomenclature'],'fields':[]}")));
        const string firstName = "Муфта резьбовая";
        const string secondName = "Клеммная колодка";
        var first = await m.Send(new CreateCommonDataEntryCommand(firstName, products.Id, J("{}"), CatalogScope.System, null));
        var second = await m.Send(new CreateCommonDataEntryCommand(secondName, products.Id, J("{}"), CatalogScope.System, null));
        var spec = reference ? $$"""'type':'complex','typeId':'{{products.Id}}'""" : "'type':'string'";
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'ЕдиницыНоменклатуры','title':'Единицы номенклатуры',{{spec}},'tags':['identity:2']},
              {'key':'ЕдиницаИзмерения','type':'string','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var secondValue = reference ? $$"""{"$ref":"catalog","entryId":"{{second.Id}}"}""" : JsonSerializer.Serialize(secondName);
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'X20','ЕдиницыНоменклатуры':{{secondValue}} }]}
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-МУФТА-А");
        var firstComponent = reference ? first.Id.ToString() : firstName;
        var secondComponent = reference ? second.Id.ToString() : secondName;
        var firstKey = IdentityKey.From(["x20", firstComponent, "штука"]);
        var secondKey = IdentityKey.From(["x20", secondComponent, "штука"]);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(IdentityKey.From(["x20 изделие", firstComponent, "упаковка"]), null)], certificate.Id));
        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal(IdentityKey.From(["x20", secondComponent, null]), row.Key);
        Assert.Equal(["X20", secondName], row.IdValues);
        var suggestion = Assert.Single(await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(secondKey, secondName), new(firstKey, firstName)])));
        Assert.Equal(firstKey, suggestion.MaterialKey);
        Assert.Equal(certificate.Id, suggestion.QualityDocumentId);
        Assert.Equal(1.0, suggestion.Score);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_KeepsMixedMatchesWhenAnotherRowUsesAnUnrelatedNamesake(bool sharedParent)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var parent = sharedParent ? (await m.Send(new CreateDocumentTypeCommand("Контрагенты", "BatchHistoryPartners",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")))).Id : (Guid?)null;
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "BatchHistoryMakers",
            DocumentTypeKind.Composite, parent, J("{'fields':[]}")));
        var vendors = await m.Send(new CreateDocumentTypeCommand("Поставщики", "BatchHistoryVendors",
            DocumentTypeKind.Composite, parent, J("{'fields':[]}")));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makers.Id}}','tags':['identity:2']},
              {'key':'Поставщик','type':'complex','typeId':'{{vendors.Id}}','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var maker = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null));
        var vendor = await m.Send(new CreateCommonDataEntryCommand("Север", vendors.Id, J("{}"), CatalogScope.System, null));
        var makerCert = await AddCertAsync(scope, seed.CertTypeId, "QA-ПРОИЗВОДИТЕЛЬ");
        var vendorCert = await AddCertAsync(scope, seed.CertTypeId, "QA-ПОСТАВЩИК");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(IdentityKey.From(["m20 автомат", "север", null]), null)], makerCert.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(IdentityKey.From(["t99 трубка", null, "север"]), null)], vendorCert.Id));
        var makerMaterial = new SuggestMaterial(IdentityKey.From(["m20", maker.Id.ToString(), null]), "M20 · Север");
        var vendorMaterial = new SuggestMaterial(IdentityKey.From(["t99", null, vendor.Id.ToString()]), "T99 · Север");
        var makerOnly = Assert.Single(await SuggestAsync(makerMaterial));
        var vendorOnly = Assert.Single(await SuggestAsync(vendorMaterial));
        Assert.Equal(makerCert.Id, makerOnly.QualityDocumentId);
        Assert.Equal(vendorCert.Id, vendorOnly.QualityDocumentId);
        foreach (var batch in new[] { new[] { makerMaterial, vendorMaterial }, new[] { vendorMaterial, makerMaterial } })
        {
            var matches = (await SuggestAsync(batch)).ToDictionary(suggestion => suggestion.MaterialKey);
            Assert.Equal(2, matches.Count);
            Assert.Equal(makerOnly, matches[makerMaterial.Key]);
            Assert.Equal(vendorOnly, matches[vendorMaterial.Key]);
        }

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(params SuggestMaterial[] materials) =>
            m.Send(new SuggestLinksFromHistoryQuery(seed.SetId, materials)).AsTask();
    }

    [Fact]
    public async Task HistorySuggestion_RejectsNamesSharedByCatalogsOfTheSameKeySlot()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var suppliers = await m.Send(new CreateDocumentTypeCommand("Поставщики", "HistorySameSlotSuppliers",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var manufacturers = await m.Send(new CreateDocumentTypeCommand("Производители", "HistorySameSlotManufacturers",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var supplier = await m.Send(new CreateCommonDataEntryCommand("Север", suppliers.Id, J("{}"), CatalogScope.System, null));
        var manufacturer = await m.Send(new CreateCommonDataEntryCommand("Север", manufacturers.Id, J("{}"), CatalogScope.System, null));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(suppliers.Id)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-ПОСТАВЩИК");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("x20 автомат | север", null)], certificate.Id));
        var purchase = $"x20 | {supplier.Id}";
        var manufacture = $"x20 | {manufacturer.Id}";
        Assert.Equal(certificate.Id, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, purchase)).QualityDocumentId);

        await m.Send(new CreateDocumentTypeCommand("Изделие изготовителя", "HistorySameSlotManufacturedItem",
            DocumentTypeKind.Composite, null, MaterialSchema(manufacturers.Id)));
        Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, manufacture));
        Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, purchase, manufacture));

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 выключатель | {supplier.Id}", null)], certificate.Id));
        var exact = Assert.Single(await ReadHistoryAsync(scope, seed.SetId, purchase, manufacture));
        Assert.Equal(purchase, exact.MaterialKey);
        Assert.Equal(certificate.Id, exact.QualityDocumentId);

        static JsonDocument MaterialSchema(Guid catalog) => J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Организация','type':'complex','typeId':'{{catalog}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_ChecksNamesInDataForCandidatesAndNamesakes(bool computed)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var formula = computed ? ",\"computed\":true,\"expression\":\"get('Марка')\"" : "";
        var manufacturers = await m.Send(new CreateDocumentTypeCommand("Производители", "HistoryNamesInData",
            DocumentTypeKind.Composite, null, JsonDocument.Parse($$"""
                {"fields":[{"key":"ИНН","type":"string","tags":["identity"]},{"key":"Марка","type":"string"},
                  {"key":"марка","type":"string"},
                  {"key":"Объём","type":"number"},
                  {"key":"Ставка","type":"number","computed":true,"expression":"100 / get('Объём')"},
                  {"key":"Наименование","type":"string"{{formula}}}]}
                """)));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{manufacturers.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var north = await m.Send(new CreateCommonDataEntryCommand("Север", manufacturers.Id, J("{'ИНН':'001'}"), CatalogScope.System, null));
        var east = await m.Send(new CreateCommonDataEntryCommand(" ", manufacturers.Id, MakerData("003", "Восток"), CatalogScope.System, null));
        var northCert = await AddCertAsync(scope, seed.CertTypeId, "QA-СЕВЕР");
        var eastCert = await AddCertAsync(scope, seed.CertTypeId, "QA-ВОСТОК");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("x20 автомат | север", null)], northCert.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("y30 муфта | восток", null)], eastCert.Id));
        var northKey = $"x20 | {north.Id}";
        var eastKey = $"y30 | {east.Id}";
        var before = (await ReadHistoryAsync(scope, seed.SetId, northKey, eastKey)).ToDictionary(row => row.MaterialKey);
        Assert.Equal(northCert.Id, before[northKey].QualityDocumentId);
        Assert.Equal(eastCert.Id, before[eastKey].QualityDocumentId);

        var archiveData = computed
            ? J("{'ИНН':'004','Марка':'Юг','марка':'Север','Объём':0}")
            : J("{'ИНН':'004','Наименование':{'$ref':'catalog','entryId':123}}");
        var archived = await m.Send(new CreateCommonDataEntryCommand(" ", manufacturers.Id, archiveData,
            CatalogScope.Set, seed.SetId));
        await m.Send(new SetRecordArchiveCommand(archived.Id, true));
        Assert.Equal(northCert.Id, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, northKey)).QualityDocumentId);
        Assert.Equal(2, (await ReadHistoryAsync(scope, seed.SetId, northKey, eastKey)).Count);

        var namesake = await m.Send(new CreateCommonDataEntryCommand(" ", manufacturers.Id, MakerData("002", "Север", volume: 0),
            CatalogScope.Set, seed.SetId));
        // Тёзка учитывается даже в запросе, где его карточка не названа.
        Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, northKey));
        var namesakeKey = $"x20 | {namesake.Id}";
        Assert.Equal(eastKey, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, northKey, namesakeKey, eastKey)).MaterialKey);

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 выключатель | {namesake.Id}", null)], northCert.Id));
        Assert.Equal(namesakeKey, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, northKey, namesakeKey)).MaterialKey);

        JsonDocument MakerData(string inn, string name, int volume = 2) => J($$"""
            {'ИНН':'{{inn}}','{{(computed ? "Марка" : "Наименование")}}':'{{name}}','Объём':{{volume}} }
            """);
    }

    [Theory]
    [InlineData("ЕдиницаУчета")]
    [InlineData("Мера")]
    public async Task HistorySuggestion_IgnoresLegacyUnitsIdentifiedByKeyOrTitle(string field)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'{{field}}','title':'Единица измерения','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-КАБЕЛЬ-A17");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("a17 кабель | метр погонный", null)], certificate.Id));
        Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, "b25 | метр погонный"));
        var sameProduct = Assert.Single(await ReadHistoryAsync(scope, seed.SetId, "a17 | кабельная бухта"));
        Assert.Equal(certificate.Id, sameProduct.QualityDocumentId);
        Assert.Equal(1.0, sameProduct.Score);

        var models = await m.Send(new CreateDocumentTypeCommand("Модели", "HistoryMixedSlotModels",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        await m.Send(new CreateDocumentTypeCommand("Материал со ссылочной моделью", "HistoryMixedSlotMaterial",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'{{field}}','title':'Модель','type':'complex','typeId':'{{models.Id}}','tags':['identity:2']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, "b25 | метр погонный"));
        Assert.Equal(sameProduct, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, "b25 | метр погонный", sameProduct.MaterialKey)));
    }

    [Fact]
    public async Task HistorySuggestion_KeepsSharedTextComponentWithoutALocalIdentityTag()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("ОКЕИ — общероссийский классификатор единиц измерения", "HistoryGlobalOkei",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        await m.Send(new CreateDocumentTypeCommand("Материал с формой поставки", "HistoryPackagedMaterial",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Форма','title':'Форма поставки','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Форма','title':'Форма изделия','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id,
            J("{'Материалы':[{'Артикул':'X20','Форма':'Прямоугольная колодка'}]}")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-КРУГЛАЯ-МУФТА");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("x20 изделие | круглая муфта", null)], certificate.Id));
        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal("x20 | прямоугольная колодка", row.Key);
        Assert.Empty(await ReadHistoryAsync(scope, seed.SetId, row.Key));
        Assert.Equal(certificate.Id, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, "x20 | круглая муфта")).QualityDocumentId);
    }

    [Fact]
    public async Task HistorySuggestion_KeepsTextCharacteristicWhenAnotherSchemaUsesTheSlotForUnits()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope, """
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Форма','title':'Форма изделия','type':'string','tags':['identity:2']},
              {'key':'Цвет','type':'string','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-КРУГЛАЯ-МУФТА");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("x20 изделие | круглая муфта | красный", null), new("x21 изделие | круглая муфта | ", null)], certificate.Id));
        await m.Send(new CreateDocumentTypeCommand("Материал с текстовой единицей", "HistoryTextUnitMaterial",
            DocumentTypeKind.Composite, null, J("""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Форма','title':'Единица измерения','type':'string','tags':['identity:2']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id,
            J("{'Материалы':[{'Артикул':'X20','Форма':'Прямоугольная колодка','Цвет':'Красный'}]}")));
        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal("x20 | прямоугольная колодка | красный", row.Key);
        const string matchingKey = "x20 | круглая муфта | красный";
        var suggestion = Assert.Single(await ReadHistoryAsync(scope, seed.SetId, row.Key,
            "x21 | прямоугольная колодка | ", "x22 | круглая муфта | ", matchingKey));
        Assert.Equal(matchingKey, suggestion.MaterialKey);
        Assert.Equal(certificate.Id, suggestion.QualityDocumentId);
        Assert.Equal(1.0, suggestion.Score);
    }

    [Fact]
    public async Task HistorySuggestion_UsesTheSameCoverageForATextBatchWithAnOldReference()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var maker = await m.Send(new CreateDocumentTypeCommand("Производители", "HistoryOldReferenceMaker",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var seed = await SeedAsync(scope, $$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{maker.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var oldId = Guid.NewGuid();
        var textCert = await AddCertAsync(scope, seed.CertTypeId, "QA-ТЕКСТ");
        var oldCert = await AddCertAsync(scope, seed.CertTypeId, "QA-ПРЕЖНЯЯ-ССЫЛКА");
        var history = Enumerable.Range(0, 100).Select(i => new MaterialLinkInput($"кабель h{i} | ")).ToArray();
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, history, textCert.Id));
        var batch = Enumerable.Range(0, 40).Select(i => $"кабель p{i} | ").Append("кабель | ").ToArray();
        var expected = Assert.Single(await ReadHistoryAsync(scope, seed.SetId, batch));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"кабель архивный | {oldId}", null)], oldCert.Id));
        Assert.Equal(textCert.Id, expected.QualityDocumentId);
        Assert.Equal(expected, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, batch)));
        Assert.Equal(expected, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, "кабель | ")));
        Assert.Equal(oldCert.Id, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, $"кабель | {oldId}")).QualityDocumentId);
    }

    private static Task<IReadOnlyList<LinkSuggestion>> ReadHistoryAsync(IServiceScope scope, Guid setId, params string[] keys) =>
        M(scope).Send(new SuggestLinksFromHistoryQuery(setId, keys.Select(key => new SuggestMaterial(key, key)).ToArray())).AsTask();
}
