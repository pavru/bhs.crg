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
            Assert.True((await ReadCsvRowAsync(docId, "Материалы")).TryGetProperty("Качество", out _));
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
        Assert.False((await ReadCsvRowAsync(untyped.Id, "Материалы")).TryGetProperty("Качество", out _));
        Assert.True((await ReadCsvRowAsync(typed.Id, "Материалы")).TryGetProperty("Качество", out _));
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
        Assert.True((await ReadCsvRowAsync(act.Id, "Строки")).TryGetProperty("Качество", out _));

        using var sameKey = Schema("string", "OLD-LOT.");
        Assert.False((await ReadIdentityImpactAsync(row.Id, sameKey)).Changed);
        using var draft = changeType ? Schema("number", "old-lot") : Schema("string", "new-lot");
        var impact = await ReadIdentityImpactAsync(row.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(row.Id, draft));
        var after = await ReadCsvRowAsync(act.Id, "Строки");
        Assert.False(after.TryGetProperty("Качество", out _));
        if (changeType) Assert.Equal(17, after.GetProperty("Артикул").GetInt32());
        else Assert.Equal("new-lot", after.GetProperty("Партия").GetString());

        static JsonDocument Schema(string articleType, string lot) => J($$"""
            {'fields':[{'key':'Артикул','type':'{{articleType}}'},
              {'key':'Партия','type':'string','defaultValue':'{{lot}}'}]}
            """);
    }

    private async Task<JsonElement> ReadCsvRowAsync(Guid id, string field)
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
