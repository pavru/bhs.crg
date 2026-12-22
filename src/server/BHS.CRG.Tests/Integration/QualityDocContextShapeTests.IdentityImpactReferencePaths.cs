using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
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
    [InlineData(1, false, false)]
    [InlineData(1, true, false)]
    [InlineData(2, false, false)]
    [InlineData(2, false, true)]
    [InlineData(MaterialDocumentFields.MaxPreparedReferenceDepth - 1, false, false)]
    [InlineData(MaterialDocumentFields.MaxPreparedReferenceDepth, false, false)]
    public async Task IdentityImpact_ReadsMaterialThroughCatalogReferenceChain(int wrappers, bool archiveWrapper, bool cycle)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var cardType = await m.Send(new CreateDocumentTypeCommand("Карточки деталей", "CatalogReferenceChain",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'}]}")));
        var unitType = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, unitType.Id, "Штука", J("{'Наименование':'Штука'}"));
        var useTypedOuter = wrappers == 2 && !cycle;
        using var materialSchema = MaterialSchema(unitType.Id, unitInKey: useTypedOuter);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, materialSchema));
        var outerType = useTypedOuter ? seed.MaterialTypeId
            : (await m.Send(new CreateDocumentTypeCommand("Тип внешней карточки", "OuterCatalogReference",
                DocumentTypeKind.Composite, null, J("{'fields':[]}")))).Id;
        var source = await m.Send(new CreateCommonDataEntryCommand("Муфта", cardType.Id,
            Article("Муфта"), CatalogScope.System, null));
        var outerId = source.Id;
        for (var i = 0; i < wrappers; i++)
        {
            var typeId = i == wrappers - 1 ? outerType : cardType.Id;
            var wrapper = await m.Send(new CreateCommonDataEntryCommand($"Карточка-указатель {i}", typeId,
                J(CatalogReference(outerId)), CatalogScope.System, null));
            outerId = wrapper.Id;
        }
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с карточкой-указателем", "CatalogReferenceOwner",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'ПрочиеСтроки','type':'complex','typeId':'{{cardType.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'ПрочиеСтроки':{{CatalogReference(outerId)}} }
            """)));
        if (archiveWrapper)
            Assert.Equal(ArchiveOutcome.Changed,
                await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(outerId, true));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CATALOG-CHAIN");
        var key = useTypedOuter ? $"муфта | {unit.Id}" : "муфта";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key)], certificate.Id));
        var before = await PreparedRow();
        var withinLimit = wrappers < MaterialDocumentFields.MaxPreparedReferenceDepth;
        if (withinLimit)
        {
            Assert.Equal("QA-CATALOG-CHAIN", CertificateName(before));
            Assert.Equal(wrappers < RefReader.MaxReferenceDepth ? outerType : cardType.Id,
                before.GetProperty(TypeStamper.TypeIdKey).GetGuid());
        }
        else
        {
            Assert.Equal(RefUnresolved.DepthLimit, before.GetProperty(RefUnresolved.Key).GetString());
            Assert.False(before.TryGetProperty("Качество", out _));
        }

        using var replacement = cycle ? J(CatalogReference(outerId)) : Article("Фланец");
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, materialSchema,
            [new(source.Id, replacement.RootElement)]));
        await m.Send(new UpdateCommonDataEntryCommand(source.Id, "Фланец", replacement, TestAccess.All, source.Version));
        var after = await PreparedRow();
        if (withinLimit && !cycle)
            Assert.Equal("Фланец", after.GetProperty("Артикул").GetString());
        else
            Assert.Equal(RefUnresolved.DepthLimit, after.GetProperty(RefUnresolved.Key).GetString());
        Assert.False(after.TryGetProperty("Качество", out _));
        Assert.Equal(withinLimit, preview.Changed);
        Assert.Equal(withinLimit ? 1 : 0, preview.AffectedLinks);
        Assert.Equal(0, preview.ConflictingLinks);
        Assert.Equal(cycle ? 1 : 0, preview.LostLinks);

        static string CatalogReference(Guid id) => $$"""{'$ref':'catalog','entryId':'{{id}}'}""";
        JsonDocument Article(string name) => J($$"""
            {'Артикул':'{{name}}','Единица':{{CatalogReference(unit.Id)}} }
            """);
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
