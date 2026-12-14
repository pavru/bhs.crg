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
}
