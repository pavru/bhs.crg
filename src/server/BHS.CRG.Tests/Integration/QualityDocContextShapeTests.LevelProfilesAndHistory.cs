using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(CatalogScope.Construction, "profile.construction", "стройка")]
    [InlineData(CatalogScope.Section, "profile.section", "раздел")]
    [InlineData(CatalogScope.Set, "profile.set", "комплект")]
    public async Task IdentityImpact_FindsCertificateLossInLevelProfile(CatalogScope level, string tag, string key)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},{'key':'Марка','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var item = await m.Send(new CreateDocumentTypeCommand("Оборудование", "LevelProfileEquipment",
            DocumentTypeKind.Composite, null, J("""
                {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}
                """)));
        var profile = await m.Send(new CreateDocumentTypeCommand("Профиль для расчёта", "MaterialLevelProfile",
            DocumentTypeKind.Composite, null, J($$"""
                {'tags':['{{tag}}'],'fields':[{'key':'Оборудование','type':'array','typeId':'{{item.Id}}'}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с профилем", "ActWithLevelProfile",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var construction = await m.Send(new CreateConstructionCommand("Стройка с материалами", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var owner = level switch
        {
            CatalogScope.Construction => construction.Id,
            CatalogScope.Section => section.Id,
            _ => set.Id,
        };
        await m.Send(new CreateCommonDataEntryCommand("Профиль", profile.Id,
            J("{'Оборудование':[{'Артикул':'Муфта','Марка':'Другая'}]}"), level, owner));
        var act = await m.Send(new AddDocumentToSetCommand(set.Id, actType.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J("{'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'}]}")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-PROFILE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта", null)], certificate.Id));
        Assert.True(await HasProfileCertificate());

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var response = await reader.PostAsJsonAsync($"/api/document-types/{seed.MaterialTypeId}/identity-impact",
            new { schema = draft.RootElement.GetRawText() });
        response.EnsureSuccessStatusCode();
        var impact = (await response.Content.ReadFromJsonAsync<IdentityImpact>())!;
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.ConflictingLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        Assert.False(await HasProfileCertificate());

        async Task<bool> HasProfileCertificate()
        {
            var context = (await BuildAsync(scope, act.Id)).Context;
            var levels = Assert.IsType<JsonElement>(context.Data["уровень"]);
            return levels.GetProperty(key).GetProperty("Оборудование").EnumerateArray().Single()
                .TryGetProperty("Качество", out _);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_TreatsUuidInStringArticleAsOneTextComponent(bool mixed)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                       {'key':'Наименование','type':'string','tags':['identity:2']},
                       {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Сертификат на кабель");
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
        var article = unit.Id.ToString();
        var articleWithoutRecord = Guid.NewGuid().ToString();
        string? referenceArticle = null;
        if (mixed)
        {
            var catalog = await m.Send(new CreateDocumentTypeCommand("Каталог артикулов", "ArticleCatalogForHistory",
                DocumentTypeKind.Composite, null, J("{'fields':[]}")));
            await m.Send(new CreateDocumentTypeCommand("Материал со ссылочным артикулом", "MaterialWithArticleRef",
                DocumentTypeKind.Composite, null, J($$"""
                    {'fields':[{'key':'Артикул','type':'complex','typeId':'{{catalog.Id}}','tags':['identity:1']},
                      {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                    """)));
            var reference = await m.Send(new CreateCommonDataEntryCommand("RE-002", catalog.Id, J("{}"),
                CatalogScope.System, null));
            referenceArticle = reference.Id.ToString();
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new($"{referenceArticle} | кабель ввг", null)], certificate.Id));
        }
        var exactKey = $"{article} | провод";
        var otherKey = (article[0] == 'f' ? "0" : "f") + article[1..] + " | кабель ввг";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"{article} | кабель ввг", "Кабель ВВГ"), new($"{articleWithoutRecord} | муфта", null)], certificate.Id));

        var materials = new List<SuggestMaterial>
        {
            new(exactKey, "Тот же артикул"),
            new(otherKey, "Похожий артикул"),
            new($"{articleWithoutRecord} | ", "Артикул без карточки"),
        };
        if (referenceArticle is not null) materials.Add(new($"{referenceArticle} | ", "Только ссылка"));
        var suggestions = await m.Send(new SuggestLinksQuery(seed.SetId, materials));
        Assert.Equal(2, suggestions.Count);
        Assert.Contains(suggestions, item => item.MaterialKey == IdentityKey.Canonicalize(exactKey));
        Assert.Contains(suggestions, item => item.MaterialKey == IdentityKey.Canonicalize($"{articleWithoutRecord} | "));
        Assert.All(suggestions, item => Assert.Equal(certificate.Id, item.QualityDocumentId));
    }

    [Fact]
    public async Task HistorySuggestion_UsesTextSimilarityWithoutCountingReferenceGuidParts()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Сертификат на наконечники");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"наконечник стальной | {unit.Id}", "Наконечник стальной · Штука")], certificate.Id));

        var unrelatedKey = $"фланец | {unit.Id}";
        var relatedKey = $"наконечник | {unit.Id}";
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        using var response = await reader.PostAsJsonAsync("/api/quality-docs/suggest", new
        {
            setId = seed.SetId,
            materials = new[]
            {
                new SuggestMaterial(unrelatedKey, "Фланец · Штука"),
                new SuggestMaterial(relatedKey, "Наконечник · Штука"),
            },
        });
        response.EnsureSuccessStatusCode();
        var suggestion = Assert.Single((await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!);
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
        var unit = await CreateUnitAsync(scope, units.Id, "Комплект");
        var otherUnit = await CreateUnitAsync(scope, units.Id, "Штука");
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители единиц оборудования", "CertHistoryMakers",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var north = await m.Send(new CreateCommonDataEntryCommand("Север", makers.Id, J("{}"), CatalogScope.System, null));
        var east = await m.Send(new CreateCommonDataEntryCommand("Восток", makers.Id, J("{}"), CatalogScope.System, null));
        var wrong = await AddCertAsync(scope, seed.CertTypeId, "QA-ВОСТОК");
        var right = await AddCertAsync(scope, seed.CertTypeId, "QA-СЕВЕР");
        var requestKey = $"a17 | {north.Id} | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 | {east.Id} | {unit.Id}", "A17 · Восток · Комплект")], wrong.Id));
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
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

        async Task<LinkSuggestion[]> SuggestAsync(string key)
        {
            using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new
            {
                setId = seed.SetId, materials = new[] { new SuggestMaterial(key, "Материал для проверки") },
            });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!;
        }
    }

    [Fact]
    public async Task HistorySuggestion_MixedKeyRequiresAUniqueManufacturerNameAcrossTheVisibleFamily()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "CsvQualityUniqueMakers",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'ИНН','type':'string','tags':['identity']}]}")));
        var branch = await m.Send(new CreateDocumentTypeCommand("Филиалы", "CsvQualityMakerBranches",
            DocumentTypeKind.Composite, makers.Id, J("{'fields':[]}")));
        var north = await m.Send(new CreateCommonDataEntryCommand("Завод Север", makers.Id,
            J("{'ИНН':'001'}"), CatalogScope.System, null));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-СЕВЕР-001");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("a17 автомат | завод север", null)], certificate.Id));
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        var key = $"a17 | {north.Id}";
        Assert.Equal(certificate.Id, Assert.Single(await SuggestAsync(key)).QualityDocumentId);

        await m.Send(new CreateCommonDataEntryCommand("ЗАВОД  СЕВЕР.", branch.Id,
            J("{'ИНН':'002'}"), CatalogScope.Set, seed.SetId));
        // Тёзка ещё не фигурирует в истории и не назван в запросе.
        Assert.Empty(await SuggestAsync(key));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"a17 выключатель | {north.Id}", null)], certificate.Id));
        Assert.Equal(certificate.Id, Assert.Single(await SuggestAsync(key)).QualityDocumentId);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"b17 крепление линия монтаж | {north.Id}", null)], certificate.Id));
        Assert.Empty(await SuggestAsync("b17 крепление линия | завод север"));

        async Task<LinkSuggestion[]> SuggestAsync(string current)
        {
            using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new
            {
                setId = seed.SetId, materials = new[] { new SuggestMaterial(current, "Материал для проверки") },
            });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!;
        }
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
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit", "id.document.read");
        var row = Assert.Single((await editor.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        Assert.Equal(IdentityKey.From(["x20", secondComponent, null]), row.Key);
        Assert.Equal(["X20", secondName], row.IdValues);
        using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new
        {
            setId = seed.SetId,
            materials = new[] { new SuggestMaterial(secondKey, secondName), new SuggestMaterial(firstKey, firstName) },
        });
        response.EnsureSuccessStatusCode();
        var suggestion = Assert.Single((await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!);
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
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        var makerMaterial = new SuggestMaterial(IdentityKey.From(["m20", maker.Id.ToString(), null]), "M20 · Север");
        var vendorMaterial = new SuggestMaterial(IdentityKey.From(["t99", null, vendor.Id.ToString()]), "T99 · Север");
        Assert.Equal(makerCert.Id, Assert.Single(await SuggestAsync(makerMaterial)).QualityDocumentId);
        Assert.Equal(vendorCert.Id, Assert.Single(await SuggestAsync(vendorMaterial)).QualityDocumentId);
        foreach (var batch in new[] { new[] { makerMaterial, vendorMaterial }, new[] { vendorMaterial, makerMaterial } })
        {
            var matches = (await SuggestAsync(batch)).ToDictionary(suggestion => suggestion.MaterialKey);
            Assert.Equal(2, matches.Count);
            Assert.Equal(makerCert.Id, matches[makerMaterial.Key].QualityDocumentId);
            Assert.Equal(vendorCert.Id, matches[vendorMaterial.Key].QualityDocumentId);
        }

        async Task<LinkSuggestion[]> SuggestAsync(params SuggestMaterial[] materials)
        {
            using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new { setId = seed.SetId, materials });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!;
        }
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
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        Assert.Equal(certificate.Id, Assert.Single(await ReadHistoryAsync(editor, seed.SetId, purchase)).QualityDocumentId);

        await m.Send(new CreateDocumentTypeCommand("Изделие изготовителя", "HistorySameSlotManufacturedItem",
            DocumentTypeKind.Composite, null, MaterialSchema(manufacturers.Id)));
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, manufacture));
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, purchase, manufacture));

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 выключатель | {supplier.Id}", null)], certificate.Id));
        var exact = Assert.Single(await ReadHistoryAsync(editor, seed.SetId, purchase, manufacture));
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
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        var before = (await ReadHistoryAsync(editor, seed.SetId, northKey, eastKey)).ToDictionary(row => row.MaterialKey);
        Assert.Equal(northCert.Id, before[northKey].QualityDocumentId);
        Assert.Equal(eastCert.Id, before[eastKey].QualityDocumentId);

        var archiveData = computed
            ? J("{'ИНН':'004','Марка':'Юг','марка':'Север','Объём':0}")
            : J("{'ИНН':'004','Наименование':{'$ref':'catalog','entryId':123}}");
        var archived = await m.Send(new CreateCommonDataEntryCommand(" ", manufacturers.Id, archiveData,
            CatalogScope.Set, seed.SetId));
        await m.Send(new SetRecordArchiveCommand(archived.Id, true));
        Assert.Equal(northCert.Id, Assert.Single(await ReadHistoryAsync(editor, seed.SetId, northKey)).QualityDocumentId);
        Assert.Equal(2, (await ReadHistoryAsync(editor, seed.SetId, northKey, eastKey)).Length);

        var namesake = await m.Send(new CreateCommonDataEntryCommand(" ", manufacturers.Id, MakerData("002", "Север", volume: 0),
            CatalogScope.Set, seed.SetId));
        // Тёзка учитывается даже в запросе, где его карточка не названа.
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, northKey));
        var namesakeKey = $"x20 | {namesake.Id}";
        Assert.Equal(eastKey, Assert.Single(await ReadHistoryAsync(editor, seed.SetId, northKey, namesakeKey, eastKey)).MaterialKey);

        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"x20 выключатель | {namesake.Id}", null)], northCert.Id));
        Assert.Equal(namesakeKey, Assert.Single(await ReadHistoryAsync(editor, seed.SetId, northKey, namesakeKey)).MaterialKey);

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
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, "b25 | метр погонный"));
        var sameProduct = Assert.Single(await ReadHistoryAsync(editor, seed.SetId, "a17 | кабельная бухта"));
        Assert.Equal(certificate.Id, sameProduct.QualityDocumentId);
        Assert.Equal(1.0, sameProduct.Score);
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
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", "id.quality.edit");
        var row = Assert.Single((await editor.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        Assert.Equal("x20 | прямоугольная колодка", row.Key);
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, row.Key));
        Assert.Equal(certificate.Id, Assert.Single(await ReadHistoryAsync(editor, seed.SetId, "x20 | круглая муфта")).QualityDocumentId);
    }

    private static async Task<LinkSuggestion[]> ReadHistoryAsync(HttpClient client, Guid setId, params string[] keys)
    {
        using var response = await client.PostAsJsonAsync("/api/quality-docs/suggest", new
        {
            setId, materials = keys.Select(key => new SuggestMaterial(key, key)).ToArray(),
        });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!;
    }
}
