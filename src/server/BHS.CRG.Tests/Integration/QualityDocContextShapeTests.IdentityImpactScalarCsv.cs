using System.Text.Json;
using BHS.CRG.Application.Catalog;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(CatalogScope.Construction, true)]
    [InlineData(CatalogScope.Section, true)]
    [InlineData(CatalogScope.Set, true)]
    [InlineData(CatalogScope.Construction, false)]
    public async Task IdentityImpact_ChecksScalarCoercionAgainstProfilesOfTheDocumentSet(CatalogScope level, bool visible)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var (_, tag, profileKey) = LevelProfiles.Levels.Single(profile => profile.Level == level);
        var profile = await m.Send(new CreateDocumentTypeCommand("Профиль CSV", "CsvLevelProfile",
            DocumentTypeKind.Composite, null, J($$"""
                {'tags':['{{tag}}'],'fields':[{'key':'Строки','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с профилем CSV", "CsvProfileAct",
            DocumentTypeKind.Document, null, Schema("number")));
        var construction = await m.Send(new CreateConstructionCommand("Стройка с привязкой", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var profileScope = visible ? level switch
        {
            CatalogScope.Construction => construction.Id,
            CatalogScope.Section => section.Id,
            _ => set.Id,
        } : (await m.Send(new CreateConstructionCommand("Другая стройка", Guid.NewGuid()))).Id;
        await m.Send(new CreateCommonDataEntryCommand("Профиль", profile.Id,
            J("{'Строки':[{'Артикул':'17'}]}"), level, profileScope));
        var act = await m.Send(new AddDocumentToSetCommand(set.Id, actType.Id));
        await BindAsync(scope, act.Id, null, "N,X\n,1\n", new() { [LevelProfiles.ContextKey] = "N" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-LEVEL-CSV");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, set.Id, [new("17", null)], certificate.Id));

        var before = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, LevelProfiles.ContextKey));
        Assert.Equal(visible, before.GetProperty(profileKey).TryGetProperty("Строки", out var rows));
        if (visible) Assert.Equal("QA-LEVEL-CSV", CertificateName(rows[0]));

        using var draft = Schema("string");
        await AssertScalarImpactAsync(actType.Id, draft, visible);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        Assert.Equal("", Assert.IsType<string>(await ReadPreparedScalarValueAsync(act.Id, LevelProfiles.ContextKey)));

        static JsonDocument Schema(string type) => J($$"""{'fields':[{'key':'{{LevelProfiles.ContextKey}}','type':'{{type}}'}]}""");
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_KeepsBothScalarMappingSpellingsIndependent(bool uppercaseObject)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var objectKey = uppercaseObject ? "Material" : "material";
        var scalarKey = uppercaseObject ? "material" : "Material";
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со скалярной привязкой", "CsvCaseAliasesAct",
            DocumentTypeKind.Document, null, Schema("number")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, null, "A,N\n17,\n", new()
        {
            [objectKey] = ScalarInline(seed.MaterialTypeId, "Артикул", "A"),
            [scalarKey] = "N",
        });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-CASE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        Assert.Equal("QA-SCALAR-CASE", CertificateName(Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, objectKey))));
        Assert.Null(await ReadPreparedScalarValueAsync(act.Id, scalarKey));

        using var draft = Schema("string");
        await AssertScalarImpactAsync(actType.Id, draft, affected: false);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        Assert.Equal("QA-SCALAR-CASE", CertificateName(Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, objectKey))));
        Assert.Equal("", Assert.IsType<string>(await ReadPreparedScalarValueAsync(act.Id, scalarKey)));

        JsonDocument Schema(string type) => J($$"""
            {'fields':[{'key':'{{objectKey}}','type':'complex','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'{{scalarKey}}','type':'{{type}}'}]}
            """);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IdentityImpact_ChecksScalarPrimitiveCoercionAgainstEarlierRequisites(bool savedMaterial, bool pluginOverrides)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var text = await m.Send(new CreatePrimitiveTypeCommand("Текст CSV", "ScalarCsvText", "string", null, J("{}")));
        var number = await m.Send(new CreatePrimitiveTypeCommand("Число CSV", "ScalarCsvNumber", "number", null, J("{}")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с примитивом CSV", "ScalarPrimitiveAct",
            DocumentTypeKind.Document, null, Schema(text.Id)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        // Для единственного поля сохранённое написание «material» остаётся псевдонимом.
        if (savedMaterial) await m.Send(new UpdateRequisitesCommand(act.Id, J("{'material':{'Артикул':'17'}}")));
        if (pluginOverrides) await m.Send(new UpdatePluginDataCommand(act.Id, J("{'material':'данные плагина'}")));
        await BindAsync(scope, act.Id, null, savedMaterial ? "N,X\n,1\n" : "N,X\n20,1\n", new() { ["Material"] = "N" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-PRIMITIVE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        Assert.Equal(savedMaterial ? "" : "20", Assert.IsType<string>(await ReadPreparedScalarValueAsync(act.Id, "Material")));

        using var draft = Schema(number.Id);
        await AssertScalarImpactAsync(actType.Id, draft, savedMaterial && !pluginOverrides);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        var value = await ReadPreparedScalarValueAsync(act.Id, "Material");
        if (pluginOverrides) Assert.Equal("данные плагина", Assert.IsType<JsonElement>(value).GetString());
        else if (savedMaterial) Assert.Equal("QA-SCALAR-PRIMITIVE", CertificateName(Assert.IsType<JsonElement>(value)));
        else Assert.Equal(20d, Assert.IsType<double>(value));

        static JsonDocument Schema(Guid type) => J($$"""{'fields':[{'key':'Material','type':'primitive','typeId':'{{type}}'}]}""");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityImpact_ChecksScalarInlineAgainstAnEarlierBindingWithACertificateDefault(bool tabularFirst)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var material = await m.Send(new CreateDocumentTypeCommand("Строка с умолчанием", "ScalarFallbackMaterial",
            DocumentTypeKind.Composite, null, Schema("number")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с двумя привязками", "ScalarFallbackAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материал','type':'complex','typeId':'{{material.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        if (tabularFirst) await BindTabularAsync();
        await BindAsync(scope, act.Id, null, "T,X\n,1\n", new()
        {
            ["Материал"] = ScalarInline(material.Id, "Температура", "T"),
        });
        if (!tabularFirst) await BindTabularAsync();
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-FALLBACK");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        var before = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Материал"));
        Assert.Equal("17", before.GetProperty("Артикул").GetString());
        Assert.Equal("Сертификат по умолчанию", before.GetProperty("Качество").GetString());

        using var draft = Schema("string");
        await AssertScalarImpactAsync(material.Id, draft, tabularFirst);
        await m.Send(new UpdateDocumentTypeSchemaCommand(material.Id, draft));
        var after = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Материал"));
        if (tabularFirst)
        {
            Assert.Equal("", after.GetProperty("Температура").GetString());
            Assert.False(after.TryGetProperty("Качество", out _));
        }
        else Assert.True(JsonElement.DeepEquals(before, after));

        Task BindTabularAsync() => BindAsync(scope, act.Id, "Материал", "A\n17\n", new() { ["Артикул"] = "A" });

        static JsonDocument Schema(string type) => J($$"""
            {'fields':[{'key':'Артикул','type':'string'},{'key':'Температура','type':'{{type}}'},
              {'key':'Качество','type':'string','defaultValue':'Сертификат по умолчанию'}]}
            """);
    }

    private async Task AssertScalarImpactAsync(Guid typeId, JsonDocument draft, bool affected)
    {
        var impact = await ReadCsvImpactAsync(typeId, draft);
        Assert.Equal(affected, impact.Changed);
        Assert.Equal(affected ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(affected ? 1 : 0, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
    }

    private async Task<object?> ReadPreparedScalarValueAsync(Guid id, string field)
    {
        using var scope = fixture.Services.CreateScope();
        return (await BuildPreparedAsync(scope, id)).Data.GetValueOrDefault(field);
    }

    private static string ScalarInline(Guid typeId, string field, string column) => "@@inline:" + JsonSerializer.Serialize(new
    {
        typeId,
        fields = new Dictionary<string, string> { [field] = column },
    });
}
