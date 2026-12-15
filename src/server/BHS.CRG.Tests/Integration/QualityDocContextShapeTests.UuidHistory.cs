using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Maintenance;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task HistorySuggestion_LegacyWarehouseCodeKeepsItsRoleAcrossRestarts()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, Schema("Код склада")));
        var code = Guid.NewGuid().ToString();
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт шкафа");
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        db.MaterialQualityLinks.Add(MaterialQualityLink.Create(CatalogScope.Set, seed.SetId, $"{code} | шкаф", cert.Id));
        await db.SaveChangesAsync();
        var history = new MaterialLinkHistory(db);
        await history.CaptureLegacyAsync(default);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, Schema("Артикул поставщика")));
        await history.CaptureLegacyAsync(default);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, $"{code} | кабель"));

        static JsonDocument Schema(string title) => J($$"""
            {'fields':[{'key':'Код','title':'{{title}}','type':'string','tags':['identity:1']},
              {'key':'Наименование','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task HistorySuggestion_PreservesOriginalUuidRoleAfterLabelAndSchemaEdits(bool article)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, Schema(article)));
        var other = await m.Send(new CreateDocumentTypeCommand("Другой материал", "OtherItem",
            DocumentTypeKind.Composite, null, Schema(!article)));
        var cableType = article ? seed.MaterialTypeId : other.Id;
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var code = Guid.NewGuid().ToString();
        var name = article ? "Кабель" : "Шкаф";
        var key = $"{code} | {name.ToLowerInvariant()}";
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Код':'{{code}}','Наименование':'{{name}}'}]}
            """)));
        var cert = await AddCertAsync(scope, seed.CertTypeId, $"Паспорт {name}");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(key, MaterialTypeId: seed.MaterialTypeId)], cert.Id));
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        await CheckSuggestionAsync();
        using (var maintenance = fixture.Services.CreateScope())
        {
            var report = await maintenance.ServiceProvider.GetRequiredService<MaterialLabelBackfill>().RunAsync(false);
            Assert.Equal(1, report.Named);
        }
        await CheckSuggestionAsync();
        using var updated = await editor.PostAsJsonAsync("/api/quality-docs/links", new
        {
            scope = "Set", scopeId = seed.SetId, qualityDocumentId = cert.Id,
            materials = new[] { new { key, label = "Исправленная подпись" } },
        });
        updated.EnsureSuccessStatusCode();
        await CheckSuggestionAsync();
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, Schema(!article)));
        if (article) await m.Send(new UpdateDocumentTypeSchemaCommand(other.Id, Schema(true)));
        cableType = other.Id;
        await CheckSuggestionAsync();

        async Task CheckSuggestionAsync()
        {
            using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new
            {
                seed.SetId, materials = new[] { new { key = $"{code} | провод", name = "Провод", materialTypeId = cableType } },
            });
            response.EnsureSuccessStatusCode();
            var matches = (await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!;
            if (article) Assert.Equal(cert.Id, Assert.Single(matches).QualityDocumentId);
            else Assert.Empty(matches);
        }

        static JsonDocument Schema(bool isArticle) => J($$"""
            {'fields':[{'key':'Код','title':'{{(isArticle ? "Артикул поставщика" : "Код склада")}}','type':'string','tags':['identity:1']},
              {'key':'Наименование','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaseCsvReferenceKey_SeparatesNamesakesInPickerAndGeneration(bool sourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Наименование','type':'string','tags':['identity']}]}")));
        var entries = new List<Guid>();
        foreach (var name in new[] { "шт", "м" })
            entries.Add((await m.Send(new CreateCommonDataEntryCommand(name, units.Id,
                J($$"""{'Наименование':'{{name}}'}"""), CatalogScope.System, null))).Id);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']}]}
            """)));
        await m.Send(new CreateDocumentTypeCommand("Кабель", "Cable", DocumentTypeKind.Composite, seed.MaterialTypeId,
            J("{'fields':[{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "N,U\nКабель,шт\nКабель,м\n", new()
        {
            ["Наименование"] = "N",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"},"typeId":"{{units.Id}}"}""",
        }, sourceMapping ? seed.MaterialTypeId : null);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            "id.document.read", "id.quality.edit", CorePermissions.DataSetsRead);
        var rows = (await editor.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!;
        Assert.Equal(2, rows.Length);
        for (var index = 0; index < entries.Count; index++)
        {
            var row = Assert.Single(rows, row => row.Key == $"кабель | {entries[index]}");
            Assert.Equal(seed.MaterialTypeId, row.MaterialTypeId);
            var cert = await AddCertAsync(scope, seed.CertTypeId, $"QA-{index}");
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new(row.Key, row.Label, row.MaterialTypeId)], cert.Id));
        }
        using var read = fixture.Services.CreateScope();
        var generated = Assert.IsType<JsonElement>((await BuildAsync(read, act.Id)).Context.Data["Материалы"]);
        Assert.Equal(new[] { "QA-0", "QA-1" }, generated.EnumerateArray()
            .Select(row => row.GetProperty("Качество").GetProperty("displayName").GetString()));
    }

    [Theory]
    [InlineData("Код партии", false)]
    [InlineData("Код склада", true)]
    public async Task HistorySuggestion_UsesEachRowsTypeForSharedUuidSlot(string title, bool csv)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Код','title':'Артикул поставщика','type':'string','tags':['identity:1']},
              {'key':'Наименование','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var batches = await m.Send(new CreateDocumentTypeCommand("Партии", "Batches", DocumentTypeKind.Composite, null,
            J($$"""
                {'fields':[{'key':'Код','title':'{{title}}','type':'string'},
                  {'key':'Наименование','type':'string','tags':['identity:2']},
                  {'key':'ЗонаХранения','type':'string','tags':['identity:3']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'Партии','type':'array','typeId':'{{batches.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var code = Guid.NewGuid().ToString();
        var rows = csv ? "[]" : $$"""[{'Код':'{{code}}','Наименование':'Изолятор','ЗонаХранения':'Юг'}]""";
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Код':'{{code}}','Наименование':'Провод'}],'Партии':{{rows}}}
            """)));
        if (csv)
            await BindAsync(scope, act.Id, "Партии", $"C,N,Z\n{code},Изолятор,Юг\n",
                new() { ["Код"] = "C", ["Наименование"] = "N", ["ЗонаХранения"] = "Z" }, batches.Id);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        var warehouse = await AddCertAsync(scope, seed.CertTypeId, "Паспорт шкафа");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"{code} | шкаф | север")], warehouse.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"{code} | шкаф управления | ", MaterialTypeId: batches.Id)], warehouse.Id));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            "id.document.read", "id.quality.edit", CorePermissions.DataSetsRead);
        var materials = (await editor.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!;
        var cableKey = $"{code} | провод | ";
        var batchKey = $"{code} | изолятор | юг";
        Assert.Equal(seed.MaterialTypeId, Assert.Single(materials, row => row.Key == cableKey).MaterialTypeId);
        Assert.Equal(batches.Id, Assert.Single(materials, row => row.Key == batchKey).MaterialTypeId);
        Assert.Empty(await SuggestAsync());
        using var saved = await editor.PostAsJsonAsync("/api/quality-docs/links", new
        {
            scope = "Set", scopeId = seed.SetId, qualityDocumentId = cert.Id,
            materials = new[] { new MaterialLinkInput($"{code} | кабель | ", "Кабель", seed.MaterialTypeId) },
        });
        saved.EnsureSuccessStatusCode();
        var match = Assert.Single(await SuggestAsync());
        Assert.Equal(cableKey, match.MaterialKey);
        Assert.Equal(cert.Id, match.QualityDocumentId);
        Assert.Empty(await ReadHistoryAsync(editor, seed.SetId, batchKey, cableKey));

        async Task<LinkSuggestion[]> SuggestAsync()
        {
            using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new
            {
                seed.SetId, materials = materials.Select(row => new { row.Key, name = row.Label, row.MaterialTypeId }),
            });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!;
        }
    }

    [Fact]
    public async Task HistorySuggestion_UsesInheritedArticleInBaseTypeCsvRows()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Наименование','type':'string','tags':['identity:2']}]}
            """)));
        foreach (var name in new[] { "Кабель", "Фитинг" })
            await m.Send(new CreateDocumentTypeCommand(name, name, DocumentTypeKind.Composite, seed.MaterialTypeId,
                J("{'fields':[{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var article = Guid.NewGuid().ToString();
        await BindAsync(scope, act.Id, "Материалы", $"A,N\n{article},Провод\n",
            new() { ["Артикул"] = "A", ["Наименование"] = "N" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"{article} | кабель")], certificate.Id));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture,
            "id.document.read", "id.quality.edit", CorePermissions.DataSetsRead);
        var rows = (await editor.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!;
        var row = Assert.Single(rows);
        Assert.Equal(seed.MaterialTypeId, row.MaterialTypeId);
        using var response = await editor.PostAsJsonAsync("/api/quality-docs/suggest", new
        {
            seed.SetId, materials = new[] { new SuggestMaterial(row.Key, row.Label) { MaterialTypeId = row.MaterialTypeId } },
        });
        response.EnsureSuccessStatusCode();
        Assert.Equal(certificate.Id, Assert.Single((await response.Content.ReadFromJsonAsync<LinkSuggestion[]>())!).QualityDocumentId);
    }

    [Theory]
    [InlineData("Код", "Артикул", true)]
    [InlineData("АртикулПоставщика", "Код товара", false)]
    [InlineData("Код", "АРТИКУЛ поставщика", false)]
    [InlineData("Код", "Артикул поставщика", true)]
    public async Task HistorySuggestion_UsesArticleIdentityAcrossMaterialSchemas(string key, string title, bool sharedKey)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'{{key}}','title':'{{title}}','type':'string','tags':['identity:1']},
              {'key':'Наименование','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Сертификат на кабель");
        var article = Guid.NewGuid().ToString();
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"{article} | кабель ввг", null)], certificate.Id));
        if (sharedKey)
            await m.Send(new CreateDocumentTypeCommand("Шкаф", "CabinetWithWarehouseCode",
                DocumentTypeKind.Composite, null, J($$"""
                    {'fields':[{'key':'{{key}}','title':'Код склада','type':'string'},
                      {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                    """)));

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        var renamed = $"{article} | провод";
        var suggested = Assert.Single(await ReadHistoryAsync(editor, seed.SetId, renamed, $"{Guid.NewGuid()} | кабель ввг"));
        Assert.Equal(renamed, suggested.MaterialKey);
        Assert.Equal(certificate.Id, suggested.QualityDocumentId);
    }

    [Theory]
    [InlineData(false, "Артикул")]
    [InlineData(true, "Артикул")]
    [InlineData(true, "АртикулПоставщика")]
    public async Task HistorySuggestion_TreatsUuidInStringArticleAsOneTextComponent(bool mixed, string key)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'{{key}}','type':'string','tags':['identity:1']},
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
                    {'fields':[{'key':'{{key}}','type':'complex','typeId':'{{catalog.Id}}','tags':['identity:1']},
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task HistorySuggestion_PreservesEvidenceWhenAnArticleSlotIsEmpty(bool legacyManufacturer, bool batchFirst)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", "OptionalArticleMakers",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'{{(batchFirst ? "VendorSku" : "Артикул")}}','title':'Артикул',
              'type':'string','tags':['identity:{{(batchFirst ? 3 : 1)}}']},
              {'key':'Наименование','type':'string','tags':['identity:2']},
              {'key':'Партия','type':'string','tags':['identity:{{(batchFirst ? 1 : 3)}}']},
              {'key':'Производитель','type':'complex','typeId':'{{makers.Id}}','tags':['identity:4']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        const string makerName = "Завод «Север»";
        var maker = await m.Send(new CreateCommonDataEntryCommand(makerName, makers.Id, J("{}"), CatalogScope.System, null));
        var otherMaker = await m.Send(new CreateCommonDataEntryCommand("Завод «Восток»", makers.Id, J("{}"),
            CatalogScope.System, null));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-UUID");
        var byName = await AddCertAsync(scope, seed.CertTypeId, "QA-NAME");
        var article = Guid.NewGuid().ToString();
        var otherArticle = Guid.NewGuid().ToString();
        var competitorArticle = Guid.NewGuid().ToString();
        var batch = Guid.NewGuid().ToString();
        var otherBatch = Guid.NewGuid().ToString();
        var sharedBatch = Guid.NewGuid().ToString();
        var partialHistoryBatch = Guid.NewGuid().ToString();
        var secondPartialHistoryBatch = Guid.NewGuid().ToString();
        var makerKey = maker.Id.ToString();
        var oldMaker = legacyManufacturer ? makerName : makerKey;
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [
                new(Key(article, "кабель ввг", batch, oldMaker), null),
                new(Key(competitorArticle, "кабель ввг", null, oldMaker), null),
                new(Key(null, "синий гибкий", partialHistoryBatch, oldMaker), null),
                new(Key(null, "длинный наружный", secondPartialHistoryBatch, oldMaker), null),
            ], certificate.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [
                new(Key(null, "провод", null, oldMaker), null),
                new(Key(null, "муфта", null, oldMaker), null),
                new(Key(null, "шкаф управления", sharedBatch, oldMaker), null),
            ], byName.Id));

        var withoutBatch = Key(article, "кабель ввг", null, makerKey);
        var renamed = Key(article, "провод", null, makerKey);
        var withoutArticle = Key(null, "кабель ввг", null, makerKey);
        var addedArticle = Key(otherArticle, "муфта", null, makerKey);
        var articleBeatsBatch = Key(competitorArticle, "шкаф управления", sharedBatch, makerKey);
        var keys = new[]
        {
            withoutBatch, renamed, withoutArticle, addedArticle, articleBeatsBatch,
            Key(otherArticle, "изолятор", sharedBatch, makerKey),
            Key(null, "изолятор", sharedBatch, makerKey),
            Key(null, "изолятор", batch, makerKey),
            Key(otherArticle, "кабель ввг", batch, makerKey),
            Key(article, "кабель ввг", otherBatch, makerKey),
            Key("другой", "кабель ввг", batch, makerKey),
            Key(batch, "крепление", null, makerKey),
            Key(null, "синий гибкий длинный наружный", null, makerKey),
            Key(article, "кабель ввг", null, otherMaker.Id.ToString()),
        };
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        var suggestions = (await ReadHistoryAsync(editor, seed.SetId, keys))
            .ToDictionary(item => item.MaterialKey, item => item.QualityDocumentId);
        Assert.Equal(
            new[] { withoutBatch, renamed, withoutArticle, addedArticle, articleBeatsBatch }.Order(StringComparer.Ordinal),
            suggestions.Keys.Order(StringComparer.Ordinal));
        Assert.Equal(certificate.Id, suggestions[withoutBatch]);
        Assert.Equal(certificate.Id, suggestions[renamed]);
        Assert.Equal(certificate.Id, suggestions[withoutArticle]);
        Assert.Equal(byName.Id, suggestions[addedArticle]);
        Assert.Equal(certificate.Id, suggestions[articleBeatsBatch]);

        string Key(string? article, string name, string? batch, string maker) =>
            IdentityKey.From(batchFirst ? [batch, name, article, maker] : [article, name, batch, maker]);
    }
}
