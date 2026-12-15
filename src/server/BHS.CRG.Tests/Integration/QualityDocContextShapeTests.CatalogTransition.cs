using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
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
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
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
            Assert.True((await ReadFirstRowAsync(act.Id, key)).TryGetProperty("Качество", out _));
        }

        var inventory = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()),
            item => item.Catalog == CoreRecordTypes.NomenclatureCode);
        var result = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.False(result.NeedsCreation);
        Assert.Contains("ключ подбора документов качества", result.Reason);
        Assert.Equal(result.Reason, inventory.Reason);
        Assert.Equal(catalog.Id, inventory.RootId);
        using var read = fixture.Services.CreateScope();
        var types = read.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        Assert.True(JsonElement.DeepEquals(original.RootElement, (await types.GetByIdAsync(catalog.Id))!.Schema.RootElement));
        foreach (var key in new[] { "Строки", "Материалы" })
            Assert.Equal("QA-PROJECTION", (await ReadFirstRowAsync(act.Id, key)).GetProperty("Качество").GetProperty("displayName").GetString());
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
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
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

        var projection = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Nomenclature));
        Assert.False(projection.NeedsCreation);
        Assert.Contains("ключ подбора документов качества", projection.Reason);
        var inventory = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()),
            item => item.Catalog == CoreRecordTypes.NomenclatureCode);
        Assert.Equal(projection.Reason, inventory.Reason);
        Assert.Equal(expectedCertificate, await ReadCertificateAsync());

        async Task<string?> ReadCertificateAsync()
        {
            using var read = fixture.Services.CreateScope();
            var value = (JsonElement)(await BuildAsync(read, act.Id)).Context.Data["Вложение"]!;
            var row = value.GetProperty("ЕдиницаИзмерения");
            return row.TryGetProperty("Качество", out var certificate) ? certificate.GetProperty("displayName").GetString() : null;
        }
    }

    [Fact]
    public async Task CertificateRows_IncludeUntypedCsvAndMatchReferenceInMaterializedSubtype()
    {
        TypstRequired.Ensure();
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
        var plain = await m.Send(new CreateDocumentTypeCommand("Основа строки", "CSVBase", DocumentTypeKind.Composite,
            null, J("{'fields':[]}")));
        var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип материала", "CSVMaterial", DocumentTypeKind.Composite,
            plain.Id, J($$"""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с CSV", "CSVAct", DocumentTypeKind.Document,
            null, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'ПростойCSV','type':'array'},{'key':'ТипизированныйCSV','type':'array','typeId':'{{plain.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "ПростойCSV", "A\ncoupling\n", new() { ["Артикул"] = "A" });
        await BindAsync(scope, act.Id, "ТипизированныйCSV", "A,U\nflange,Штука\n", new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        }, subtype.Id);
        var textCert = await AddCertAsync(scope, seed.CertTypeId, "QA-TEXT");
        var exactCert = await AddCertAsync(scope, seed.CertTypeId, "QA-SUBTYPE");
        var exactKey = $"flange | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("coupling | ", null)], textCert.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new(exactKey, null)], exactCert.Id));
        await m.Send(new SetRecordArchiveCommand(unit.Id, true));

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", CorePermissions.DataSetsRead);
        var path = $"/api/quality-docs/materials/{act.Id}";
        var rows = (await reader.GetFromJsonAsync<QualityMaterialRow[]>(path))!;
        Assert.Contains(rows, row => row.Key == "coupling | ");
        var exact = Assert.Single(rows, row => row.Key == exactKey);
        Assert.Equal("flange | ", exact.LegacyKey);
        Assert.Equal("flange · Штука", exact.Label);
        Assert.Equal(["flange"], exact.IdValues);
        using var withoutSourceAccess = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read");
        Assert.Empty((await withoutSourceAccess.GetFromJsonAsync<QualityMaterialRow[]>(path))!);

        var built = await BuildAsync(scope, act.Id);
        var generator = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorFactory>().Create(OutputFormat.Pdf);
        var bytes = await generator.GenerateAsync(new("""
            #let d = json("data.json")
            #d.at("ПростойCSV").at(0).at("Качество").at("displayName") /
            #d.at("ТипизированныйCSV").at(0).at("Качество").at("displayName")
            """, OutputFormat.Pdf, built.Context));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
        Assert.Contains("QA-TEXT", pdf.GetPage(1).Text);
        Assert.Contains("QA-SUBTYPE", pdf.GetPage(1).Text);
    }

    [Fact]
    public async Task IdentityImpact_WarnsForUntypedCsvEvenWhenCatalogRowKeepsItsKey()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Марка','type':'string'},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var csvType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "UntypedCsvQualityAct",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Строки','type':'array'}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, csvType.Id));
        await BindAsync(scope, act.Id, "Строки", "A,B\ncoupling,other\n", new() { ["Артикул"] = "A", ["Марка"] = "B" });
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        await records.AddAsync(DomainObject.Create(seed.MaterialTypeId, "Муфта", J("{'Артикул':'coupling','Марка':'coupling'}"),
            CatalogScope.System, null));
        await records.SaveChangesAsync();
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-UNTYPED-IMPACT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("coupling", null)], cert.Id));
        Assert.True(((JsonElement)(await BuildAsync(scope, act.Id)).Context.Data["Строки"]!).EnumerateArray().Single()
            .TryGetProperty("Качество", out _));

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string'},
              {'key':'Марка','type':'string','tags':['identity']},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var response = await reader.PostAsJsonAsync($"/api/document-types/{seed.MaterialTypeId}/identity-impact",
            new { schema = draft.RootElement.GetRawText() });
        response.EnsureSuccessStatusCode();
        var impact = (await response.Content.ReadFromJsonAsync<IdentityImpact>())!;
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
    }

    [Fact]
    public async Task IdentityImpact_UsesCurrentAndProposedFieldsOfReferencedDocuments()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var firstUnit = await CreateUnitAsync(scope, units.Id, "Штука");
        var nextUnit = await CreateUnitAsync(scope, units.Id, "Комплект");
        using var referenceSchema = J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
                {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, referenceSchema));
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник единицы", "UnitSource",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}""")));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(source.Id, UnitData(firstUnit.Id)));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'Муфта','Единица':{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'Единица'} }]}
            """)));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-DOCUMENT-FIELD");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new($"муфта | {firstUnit.Id}", null)], cert.Id));
        Assert.True(await HasCertificateAsync());

        using var textSchema = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var proposedSource = UnitData(nextUnit.Id);
        var schemaImpact = await m.Send(new IdentityImpactQuery(seed.MaterialTypeId, textSchema));
        var dataImpact = await m.Send(new IdentityImpactQuery(seed.MaterialTypeId, referenceSchema,
            [new(source.Id, proposedSource.RootElement)]));
        Assert.True(schemaImpact.Changed);
        Assert.Equal(1, schemaImpact.AffectedLinks);
        Assert.True(dataImpact.Changed);
        Assert.Equal(1, dataImpact.AffectedLinks);
        Assert.True(await HasCertificateAsync());

        async Task<bool> HasCertificateAsync() => ((JsonElement)(await BuildAsync(scope, act.Id)).Context.Data["Материалы"]!)
            .EnumerateArray().Single().TryGetProperty("Качество", out _);
    }

    private static JsonDocument UnitData(Guid unitId) => J($$"""{'Единица':{'$ref':'catalog','entryId':'{{unitId}}'} }""");

    private static async Task<DomainObject> CreateUnitAsync(IServiceScope scope, Guid unitType, string name)
    {
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var record = DomainObject.Create(unitType, name, JsonSerializer.SerializeToDocument(new { Наименование = name }), CatalogScope.System, null);
        await records.AddAsync(record);
        await records.SaveChangesAsync();
        return record;
    }

    private static async Task<BuiltGenerationContext> BuildAsync(IServiceScope scope, Guid documentId)
    {
        var doc = (await M(scope).Send(new GetDocumentInstanceQuery(documentId)))!;
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        return await builder.BuildAsync(DocumentView.From(doc), TestAccess.All, await builder.LoadSchemasAsync(default), default);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_ChecksOnlyEnabledCsvVariants(bool materialVariants)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var active = await m.Send(new CreateDocumentTypeCommand("Подключённый вариант", "ActiveCsvVariant",
            DocumentTypeKind.Composite, null, PartSchema("string")));
        var disabled = await m.Send(new CreateDocumentTypeCommand("Отключённый вариант", "DisabledCsvVariant",
            DocumentTypeKind.Composite, null, PartSchema("string")));
        var union = await m.Send(new CreateDocumentTypeCommand("Выбор варианта CSV", "UnionCsvVariant",
            DocumentTypeKind.Composite, null, J($$"""
                {'tags':['type.union'],'fields':[{'key':'Active','type':'complex','typeId':'{{active.Id}}'},
                  {'key':'Disabled','type':'complex','typeId':'{{disabled.Id}}'}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из вариантов CSV", "UnionCsvAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Строки','type':'array','typeId':'{{union.Id}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var discriminator = new MaterializeDiscriminatorConfig("Type", MaterializeDiscriminatorConfig.ByTypeCode,
            new() { ["Active"] = [actType.Id] });
        await BindAsync(scope, act.Id, "Строки", $"A,Type\n17,{actType.Code}\n",
            new() { ["Active"] = Inline(active.Id), ["Disabled"] = Inline(disabled.Id) }, union.Id, discriminator);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-ACTIVE-CSV-VARIANT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], cert.Id));
        var original = await ReadFirstRowAsync(act.Id, "Строки");
        Assert.True(original.GetProperty("Active").TryGetProperty("Качество", out _));
        Assert.False(original.TryGetProperty("Disabled", out _));

        using var draft = PartSchema("number");
        var forDisabled = await ReadIdentityImpactAsync(disabled.Id, draft);
        Assert.Equal(materialVariants, forDisabled.Changed);
        Assert.Equal(0, forDisabled.AffectedLinks);
        Assert.Equal(0, forDisabled.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(disabled.Id, draft));
        Assert.True(JsonElement.DeepEquals(original, await ReadFirstRowAsync(act.Id, "Строки")));

        var forActive = await ReadIdentityImpactAsync(active.Id, draft);
        Assert.Equal(1, forActive.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(active.Id, draft));
        var changed = (await ReadFirstRowAsync(act.Id, "Строки")).GetProperty("Active");
        Assert.Equal(17, changed.GetProperty("Артикул").GetInt32());
        Assert.False(changed.TryGetProperty("Качество", out _));

        JsonDocument PartSchema(string type) => materialVariants
            ? J($$"""{"fields":[{"key":"Артикул","type":"{{type}}","tags":["identity"]},{"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}""")
            : J($$"""{'fields':[{'key':'Артикул','type':'{{type}}'}]}""");
        static string Inline(Guid typeId) => "@@inline:" + JsonSerializer.Serialize(new
        {
            typeId, fields = new Dictionary<string, string> { ["Артикул"] = "A" },
        });
    }

    private static async Task BindAsync(IServiceScope scope, Guid owner, string? target, string csv,
        Dictionary<string, string> mapping, Guid? materializedType = null, MaterializeDiscriminatorConfig? discriminator = null)
    {
        var data = scope.ServiceProvider.GetRequiredService<IDataSetService>();
        var title = target ?? "Скалярные поля";
        var upload = await data.UploadFileAsync(new UploadFileInput(Encoding.UTF8.GetBytes(csv),
            title + ".csv", "text/csv", "Материалы", "System", null), default);
        var detected = Assert.Single(await data.DetectSourceCandidatesAsync(upload.Id, TestAccess.All, default));
        var source = await data.CreateSourceAsync(upload.Id, new CreateSourceInput(title, detected.SheetOrPath, null), TestAccess.All, default);
        if (materializedType is { } type)
            await data.SetMaterializationAsync(source.Id, type, mapping, discriminator, null, default);
        await data.CreateBindingAsync(new CreateBindingInput(owner, source.Id, target, materializedType is null ? mapping : null), default);
    }
}
