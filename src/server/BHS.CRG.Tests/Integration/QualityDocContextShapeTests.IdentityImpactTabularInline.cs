using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_UsesSavedTabularInlineTypeForCertificateKey(bool sourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, unitInKey: true)));
        using var textUnit = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        // Для строки без типа «Единица» неоднозначна и до, и после правки.
        await m.Send(new CreateDocumentTypeCommand("Материал с текстовой единицей CSV", "TabularInlineTextUnit",
            DocumentTypeKind.Composite, null, textUnit));
        var row = await m.Send(new CreateDocumentTypeCommand("Строка с материалом CSV", "TabularInlineMaterialRow",
            DocumentTypeKind.Composite, null,
            J($$"""{"fields":[{"key":"Материал","type":"complex","typeId":"{{seed.MaterialTypeId}}"}]}""")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с вложенным материалом CSV", "TabularInlineMaterialAct",
            DocumentTypeKind.Document, null, J($$"""{"fields":[{"key":"Строки","type":"array","typeId":"{{row.Id}}"}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var material = TabularInlineValue(seed.MaterialTypeId, new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        });
        await BindAsync(scope, act.Id, "Строки", "A,U\nМуфта,Штука\n", new() { ["Материал"] = material },
            sourceMapping ? row.Id : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-SAVED-INLINE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"муфта | {unit.Id}")], cert.Id));
        await m.Send(new UpdateDocumentTypeSchemaCommand(row.Id, J("{'fields':[{'key':'Материал','type':'complex'}]}")));
        Assert.Equal("QA-SAVED-INLINE", CertificateName((await ReadPreparedCsvRowAsync(act.Id, "Строки")).GetProperty("Материал")));

        var impact = await ReadTabularImpactAsync(seed.MaterialTypeId, textUnit);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(1, impact.AffectedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, textUnit));
        Assert.False((await ReadPreparedCsvRowAsync(act.Id, "Строки")).GetProperty("Материал").TryGetProperty("Качество", out _));
    }

    [Fact]
    public async Task IdentityImpact_ChecksCatalogLookupAfterSixTabularInlineLevels()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, unitInKey: true)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с глубокой строкой CSV", "DeepTabularInlineAct",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Строки','type':'array'}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        const int levels = 6;
        var nested = TabularInlineValue(seed.MaterialTypeId, new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"},"typeId":"{{units.Id}}"}""",
        });
        for (var i = 1; i < levels; i++)
            nested = TabularInlineValue(Guid.Empty, new() { ["Узел"] = nested });
        await BindAsync(scope, act.Id, "Строки", "A,U\nМуфта,Штука\n", new() { ["Узел"] = nested });
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-DEEP-INLINE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"муфта | {unit.Id}")], cert.Id));
        Assert.Equal("QA-DEEP-INLINE", CertificateName(await ReadMaterialAsync()));

        using var draft = J("{'fields':[{'key':'Наименование','type':'string'},{'key':'Код','type':'string','tags':['identity']}]}");
        var impact = await ReadTabularImpactAsync(units.Id, draft);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(1, impact.AffectedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(units.Id, draft));
        Assert.False((await ReadMaterialAsync()).TryGetProperty("Качество", out _));

        async Task<JsonElement> ReadMaterialAsync()
        {
            var value = await ReadPreparedCsvRowAsync(act.Id, "Строки");
            for (var i = 0; i < levels; i++)
                value = value.GetProperty("Узел");
            return value;
        }
    }

    private static string TabularInlineValue(Guid typeId, Dictionary<string, string> fields) =>
        "@@inline:" + JsonSerializer.Serialize(new { typeId, fields });
}
