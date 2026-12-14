using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task IdentityImpact_ChecksInlineCertificateCoercionInATabularBinding()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var certificateFields = await m.Send(new CreateDocumentTypeCommand("Поля сертификата", "CsvCertificateFields",
            DocumentTypeKind.Composite, null, Schema("number")));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','typeId':'{{certificateFields.Id}}','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "A,N\n17,\n", new()
        {
            ["Артикул"] = "A",
            ["Качество"] = "@@inline:" + JsonSerializer.Serialize(new
            {
                typeId = certificateFields.Id, fields = new Dictionary<string, string> { ["Примечание"] = "N" },
            }),
        });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-AUTOMATIC");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        Assert.Equal("QA-AUTOMATIC", (await ReadFirstRowAsync(act.Id, "Материалы"))
            .GetProperty("Качество").GetProperty("displayName").GetString());

        using var draft = Schema("string");
        var impact = await ReadIdentityImpactAsync(certificateFields.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(certificateFields.Id, draft));
        var quality = (await ReadFirstRowAsync(act.Id, "Материалы")).GetProperty("Качество");
        Assert.Equal("", quality.GetProperty("Примечание").GetString());
        Assert.False(quality.TryGetProperty("displayName", out _));

        static JsonDocument Schema(string type) => J($$"""{'fields':[{'key':'Примечание','type':'{{type}}'}]}""");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityImpact_ChecksCaseAliasesInTheSameScalarBindingInRuntimeOrder(bool objectFirst)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        // jsonb возвращает ключи одинаковой длины в порядке байтов, независимо от порядка вставки.
        var objectKey = objectFirst ? "Material" : "material";
        var scalarKey = objectFirst ? "material" : "Material";
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со скалярной привязкой", "CsvCaseAliasesAct",
            DocumentTypeKind.Document, null, Schema("number")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var inline = "@@inline:" + JsonSerializer.Serialize(new
        {
            typeId = seed.MaterialTypeId, fields = new Dictionary<string, string> { ["Артикул"] = "A" },
        });
        await BindAsync(scope, act.Id, null, "A,N\n17,\n", new() { [objectKey] = inline, [scalarKey] = "N" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-ALIAS");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        Assert.Equal("QA-SCALAR-ALIAS", Certificate(await ReadMaterialAsync()));

        using var draft = Schema("string");
        var impact = await ReadIdentityImpactAsync(actType.Id, draft);
        Assert.Equal(objectFirst, impact.Changed);
        Assert.Equal(objectFirst ? 1 : 0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        var after = await ReadMaterialAsync();
        if (objectFirst) Assert.Equal("", Assert.IsType<string>(after));
        else Assert.Equal("QA-SCALAR-ALIAS", Certificate(after));

        async Task<object?> ReadMaterialAsync()
        {
            using var read = fixture.Services.CreateScope();
            return (await BuildAsync(read, act.Id)).Context.Data["Material"];
        }

        static string? Certificate(object? row) => Assert.IsType<JsonElement>(row)
            .GetProperty("Качество").GetProperty("displayName").GetString();

        JsonDocument Schema(string type) => J($$"""
            {'fields':[{'key':'{{objectKey}}','type':'complex','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'{{scalarKey}}','type':'{{type}}'}]}
            """);
    }

    [Fact]
    public async Task CatalogProjection_ChecksCsvBeforeRestoringTheFirstIdentityTag()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, UnitSchema(true)));
        var piece = await m.Send(new CreateCommonDataEntryCommand("Штука", units.Id,
            J("{'Наименование':'шт'}"), CatalogScope.System, null));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "A,U\n17,шт\n", new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"},"typeId":"{{units.Id}}"}""",
        });
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"17 | {piece.Id}", null)], exact.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17 | ", null)], legacy.Id));
        Assert.Equal("QA-EXACT", await CertificateAsync());
        await m.Send(new UpdateDocumentTypeSchemaCommand(units.Id, UnitSchema(false)));
        Assert.Equal("QA-LEGACY", await CertificateAsync());

        using var draft = UnitSchema(true);
        Assert.Equal(2, (await ReadIdentityImpactAsync(units.Id, draft)).UnverifiedLinks);
        var inventory = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()),
            item => item.Catalog == CoreRecordTypes.UnitCode);
        Assert.Contains("подбора документов качества", inventory.Reason);
        var projection = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Unit));
        Assert.Equal(inventory.Reason, projection.Reason);
        Assert.Equal("QA-LEGACY", await CertificateAsync());

        async Task<string?> CertificateAsync() => (await ReadFirstRowAsync(act.Id, "Материалы"))
            .GetProperty("Качество").GetProperty("displayName").GetString();
        static JsonDocument UnitSchema(bool identity) => J(identity
            ? "{'fields':[{'key':'Наименование','type':'string','tags':['identity']}]}"
            : "{'fields':[{'key':'Наименование','type':'string'}]}");
    }

    [Theory]
    [InlineData(false, "Температура")]
    [InlineData(true, "Температура")]
    [InlineData(false, "Артикул")]
    [InlineData(true, "Артикул")]
    public async Task IdentityImpact_ChecksScalarCoercionWhenItCanRevealASavedMaterial(bool shadowsMaterial, string field)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со скалярной привязкой", "ScalarCsvImpactAct",
            DocumentTypeKind.Document, null, Schema("string")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "Материалы", "A\n17\n", new() { ["Артикул"] = "A" });
        await BindAsync(scope, act.Id, null, shadowsMaterial ? "T,X\n,1\n" : "T,X\n20,1\n", new() { [field] = "T" });
        if (shadowsMaterial)
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""{'{{field}}':{'Артикул':'17'} }""")));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-CSV");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], cert.Id));
        var original = await ReadFirstRowAsync(act.Id, "Материалы");
        Assert.True(original.TryGetProperty("Качество", out _));
        Assert.IsType<string>(await TemperatureAsync());

        using var draft = Schema("number");
        var impact = await ReadIdentityImpactAsync(actType.Id, draft);
        Assert.Equal(shadowsMaterial, impact.Changed);
        Assert.Equal(shadowsMaterial ? 1 : 0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        Assert.True(JsonElement.DeepEquals(original, await ReadFirstRowAsync(act.Id, "Материалы")));
        if (shadowsMaterial)
            Assert.True(Assert.IsType<JsonElement>(await TemperatureAsync()).TryGetProperty("Качество", out _));
        else
            Assert.Equal(20d, Assert.IsType<double>(await TemperatureAsync()));

        async Task<object?> TemperatureAsync()
        {
            using var read = fixture.Services.CreateScope();
            return (await BuildAsync(read, act.Id)).Context.Data[field];
        }

        JsonDocument Schema(string scalar) => J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'{{field}}','type':'{{scalar}}'}]}
            """);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityImpact_ChecksNonKeyInlineCoercionWhenAScalarBindingCanReplaceAMaterial(bool shadowsMaterial)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var material = await m.Send(new CreateDocumentTypeCommand("Встроенный материал", "InlineFallbackMaterial",
            DocumentTypeKind.Composite, seed.MaterialTypeId, InlineSchema("number")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со встроенным материалом", "InlineFallbackAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Строки','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'Материал','type':'complex','typeId':'{{material.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        if (shadowsMaterial)
            await m.Send(new UpdateRequisitesCommand(act.Id, J("{'Материал':{'Артикул':'17'}}")));
        await BindAsync(scope, act.Id, "Строки", "A\n17\n", new() { ["Артикул"] = "A" });
        var inline = "@@inline:" + JsonSerializer.Serialize(new
        {
            typeId = material.Id, fields = new Dictionary<string, string> { ["Температура"] = "T" },
        });
        await BindAsync(scope, act.Id, null, "T,X\n,1\n", new() { ["Материал"] = inline });
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-INLINE-CSV");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], cert.Id));
        var original = await ReadFirstRowAsync(act.Id, "Строки");
        Assert.True(original.TryGetProperty("Качество", out _));
        var before = await ReadMaterialAsync();
        if (shadowsMaterial) Assert.True(Assert.IsType<JsonElement>(before).TryGetProperty("Качество", out _));
        else Assert.Null(before);

        using var draft = InlineSchema("string");
        var impact = await ReadIdentityImpactAsync(material.Id, draft);
        Assert.Equal(shadowsMaterial, impact.Changed);
        Assert.Equal(shadowsMaterial ? 1 : 0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(material.Id, draft));
        Assert.True(JsonElement.DeepEquals(original, await ReadFirstRowAsync(act.Id, "Строки")));
        var after = Assert.IsType<JsonElement>(await ReadMaterialAsync());
        Assert.Equal("", after.GetProperty("Температура").GetString());
        Assert.False(after.TryGetProperty("Качество", out _));

        async Task<object?> ReadMaterialAsync()
        {
            using var read = fixture.Services.CreateScope();
            return (await BuildAsync(read, act.Id)).Context.Data.GetValueOrDefault("Материал");
        }

        static JsonDocument InlineSchema(string type) => J($$"""{'fields':[{'key':'Температура','type':'{{type}}'}]}""");
    }
}
