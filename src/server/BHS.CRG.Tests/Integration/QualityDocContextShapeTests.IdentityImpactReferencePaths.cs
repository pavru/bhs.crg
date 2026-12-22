using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData("материалы", "Материалы")]
    [InlineData("Материалы", "материалы")]
    public async Task IdentityImpact_PreservesLinkWhenReferencedDocumentChangesFieldCase(string storedKey, string draftKey)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var actId = await CreateDocumentReferencingAsync(scope, seed.SetId, seed.ActTypeId, source.Id);
        await m.Send(new UpdateRequisitesCommand(source.Id, SourceData(storedKey)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CASE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        Assert.Equal("QA-CASE", await PreparedCertificate(storedKey));

        using var materialSchema = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var replacement = SourceData(draftKey);
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, materialSchema,
            [new(source.Id, replacement.RootElement)]));
        await m.Send(new UpdateRequisitesCommand(source.Id, replacement));

        Assert.Equal("QA-CASE", await PreparedCertificate(draftKey));
        Assert.False(preview.Changed);
        Assert.Equal(0, preview.AffectedLinks);
        Assert.Equal(0, preview.ConflictingLinks);
        Assert.Equal(0, preview.LostLinks);

        static JsonDocument SourceData(string key) => J($$"""{'{{key}}':[{'Артикул':'Муфта'}]}""");
        async Task<string?> PreparedCertificate(string key)
        {
            var context = await BuildPreparedAsync(scope, actId);
            var doc = (JsonElement)context.Data["Источник"]!;
            return CertificateName(Assert.Single(doc.GetProperty(key).EnumerateArray()));
        }
    }

    [Fact]
    public async Task IdentityImpact_PairsWithWinningRequisiteWhenReferencedAliasesBecomeDistinct()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var actId = await CreateDocumentReferencingAsync(scope, seed.SetId, seed.ActTypeId, source.Id);
        await m.Send(new UpdateRequisitesCommand(source.Id,
            J("{'Материалы':[{'Артикул':'Муфта'}],'материалы':[{'Артикул':'Фланец'}]}")));
        var visible = Assert.Single(await PreparedMaterials());
        var visibleArticle = visible.GetProperty("Артикул").GetString();
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-PHYSICAL-FIELD");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(visibleArticle!)], certificate.Id));
        Assert.Equal("QA-PHYSICAL-FIELD", CertificateName(Assert.Single(await PreparedMaterials())));

        using var distinct = J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
            """);
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.ActTypeId, distinct));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, distinct));
        var rows = await PreparedMaterials();
        Assert.Equal(2, rows.Length);
        var linked = Assert.Single(rows, row => row.TryGetProperty("Качество", out _));
        Assert.Equal(visibleArticle, linked.GetProperty("Артикул").GetString());
        Assert.Equal("QA-PHYSICAL-FIELD", CertificateName(linked));
        Assert.Equal(0, preview.AffectedLinks);
        Assert.Equal(0, preview.ConflictingLinks);
        Assert.Equal(0, preview.LostLinks);

        async Task<JsonElement[]> PreparedMaterials()
        {
            var doc = (JsonElement)(await BuildPreparedAsync(scope, actId)).Data["Источник"]!;
            return doc.EnumerateObject().Where(p => p.Name.Equals("Материалы", StringComparison.OrdinalIgnoreCase))
                .Select(p => Assert.Single(p.Value.EnumerateArray())).ToArray();
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_ReadsMaterialThroughTwoCatalogReferences(bool archiveWrapper)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var cardType = await m.Send(new CreateDocumentTypeCommand("Карточки деталей", "CatalogReferenceChain",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'}]}")));
        var source = await m.Send(new CreateCommonDataEntryCommand("Муфта", cardType.Id,
            J("{'Артикул':'Муфта'}"), CatalogScope.System, null));
        var wrapper = await m.Send(new CreateCommonDataEntryCommand("Карточка-указатель", cardType.Id,
            J(CatalogReference(source.Id)), CatalogScope.System, null));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с карточкой-указателем", "CatalogReferenceOwner",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'ПрочиеСтроки','type':'complex','typeId':'{{cardType.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'ПрочиеСтроки':{{CatalogReference(wrapper.Id)}} }
            """)));
        if (archiveWrapper)
            Assert.Equal(ArchiveOutcome.Changed,
                await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(wrapper.Id, true));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CATALOG-CHAIN");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        Assert.Equal("QA-CATALOG-CHAIN", CertificateName(await PreparedRow()));

        using var materialSchema = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var replacement = J("{'Артикул':'Фланец'}");
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, materialSchema,
            [new(source.Id, replacement.RootElement)]));
        await m.Send(new UpdateCommonDataEntryCommand(source.Id, "Фланец", replacement, TestAccess.All, source.Version));
        var after = await PreparedRow();
        Assert.Equal("Фланец", after.GetProperty("Артикул").GetString());
        Assert.False(after.TryGetProperty("Качество", out _));
        Assert.True(preview.Changed);
        Assert.Equal(1, preview.AffectedLinks);
        Assert.Equal(0, preview.ConflictingLinks);
        Assert.Equal(0, preview.LostLinks);

        static string CatalogReference(Guid id) => $$"""{'$ref':'catalog','entryId':'{{id}}'}""";
        async Task<JsonElement> PreparedRow() => (JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data["ПрочиеСтроки"]!;
    }

    private static async Task<Guid> CreateDocumentReferencingAsync(IServiceScope scope, Guid setId, Guid typeId, Guid sourceId)
    {
        var m = M(scope);
        var ownerType = await m.Send(new CreateDocumentTypeCommand("Акт со связанными материалами", "AliasDocumentOwner",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'Источник','type':'doc-ref','typeId':'{{typeId}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(setId, ownerType.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Источник':{'$ref':'instance','instanceId':'{{sourceId}}'} }
            """)));
        return act.Id;
    }
}
