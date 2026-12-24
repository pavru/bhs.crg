using System.Text.Json;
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
    [InlineData("beside", false, false)]
    [InlineData("inside", false, false)]
    [InlineData("sibling", false, true)]
    [InlineData("removed", false, true)]
    [InlineData("beside", true, false)]
    [InlineData("inside", true, false)]
    [InlineData("sibling", true, true)]
    [InlineData("removed", true, true)]
    public async Task IdentityImpact_ChecksManualQualityWhenChangingDefaultOrReferencedCard(
        string change, bool editDefault, bool affectsSelection)
    {
        var (saved, draft) = change switch
        {
            "beside" => ("""{"Качество":{"НомерДок":"ручной"},"Артикул":"17"}""",
                """{"Качество":{"НомерДок":"ручной"},"Артикул":"18"}"""),
            "inside" => ("""{"Качество":{"НомерДок":"ручной","Артикул":"17"}}""",
                """{"Качество":{"НомерДок":"ручной","Артикул":"18"}}"""),
            "sibling" => ("""{"Качество":{"НомерДок":"ручной"},"Сосед":{"Артикул":"17"}}""",
                """{"Качество":{"НомерДок":"ручной"},"Сосед":{"Артикул":"18"}}"""),
            _ => ("""{"Качество":{"НомерДок":"ручной"},"Артикул":"17"}""", """{"Артикул":"17"}"""),
        };
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        Guid? cardId = null;
        if (!editDefault)
        {
            var cardType = await m.Send(new CreateDocumentTypeCommand("Нейтральный справочник", "ScalarDefaultManualQualityCard",
                DocumentTypeKind.Composite, null, J("""
                {"fields":[{"key":"Артикул","type":"string"},{"key":"Качество","type":"complex"},
                    {"key":"Сосед","type":"complex"}]}
                """)));
            var card = await m.Send(new CreateCommonDataEntryCommand("Запись", cardType.Id, J(saved), CatalogScope.System, null));
            cardId = card.Id;
        }
        var reference = cardId is { } id ? $$"""{"$ref":"catalog","entryId":"{{id}}"}""" : null;
        using var schema = Schema(reference ?? saved);
        using var proposal = Schema(reference ?? draft);
        var type = await m.Send(new CreateDocumentTypeCommand("Умолчание с ручным качеством", "ScalarDefaultManualQualityDoc",
            DocumentTypeKind.Document, null, schema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, type.Id));
        await BindAsync(scope, act.Id, null, "X\n1\n", new() { ["Other"] = "X" });
        const string certificateName = "QA-SCALAR-DEFAULT-MANUAL";
        var certificate = await AddCertAsync(scope, seed.CertTypeId, certificateName);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));

        var before = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
        Assert.Equal("ручной", before.GetProperty("Качество").GetProperty("НомерДок").GetString());
        if (change == "sibling") Assert.Equal(certificateName, CertificateName(before.GetProperty("Сосед")));

        using var replacement = J(draft);
        var impact = await m.Send(new MaterialIdentityImpactQuery(type.Id, proposal,
            cardId is { } sourceId ? [new(sourceId, replacement.RootElement)] : null));
        if (cardId is { } entryId)
        {
            using var editScope = fixture.Services.CreateScope();
            var editor = M(editScope);
            var current = (await editor.Send(new GetCommonDataEntryQuery(entryId)))!;
            await editor.Send(new UpdateCommonDataEntryCommand(entryId, "Запись", replacement, TestAccess.All, current.Version));
        }
        else await m.Send(new UpdateDocumentTypeSchemaCommand(type.Id, proposal));

        var after = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
        if (change == "removed") Assert.Equal(certificateName, CertificateName(after));
        else Assert.Equal("ручной", after.GetProperty("Качество").GetProperty("НомерДок").GetString());
        var row = change switch
        {
            "inside" => after.GetProperty("Качество"),
            "sibling" => after.GetProperty("Сосед"),
            _ => after,
        };
        Assert.Equal(change == "removed" ? "17" : "18", row.GetProperty("Артикул").GetString());
        if (change is "inside" or "sibling") Assert.False(row.TryGetProperty("Качество", out _));
        Assert.Equal(affectsSelection, impact.Changed);
        Assert.Equal(affectsSelection ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(affectsSelection ? 1 : 0, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        static JsonDocument Schema(string value) => J($$"""
            {"fields":[{"key":"Material","type":"number","defaultValue":{{value}} },
                {"key":"Other","type":"string"}]}
            """);
    }
}
