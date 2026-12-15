using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData("{}", true)]
    [InlineData("{'Номер':'Ручной'}", false)]
    [InlineData(null, false)]
    public async Task IdentityImpact_UsesResolvedQualityFieldBeforeDecidingWhetherToAutofill(
        string? storedValue, bool expectedAutofill)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var requisites = await m.Send(new CreateDocumentTypeCommand("Реквизиты качества", "ReferencedQualityDetails",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Номер','type':'string'}]}")));
        using var current = MaterialSchema("Артикул", "Марка");
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, current));
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник реквизитов", "QualityRequisitesSource",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Реквизиты','type':'complex','typeId':'{{requisites.Id}}'}]}
                """)));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        if (storedValue is not null)
            await m.Send(new UpdateRequisitesCommand(source.Id, J($$"""{'Реквизиты':{{storedValue}} }""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'},
              {'Артикул':'Муфта','Марка':'Другая','Качество':{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'Реквизиты'} }]}
            """)));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-FROM-LINK");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта", null)], cert.Id));

        await AssertQualityAsync(expectedAutofill);
        using var draft = MaterialSchema("Марка", "Артикул");
        var impact = await ReadIdentityImpactAsync(seed.MaterialTypeId, draft);
        Assert.True(impact.Changed);
        Assert.Equal(expectedAutofill ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        await AssertQualityAsync(false);

        JsonDocument MaterialSchema(string activeKey, string otherKey) => J($$"""
            {'fields':[{'key':'{{activeKey}}','type':'string','tags':['identity']},
              {'key':'{{otherKey}}','type':'string'},
              {'key':'Качество','type':'complex','typeId':'{{requisites.Id}}','tags':['material.qualityDocLink']}]}
            """);

        async Task AssertQualityAsync(bool filled)
        {
            using var read = fixture.Services.CreateScope();
            var rows = (JsonElement)(await BuildAsync(read, act.Id)).Context.Data["Материалы"]!;
            Assert.Equal("QA-FROM-LINK", rows[0].GetProperty("Качество").GetProperty("displayName").GetString());
            var quality = rows[1].GetProperty("Качество");
            Assert.Equal(filled, quality.TryGetProperty("displayName", out _));
            if (storedValue is null) Assert.True(quality.TryGetProperty("$ref", out _));
            else if (!expectedAutofill) Assert.Equal("Ручной", quality.GetProperty("Номер").GetString());
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_WarnsWhenCsvCanNoLongerResolveCatalogIdentity(bool useSourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Справочник единиц поставщика", "CsvLookupUnits",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Uom','type':'string','tags':['identity']},{'key':'Code','type':'string'}]}")));
        var unit = DomainObject.Create(units.Id, "Штука", J("{'Uom':'pc','Code':'1'}"), CatalogScope.System, null);
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        await records.AddAsync(unit);
        await records.SaveChangesAsync();
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "A,U\nflange,pc\n", new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Uom":"U"},"typeId":"{{units.Id}}"}""",
        }, useSourceMapping ? seed.MaterialTypeId : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-LOOKUP");
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var unrelatedSet = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Другой комплект"));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, unrelatedSet.Id, [new($"flange | {unit.Id}", null)], cert.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"flange | {unit.Id}", null)], cert.Id));
        Assert.True(await HasCertificateAsync());

        using var sameLookup = J("""
            {'fields':[{'key':'Uom','type':'string','title':'Обозначение','tags':['identity']},{'key':'Code','type':'string'}]}
            """);
        Assert.False((await ReadIdentityImpactAsync(units.Id, sameLookup)).Changed);
        using var newLookup = J("{'fields':[{'key':'Uom','type':'string'},{'key':'Code','type':'string','tags':['identity']}]}");
        var impact = await ReadIdentityImpactAsync(units.Id, newLookup);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(units.Id, newLookup));
        Assert.False(await HasCertificateAsync());

        async Task<bool> HasCertificateAsync()
        {
            using var read = fixture.Services.CreateScope();
            var rows = (JsonElement)(await BuildAsync(read, act.Id)).Context.Data["Материалы"]!;
            return rows[0].TryGetProperty("Качество", out _);
        }
    }

    [Fact]
    public async Task IdentityImpact_WarnsWhenUntypedCsvTargetDisappears()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "RemovedCsvTargetAct",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Строки','type':'array'}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "Строки", "A\ncoupling\n", new() { ["Артикул"] = "A" });
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-TARGET");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("coupling", null)], cert.Id));
        var rows = (JsonElement)(await BuildAsync(scope, act.Id)).Context.Data["Строки"]!;
        Assert.True(rows[0].TryGetProperty("Качество", out _));

        using var draft = J("{'fields':[{'key':'СтрокиАкта','type':'array'}]}");
        var impact = await ReadIdentityImpactAsync(actType.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        using var read = fixture.Services.CreateScope();
        Assert.False((await BuildAsync(read, act.Id)).Context.Data.ContainsKey("Строки"));
    }

    [Fact]
    public async Task IdentityImpact_WarnsOnlyForUntypedCsvWhenAReferenceKeyBecomesAmbiguous()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
        using var material = J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, material));
        var secondary = await m.Send(new CreateDocumentTypeCommand("Другой материал", "OtherCsvMaterial",
            DocumentTypeKind.Composite, null, J("""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var untypedAct = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "UntypedReferenceCsvAct",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Материалы','type':'array'}]}")));
        var untyped = await m.Send(new AddDocumentToSetCommand(seed.SetId, untypedAct.Id));
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var typedSet = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Типизированный комплект"));
        var typed = await m.Send(new AddDocumentToSetCommand(typedSet.Id, seed.ActTypeId));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-UNTYPED-REFERENCE");
        var link = new MaterialLinkInput($"flange | {unit.Id}", null);
        var mapping = new Dictionary<string, string>
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        };
        foreach (var (docId, setId) in new[] { (untyped.Id, seed.SetId), (typed.Id, typedSet.Id) })
        {
            await BindAsync(scope, docId, "Материалы", "A,U\nflange,Штука\n", mapping);
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, setId, [link], cert.Id));
            Assert.True((await ReadFirstRowAsync(docId, "Материалы")).TryGetProperty("Качество", out _));
        }

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']},{'key':'Единица','type':'string'}]}
            """);
        var impact = await ReadIdentityImpactAsync(secondary.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(secondary.Id, draft));
        Assert.False((await ReadFirstRowAsync(untyped.Id, "Материалы")).TryGetProperty("Качество", out _));
        Assert.True((await ReadFirstRowAsync(typed.Id, "Материалы")).TryGetProperty("Качество", out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IdentityImpact_WarnsWhenEffectiveCsvRowChangesKeyValues(bool useSourceMapping, bool changeType)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Партия','type':'string','tags':['identity:2']},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var baseRow = await m.Send(new CreateDocumentTypeCommand("Основа строки CSV", "KeyCsvBaseRow",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var row = await m.Send(new CreateDocumentTypeCommand("Строка CSV", "KeyCsvRow",
            DocumentTypeKind.Composite, baseRow.Id, Schema("string", "old-lot")));
        var declared = useSourceMapping ? baseRow.Id : row.Id;
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "EffectiveKeyCsvAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Строки','type':'array','typeId':'{{declared}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "Строки", "A\n17\n", new() { ["Артикул"] = "A" }, useSourceMapping ? row.Id : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-ROW-SCHEMA");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17 | old-lot", null)], cert.Id));
        var original = await ReadFirstRowAsync(act.Id, "Строки");
        Assert.True(original.TryGetProperty("Качество", out _));
        using var text = Schema("text", "old-lot");
        Assert.False((await ReadIdentityImpactAsync(row.Id, text)).Changed);
        await m.Send(new UpdateDocumentTypeSchemaCommand(row.Id, text));
        Assert.True(JsonElement.DeepEquals(original, await ReadFirstRowAsync(act.Id, "Строки")));

        using var sameKey = Schema("text", "OLD-LOT.");
        Assert.False((await ReadIdentityImpactAsync(row.Id, sameKey)).Changed);
        using var draft = changeType ? Schema("number", "old-lot") : Schema("string", "new-lot");
        var impact = await ReadIdentityImpactAsync(row.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(row.Id, draft));
        var after = await ReadFirstRowAsync(act.Id, "Строки");
        Assert.False(after.TryGetProperty("Качество", out _));
        if (changeType) Assert.Equal(17, after.GetProperty("Артикул").GetInt32());
        else Assert.Equal("new-lot", after.GetProperty("Партия").GetString());

        static JsonDocument Schema(string articleType, string lot) => J($$"""
            {'fields':[{'key':'Артикул','type':'{{articleType}}'},
              {'key':'Партия','type':'string','defaultValue':'{{lot}}'}]}
            """);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task IdentityImpact_WarnsWhenInlineCsvChangesKeyValues(bool scalar, bool useSourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Партия','type':'string','tags':['identity:2']},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var part = await m.Send(new CreateDocumentTypeCommand("Часть строки", "InlineCsvPart",
            DocumentTypeKind.Composite, null, PartSchema("string")));
        var row = await m.Send(new CreateDocumentTypeCommand("Строка CSV", "InlineCsvRow", DocumentTypeKind.Composite,
            null, J($$"""{'fields':[{'key':'Материал','type':'complex','typeId':'{{part.Id}}'}]}""")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "InlineCsvAct", DocumentTypeKind.Document,
            null, J($$"""
                {'fields':[{'key':'Строки','type':'array','typeId':'{{row.Id}}'},
                  {'key':'Материал','type':'complex','typeId':'{{part.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var token = "@@inline:" + JsonSerializer.Serialize(new
        {
            typeId = part.Id,
            fields = new Dictionary<string, string> { ["Артикул"] = "A", ["Партия"] = "P" },
        });
        await BindAsync(scope, act.Id, scalar ? null : "Строки", "A,P\n17,old-lot\n", new() { ["Материал"] = token },
            useSourceMapping ? row.Id : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-INLINE");
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var unrelatedSet = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Другой комплект"));
        foreach (var setId in new[] { seed.SetId, unrelatedSet.Id })
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, setId, [new("17 | old-lot", null)], cert.Id));
        Assert.True((await ReadPartAsync()).TryGetProperty("Качество", out _));

        using var unrelatedDraft = PartSchema("string", "number");
        Assert.False((await ReadIdentityImpactAsync(part.Id, unrelatedDraft)).Changed);
        using var draft = PartSchema("number");
        var impact = await ReadIdentityImpactAsync(part.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(part.Id, draft));
        var after = await ReadPartAsync();
        Assert.Equal(17, after.GetProperty("Артикул").GetInt32());
        Assert.False(after.TryGetProperty("Качество", out _));

        async Task<JsonElement> ReadPartAsync()
        {
            if (!scalar) return (await ReadFirstRowAsync(act.Id, "Строки")).GetProperty("Материал");
            using var read = fixture.Services.CreateScope();
            return (JsonElement)(await BuildAsync(read, act.Id)).Context.Data["Материал"]!;
        }

        static JsonDocument PartSchema(string sku, string extra = "string") => J($$"""
            {'fields':[{'key':'Артикул','type':'{{sku}}'},{'key':'Партия','type':'string'},
              {'key':'Примечание','type':'{{extra}}'}]}
            """);
    }

    [Fact]
    public async Task IdentityImpact_UsesNewDeclaredTypeOfStoredUntypedRows()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var plain = await m.Send(new CreateDocumentTypeCommand("Строка реестра", "PlainRequisiteRow",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Артикул','type':'string'},{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с реквизитами", "UntypedRequisiteAct",
            DocumentTypeKind.Document, null, ActSchema("Строки", "")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-STORED-ROWS");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"flange | {unit.Id}", null)], cert.Id));
        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, "id.document.edit");
        using var requisites = J($$"""
            {'Строки':[{'Артикул':'flange','Единица':{'$ref':'catalog','entryId':'{{unit.Id}}'} }]}
            """);
        using var write = await http.PutAsJsonAsync($"/api/document-sets/{seed.SetId}/documents/{act.Id}/requisites", requisites.RootElement);
        write.EnsureSuccessStatusCode();
        Assert.True((await ReadFirstRowAsync(act.Id, "Строки")).TryGetProperty("Качество", out _));

        var typeAnnotation = $",'typeId':'{plain.Id}'";
        using var harmless = ActSchema("Примечания", typeAnnotation);
        Assert.False((await ReadIdentityImpactAsync(actType.Id, harmless)).Changed);
        using var draft = ActSchema("Строки", typeAnnotation);
        var impact = await ReadIdentityImpactAsync(actType.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        using var update = await http.PutAsJsonAsync($"/api/document-types/{actType.Id}/schema", new { schema = draft.RootElement.GetRawText() });
        update.EnsureSuccessStatusCode();
        Assert.False((await ReadFirstRowAsync(act.Id, "Строки")).TryGetProperty("Качество", out _));

        static JsonDocument ActSchema(string key, string typeAnnotation) => J($$"""
            {'fields':[{'key':'Строки','type':'array'{{(key == "Строки" ? typeAnnotation : "")}}},
              {'key':'Примечания','type':'array'{{(key == "Примечания" ? typeAnnotation : "")}}}]}
            """);
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 8)]
    public async Task IdentityImpact_UsesVisibleQualityLibraryReferences(bool visible, int baseHops)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema("Артикул", "Марка")));
        var register = await m.Send(new CreateDocumentTypeCommand("Ведомость качества", "ReferencedQualityRegister",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Строки','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var another = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Другой комплект"));
        const string rowData = "{'Артикул':'Муфта','Марка':'Фланец'}";
        var row = rowData;
        if (baseHops > 0)
        {
            var catalog = await m.Send(new CreateDocumentTypeCommand("Карточки поставщика", "QualityLibrarySupplierRows",
                DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}")));
            var entry = await m.Send(new CreateCommonDataEntryCommand("Базовая карточка", catalog.Id,
                J(rowData), CatalogScope.System, null));
            for (var hop = 0; hop < baseHops; hop++)
                entry = await m.Send(new CreateCommonDataEntryCommand($"Карточка {hop + 1}", catalog.Id,
                    J($$"""{'_baseRef':{'kind':'catalog','id':'{{entry.Id}}'} }"""), CatalogScope.System, null));
            row = $$"""{'$ref':'catalog','entryId':'{{entry.Id}}'}""";
        }
        var library = await m.Send(new CreateQualityDocumentCommand(register.Id, "Ведомость",
            J($$"""{'Строки':[{{row}}]}"""), CatalogScope.Set,
            visible ? seed.SetId : another.Id, QualityDocSource.Manual, null, null, null));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'Ведомость','type':'doc-ref','typeId':'{{register.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-FROM-LIBRARY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта", null)], cert.Id));
        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, "id.document.edit");
        using var requisites = J($$"""
            {'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'}],
              'Ведомость':{'$ref':'instance','instanceId':'{{library.Id}}'} }
            """);
        using var write = await http.PutAsJsonAsync($"/api/document-sets/{seed.SetId}/documents/{act.Id}/requisites", requisites.RootElement);
        write.EnsureSuccessStatusCode();
        Assert.Equal(visible, await HasNestedCertificateAsync());

        using var draft = MaterialSchema("Марка", "Артикул");
        var impact = await ReadIdentityImpactAsync(seed.MaterialTypeId, draft);
        Assert.True(impact.Changed);
        Assert.Equal(visible ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(visible ? 1 : 0, impact.ConflictingLinks);
        using var save = await http.PutAsJsonAsync($"/api/document-types/{seed.MaterialTypeId}/schema", new { schema = draft.RootElement.GetRawText() });
        save.EnsureSuccessStatusCode();
        Assert.False(await HasNestedCertificateAsync());

        async Task<bool> HasNestedCertificateAsync()
        {
            using var read = fixture.Services.CreateScope();
            var data = (await BuildAsync(read, act.Id)).Context.Data;
            Assert.True(((JsonElement)data["Материалы"]!)[0].TryGetProperty("Качество", out _));
            return ((JsonElement)data["Ведомость"]!).TryGetProperty("Строки", out var rows)
                && rows[0].TryGetProperty("Качество", out _);
        }

        static JsonDocument MaterialSchema(string key, string other) => J($$"""
            {'fields':[{'key':'{{key}}','type':'string','tags':['identity']},{'key':'{{other}}','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
    }

    [Fact]
    public async Task IdentityImpact_IgnoresTabularBindingReplacedByALaterSource()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var parent = await m.Send(new CreateDocumentTypeCommand("Строка реестра", "EffectiveBindingRow",
            DocumentTypeKind.Composite, null, RowSchema("string")));
        var child = await m.Send(new CreateDocumentTypeCommand("Строка старого CSV", "OverriddenBindingRow",
            DocumentTypeKind.Composite, parent.Id, J("{'fields':[]}")));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Строки','type':'array','typeId':'{{parent.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var mapping = new Dictionary<string, string> { ["Артикул"] = "A" };
        await BindAsync(scope, act.Id, "Строки", "A\n29\n", mapping, child.Id);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-ACTIVE-CSV");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], cert.Id));
        using var draft = RowSchema("number");
        Assert.Equal(1, (await ReadIdentityImpactAsync(child.Id, draft)).UnverifiedLinks);

        await BindAsync(scope, act.Id, "Строки", "A\n17\n", mapping);
        var before = await ReadFirstRowAsync(act.Id, "Строки");
        Assert.Equal("QA-ACTIVE-CSV", before.GetProperty("Качество").GetProperty("displayName").GetString());
        var impact = await ReadIdentityImpactAsync(child.Id, draft);
        Assert.False(impact.Changed);
        Assert.Equal(0, impact.AffectedLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(child.Id, draft));
        Assert.True(JsonElement.DeepEquals(before, await ReadFirstRowAsync(act.Id, "Строки")));

        static JsonDocument RowSchema(string type) => J($$"""{'fields':[{'key':'Артикул','type':'{{type}}'}]}""");
    }

    private async Task<JsonElement> ReadFirstRowAsync(Guid id, string field)
    {
        using var read = fixture.Services.CreateScope();
        return ((JsonElement)(await BuildAsync(read, id)).Context.Data[field]!)[0];
    }

    private async Task<IdentityImpact> ReadIdentityImpactAsync(Guid id, JsonDocument draft)
    {
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var response = await reader.PostAsJsonAsync($"/api/document-types/{id}/identity-impact",
            new { schema = draft.RootElement.GetRawText() });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<IdentityImpact>())!;
    }
}
