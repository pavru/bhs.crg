using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task CatalogProjection_PreservesCertificatesOnTypedAndUntypedCsvRows()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'ЕдиницаИзмерения','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        using var original = J("""
            {'tags':['role.nomenclature'],'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var catalog = await m.Send(new CreateDocumentTypeCommand("Старая номенклатура", "OldQualityNomenclature",
            DocumentTypeKind.Composite, null, original, TypeOwner.Core));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Строки','type':'array'},{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-PROJECTION");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"flange | {unit.Id}", null)], cert.Id));
        var mapping = new Dictionary<string, string>
        {
            ["Наименование"] = "A",
            ["ЕдиницаИзмерения"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        };
        foreach (var key in new[] { "Строки", "Материалы" })
        {
            await BindAsync(scope, act.Id, key, "A,U\nflange,Штука\n", mapping);
            Assert.Equal("QA-PROJECTION", CertificateName(await ReadPreparedCsvRowAsync(act.Id, key)));
        }

        await CheckDeferredCatalogProjectionAsync(scope, catalog.Id, original);
        foreach (var key in new[] { "Строки", "Материалы" })
            Assert.Equal("QA-PROJECTION", CertificateName(await ReadPreparedCsvRowAsync(act.Id, key)));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task CatalogProjection_ChecksNewTypeOfExistingNestedRequisites(bool gainsReferenceComponent)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var titleKey = gainsReferenceComponent ? "Наименование" : "Артикул";
        var referenceShape = $$"""'type':'complex','typeId':'{{units.Id}}'""";
        var materialUnitShape = gainsReferenceComponent ? "'type':'string'" : referenceShape;
        if (gainsReferenceComponent)
        {
            var unitSchema = JsonNode.Parse(units.Schema.RootElement.GetRawText())!.AsObject();
            var unitFields = unitSchema["fields"]!.AsArray();
            unitFields.Add(JsonNode.Parse($$"""{"key":"Ед","type":"complex","typeId":"{{units.Id}}","tags":["identity:2"]}"""));
            unitFields.Add(JsonNode.Parse("""{"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}"""));
            await m.Send(new UpdateDocumentTypeSchemaCommand(units.Id, JsonSerializer.SerializeToDocument(unitSchema)));
        }
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'{{titleKey}}','type':'string','tags':['identity:1']},
              {'key':'Ед',{{materialUnitShape}},'tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        using var original = J("""
            {'tags':['role.nomenclature'],'fields':[{'key':'Наименование','type':'string','tags':['identity:1']}]}
            """);
        var catalog = await m.Send(new CreateDocumentTypeCommand("Старая номенклатура", "OldNestedQualityNomenclature",
            DocumentTypeKind.Composite, null, original, TypeOwner.Core));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Вложение','type':'complex','typeId':'{{catalog.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-NESTED-PROJECTION");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"flange | {unit.Id}", null)], cert.Id));
        var expectedCertificate = cert.DisplayName;
        if (gainsReferenceComponent)
        {
            var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY-PROJECTION");
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("flange | ", null)], legacy.Id));
            expectedCertificate = legacy.DisplayName;
        }
        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.edit");
        using var requisites = J($$"""
            {'Вложение':{'Наименование':'Хомут','ЕдиницаИзмерения':
              {'{{titleKey}}':'flange','Ед':{'$ref':'catalog','entryId':'{{unit.Id}}'} } } }
            """);
        using var saved = await http.PutAsJsonAsync($"/api/document-sets/{seed.SetId}/documents/{act.Id}/requisites", requisites.RootElement);
        saved.EnsureSuccessStatusCode();
        Assert.Equal(expectedCertificate, await ReadCertificateAsync());

        await CheckDeferredCatalogProjectionAsync(scope, catalog.Id, original);
        Assert.Equal(expectedCertificate, await ReadCertificateAsync());

        async Task<string?> ReadCertificateAsync()
        {
            using var read = fixture.Services.CreateScope();
            var value = (JsonElement)(await BuildPreparedAsync(read, act.Id)).Data["Вложение"]!;
            var row = value.GetProperty("ЕдиницаИзмерения");
            return row.TryGetProperty("Качество", out var certificate) ? certificate.GetProperty("displayName").GetString() : null;
        }
    }

    private async Task CheckDeferredCatalogProjectionAsync(IServiceScope scope, Guid catalog, JsonDocument original)
    {
        var inventory = Assert.Single(await M(scope).Send(new CoreCatalogInventoryQuery()),
            item => item.Catalog == CoreRecordTypes.NomenclatureCode);
        Assert.Equal(catalog, inventory.RootId);
        Assert.Contains("ключ подбора документов качества", inventory.Reason);
        var beforeLinks = await LinkSnapshotAsync();
        var warnings = new List<string>();
        await scope.ServiceProvider.ProjectModuleTypesAsync(warnings: warnings);
        Assert.Contains($"Справочник «{CoreRecordTypes.NomenclatureCode}» ожидает предварительной сверки: {inventory.Reason}",
            warnings);
        using var read = fixture.Services.CreateScope();
        var type = await read.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(catalog);
        Assert.True(JsonElement.DeepEquals(original.RootElement, type!.Schema.RootElement));
        Assert.Equal(beforeLinks, await LinkSnapshotAsync());

        async Task<(Guid Id, string Key, Guid Certificate)[]> LinkSnapshotAsync()
        {
            using var snapshot = fixture.Services.CreateScope();
            var links = await snapshot.ServiceProvider.GetRequiredService<IRepository<MaterialQualityLink>>().GetAllAsync();
            return links.OrderBy(link => link.Id).Select(link => (link.Id, link.MaterialKey, link.QualityDocumentId)).ToArray();
        }
    }

    [Fact]
    public async Task PreparedReferenceKeysKeepBothCertificatesInPdf()
    {
        TypstRequired.Ensure();
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var firstUnit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var secondUnit = await AddCatalogRowAsync(scope, units.Id, "Упаковка", J("{'Наименование':'Упаковка'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип материала", "QualityPdfSubtype",
            DocumentTypeKind.Composite, seed.MaterialTypeId, J("{'fields':[]}")));
        var stored = await AddCatalogRowAsync(scope, subtype.Id, "Муфта", JsonDocument.Parse(MaterialRow(secondUnit.Id)));
        var first = await AddCertAsync(scope, seed.CertTypeId, "QA-FIRST");
        var second = await AddCertAsync(scope, seed.CertTypeId, "QA-SECOND");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new($"муфта | {firstUnit.Id}")], first.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"муфта | {secondUnit.Id}")], second.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта | ")], legacy.Id));

        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник единицы", "QualityPdfSource",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(source.Id, J($$"""
            {'Единица':{'$ref':'catalog','entryId':'{{firstUnit.Id}}'} }
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, JsonDocument.Parse($$"""
            {"Материалы":[
                {"Артикул":"Муфта","Единица":{"$ref":"document","instanceId":"{{source.Id}}","fieldKey":"Единица"} },
                {"$ref":"catalog","entryId":"{{stored.Id}}"}],
              "Идентификаторы":{"_entryId":"внешняя запись","_instanceId":"внешний экземпляр"} }
            """)));

        var ctx = await BuildPreparedAsync(scope, act.Id);
        var rows = (JsonElement)ctx.Data["Материалы"]!;
        Assert.Equal(subtype.Id, rows[1].GetProperty(TypeStamper.TypeIdKey).GetGuid());
        Assert.Equal(new[] { "QA-FIRST", "QA-SECOND" }, rows.EnumerateArray().Select(CertificateName));
        var identifiers = (JsonElement)ctx.Data["Идентификаторы"]!;
        Assert.Equal("внешняя запись", identifiers.GetProperty(RefProvenance.EntryIdKey).GetString());
        Assert.Equal("внешний экземпляр", identifiers.GetProperty(RefProvenance.InstanceIdKey).GetString());
        Assert.DoesNotContain("$quality-entry-", JsonSerializer.Serialize(ctx.Data));

        var generator = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorFactory>().Create(OutputFormat.Pdf);
        var bytes = await generator.GenerateAsync(new("""
            #let rows = json("data.json").at("Материалы")
            #rows.at(0).at("Качество").at("displayName") / #rows.at(1).at("Качество").at("displayName")
            """, OutputFormat.Pdf, ctx));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
        var printed = pdf.GetPage(1).Text;
        Assert.Contains("QA-FIRST", printed);
        Assert.Contains("QA-SECOND", printed);

        Assert.Equal(printed, await ReadOrdinaryPdfAsync(scope));
        await using var projected = fixture.Services.CreateAsyncScope();
        await projected.ServiceProvider.ProjectModuleTypesAsync();
        Assert.Equal(printed, await ReadOrdinaryPdfAsync(projected));

        async Task<string> ReadOrdinaryPdfAsync(IServiceScope read)
        {
            var instance = (await M(read).Send(new GetDocumentInstanceQuery(act.Id)))!;
            var builder = read.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
            var built = await builder.BuildAsync(DocumentView.From(instance), TestAccess.All,
                await builder.LoadSchemasAsync(default), default);
            var ordinaryRows = (JsonElement)built.Context.Data["Материалы"]!;
            Assert.Equal(new[] { "QA-FIRST", "QA-SECOND" }, ordinaryRows.EnumerateArray().Select(CertificateName));
            var ordinaryPdf = await generator.GenerateAsync(new("""
                #let rows = json("data.json").at("Материалы")
                #rows.at(0).at("Качество").at("displayName") / #rows.at(1).at("Качество").at("displayName")
                """, OutputFormat.Pdf, built.Context));
            using var document = UglyToad.PdfPig.PdfDocument.Open(ordinaryPdf);
            var text = document.GetPage(1).Text;
            Assert.Contains("QA-FIRST", text);
            Assert.Contains("QA-SECOND", text);
            return text;
        }
    }
}
