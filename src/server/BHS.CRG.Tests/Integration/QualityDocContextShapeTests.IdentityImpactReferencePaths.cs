using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 0)]
    [InlineData(false, RefReader.QualityInputReferencePasses * RefReader.MaxReferenceDepth - 1)]
    [InlineData(false, RefReader.QualityInputReferencePasses * RefReader.MaxReferenceDepth)]
    public async Task IdentityImpact_ResolvesCatalogReferenceAtRootOfLinkedDocument(bool archiveCard, int wrappers)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var cardType = await m.Send(new CreateDocumentTypeCommand("Карточка реквизитов", "InstanceRootCard",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}")));
        var card = await m.Send(new CreateCommonDataEntryCommand("Муфта", cardType.Id,
            J("{'Артикул':'Муфта','Марка':'Переходная муфта'}"), CatalogScope.System, null));
        var targetId = card.Id;
        for (var i = 0; i < wrappers; i++)
        {
            var wrapper = await m.Send(new CreateCommonDataEntryCommand($"Промежуточная карточка {i}", cardType.Id,
                CatalogReference(targetId), CatalogScope.System, null));
            targetId = wrapper.Id;
        }
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник со ссылкой в реквизитах", "InstanceRootSource",
            DocumentTypeKind.Document, null, J("{'fields':[]}")));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        using var client = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.edit");
        using var reference = CatalogReference(targetId);
        using var response = await client.PutAsJsonAsync($"/api/document-sets/{seed.SetId}/documents/{source.Id}/requisites",
            reference.RootElement);
        response.EnsureSuccessStatusCode();
        if (archiveCard)
            Assert.Equal(ArchiveOutcome.Changed,
                await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(card.Id, true));
        var actId = await CreateDocumentReferencingAsync(scope, seed.SetId, sourceType.Id, source.Id);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-INSTANCE-ROOT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        var withinLimit = wrappers < RefReader.QualityInputReferencePasses * RefReader.MaxReferenceDepth;
        var before = await PreparedRow();
        if (withinLimit)
            Assert.Equal("QA-INSTANCE-ROOT", CertificateName(before));
        else
            Assert.Equal(RefUnresolved.DepthLimit, before.GetProperty(RefUnresolved.Key).GetString());

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        var after = await PreparedRow();
        Assert.False(after.TryGetProperty("Качество", out _));
        if (withinLimit)
        {
            Assert.Equal("Переходная муфта", after.GetProperty("Марка").GetString());
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("переходная муфта")], certificate.Id));
            Assert.Equal("QA-INSTANCE-ROOT", CertificateName(await PreparedRow()));
        }
        else
        {
            Assert.Equal(RefUnresolved.DepthLimit, after.GetProperty(RefUnresolved.Key).GetString());
        }

        Assert.True(preview.Changed);
        Assert.Equal(1, preview.AffectedLinks);
        Assert.Equal(withinLimit ? 0 : 1, preview.LostLinks);
        Assert.Equal(0, preview.ConflictingLinks);

        static JsonDocument CatalogReference(Guid id) => J($$"""{'$ref':'catalog','entryId':'{{id}}'}""");
        async Task<JsonElement> PreparedRow() => (JsonElement)(await BuildPreparedAsync(scope, actId)).Data["Источник"]!;
    }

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
    public async Task IdentityImpact_KeepsCertificateWhenReplacingLinkedDocumentWithSameMaterial()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var secondType = await m.Send(new CreateDocumentTypeCommand("Материалы в связанном документе", "AliasSecondSource",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
            """)));
        var before = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var after = await m.Send(new AddDocumentToSetCommand(seed.SetId, secondType.Id));
        await m.Send(new UpdateRequisitesCommand(before.Id, J("{'Материалы':[{'Артикул':'Муфта'}]}")));
        await m.Send(new UpdateRequisitesCommand(after.Id, J("{'материалы':[{'Артикул':'Муфта'}]}")));
        var actId = await CreateDocumentReferencingAsync(scope, seed.SetId, seed.ActTypeId, before.Id);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SAME-LINK");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        Assert.Equal("QA-SAME-LINK", await PreparedCertificate("Материалы"));

        using var draft = J($$"""{'Источник':{'$ref':'instance','instanceId':'{{after.Id}}'} }""");
        var material = (await m.Send(new GetDocumentTypeQuery(seed.MaterialTypeId)))!;
        var preview = await m.Send(new MaterialIdentityImpactQuery(material.Id, material.Schema,
            [new(actId, draft.RootElement)]));
        await m.Send(new UpdateRequisitesCommand(actId, draft));
        Assert.Equal("QA-SAME-LINK", await PreparedCertificate("материалы"));
        Assert.False(preview.Changed);
        Assert.Equal(0, preview.ConflictingLinks);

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
    [InlineData(1, false, false, "catalog")]
    [InlineData(1, true, false, "catalog")]
    [InlineData(2, false, false, "catalog")]
    [InlineData(2, false, true, "catalog")]
    [InlineData(MaterialDocumentFields.MaxPreparedReferenceDepth - 1, false, false, "catalog")]
    [InlineData(MaterialDocumentFields.MaxPreparedReferenceDepth, false, false, "catalog")]
    [InlineData(95, true, false, "catalog")]
    [InlineData(95, true, false, "composed")]
    [InlineData(95, true, false, "base")]
    [InlineData(15, true, false, "composed-base")]
    [InlineData(95, true, false, "composed-inheritance")]
    public async Task IdentityImpact_ReadsMaterialThroughCatalogReferenceChain(int wrappers, bool archiveWrapper, bool cycle,
        string mode)
    {
        var composed = mode is "composed" or "composed-base" or "composed-inheritance";
        var inheritance = mode is "base" or "composed-inheritance";
        var checkReads = wrappers == 95 || mode == "composed-base";
        var probe = new MaterialReadQueryProbe();
        await using var host = checkReads ? fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe)))) : null;
        using var scope = (host ?? fixture).Services.CreateScope();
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
        var pointerBase = mode == "composed-base" ? await m.Send(new CreateCommonDataEntryCommand("Основа указателей",
            cardType.Id, J("{'$ref':'catalog'}"), CatalogScope.System, null)) : null;
        var outerId = source.Id;
        for (var i = 0; i < wrappers; i++)
        {
            var typeId = i == wrappers - 1 ? outerType : cardType.Id;
            var data = mode switch
            {
                "base" or "composed-inheritance" => $$"""{'_baseRef':'{{outerId}}'}""",
                "composed-base" => $$"""{'_baseRef':'{{pointerBase!.Id}}','entryId':'{{outerId}}'}""",
                _ => CatalogReference(outerId)
            };
            var wrapper = await m.Send(new CreateCommonDataEntryCommand($"Карточка-указатель {i}", typeId,
                J(data), CatalogScope.System, null));
            outerId = wrapper.Id;
        }
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с карточкой-указателем", "CatalogReferenceOwner",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'ПрочиеСтроки','type':'complex','typeId':'{{cardType.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var reference = CatalogReference(outerId);
        if (composed)
        {
            var sourceDocument = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            await m.Send(new UpdateRequisitesCommand(sourceDocument.Id, J("{'$ref':'catalog'}")));
            await m.Send(new UpdatePluginDataCommand(sourceDocument.Id, J($$"""{'entryId':'{{outerId}}'}""")));
            reference = $$"""{'$ref':'instance','instanceId':'{{sourceDocument.Id}}'}""";
        }
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""{'ПрочиеСтроки':{{reference}} }""")));
        var archive = scope.ServiceProvider.GetRequiredService<IRecordArchive>();
        if (pointerBase is not null) Assert.Equal(ArchiveOutcome.Changed, await archive.SetAsync(pointerBase.Id, true));
        if (archiveWrapper)
            Assert.Equal(ArchiveOutcome.Changed, await archive.SetAsync(outerId, true));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CATALOG-CHAIN");
        var key = useTypedOuter ? $"муфта | {unit.Id}" : "муфта";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key)], certificate.Id));
        var before = await PreparedRow();
        var remaining = composed ? RefReader.QualityInputReferencePasses * RefReader.MaxReferenceDepth
            : MaterialDocumentFields.MaxPreparedReferenceDepth;
        var withinLimit = inheritance || wrappers < remaining;
        if (withinLimit)
        {
            Assert.Equal("QA-CATALOG-CHAIN", CertificateName(before));
            Assert.Equal(inheritance || wrappers < RefReader.MaxReferenceDepth ? outerType : cardType.Id,
                before.GetProperty(TypeStamper.TypeIdKey).GetGuid());
        }
        else
        {
            Assert.Equal(RefUnresolved.DepthLimit, before.GetProperty(RefUnresolved.Key).GetString());
            Assert.False(before.TryGetProperty("Качество", out _));
        }

        using var replacement = cycle ? J(CatalogReference(outerId)) : Article("Фланец");
        if (checkReads) probe.Reset(scope.ServiceProvider.GetRequiredService<AppDbContext>());
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, materialSchema,
            [new(source.Id, replacement.RootElement)]));
        if (checkReads)
        {
            var expectedCardReads = mode switch
            {
                "base" or "composed-inheritance" => wrappers + 1,
                "composed-base" => remaining + 1,
                "composed" => remaining,
                _ => MaterialDocumentFields.MaxPreparedReferenceDepth
            };
            // Один запрос читает исходные строки, остальные последовательно дочитывают карточки цепочки.
            Assert.Equal(1 + expectedCardReads, probe.CatalogReads);
        }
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
        JsonDocument Article(string name) => checkReads ? J($$"""{'Артикул':'{{name}}'}""") : J($$"""
            {'Артикул':'{{name}}','Единица':{{CatalogReference(unit.Id)}} }
            """);
        async Task<JsonElement> PreparedRow() => (JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data["ПрочиеСтроки"]!;
    }

    [Theory]
    [InlineData(RefReader.MaxReferenceDepth - 1)]
    [InlineData(RefReader.MaxReferenceDepth)]
    public async Task IdentityImpact_UsesThePreparedCatalogUuidInAKeyComponent(int wrappers)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        using var schema = MaterialSchema(units.Id, unitInKey: true);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, schema));
        var leaf = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var outer = leaf;
        for (var i = 0; i < wrappers; i++)
            outer = await AddCatalogRowAsync(scope, units.Id, $"Указатель единицы {i}", J($$"""
                {'$ref':'catalog','entryId':'{{outer.Id}}'}
                """));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, Requisites("Муфта")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-UNIT-CHAIN");
        var preparedId = wrappers < RefReader.MaxReferenceDepth ? outer.Id : leaf.Id;
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new($"муфта | {preparedId}")], certificate.Id));
        Assert.Equal("QA-UNIT-CHAIN", CertificateName(await PreparedRow()));

        using var draft = Requisites("Фланец");
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, schema,
            [new(act.Id, draft.RootElement)]));
        await m.Send(new UpdateRequisitesCommand(act.Id, draft));

        Assert.False((await PreparedRow()).TryGetProperty("Качество", out _));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(0, impact.LostLinks);
        Assert.Equal(0, impact.ConflictingLinks);

        JsonDocument Requisites(string article) => J($$"""
            {'Материалы':[{'Артикул':'{{article}}','Единица':{'$ref':'catalog','entryId':'{{outer.Id}}'} }]}
            """);
        async Task<JsonElement> PreparedRow() => ((JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data["Материалы"]!)[0];
    }

    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "")]
    [InlineData(true, "Ручной сертификат")]
    public async Task IdentityImpact_UsesTheResolvedQualityValueBehindCatalogReference(bool catalog, string quality)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник реквизита качества", "ImpactQualityValueSource",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Значение','type':'string'}]}")));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(source.Id, J($$"""{'Значение':'{{quality}}'}""")));
        var reference = $$"""{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'Значение'}""";
        if (catalog)
        {
            var type = await m.Send(new CreateDocumentTypeCommand("Карточка качества", "ImpactQualityValueProxy",
                DocumentTypeKind.Composite, null, J("{'fields':[]}")));
            var proxy = await m.Send(new CreateCommonDataEntryCommand("Указатель на реквизит", type.Id, J(reference),
                CatalogScope.System, null));
            reference = $$"""{'$ref':'catalog','entryId':'{{proxy.Id}}'}""";
        }
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, Requisites("Муфта")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-AUTO");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        var before = await PreparedRow();
        if (quality.Length == 0) Assert.Equal("QA-AUTO", CertificateName(before));
        else Assert.Equal(quality, before.GetProperty("Качество").GetString());

        using var schema = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var draft = Requisites("Фланец");
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, schema,
            [new(act.Id, draft.RootElement)]));
        await m.Send(new UpdateRequisitesCommand(act.Id, draft));

        Assert.Equal(quality, (await PreparedRow()).GetProperty("Качество").GetString());
        Assert.Equal(quality.Length == 0, preview.Changed);
        Assert.Equal(quality.Length == 0 ? 1 : 0, preview.AffectedLinks);

        JsonDocument Requisites(string article) => J($$"""{"Материалы":[{"Артикул":"{{article}}","Качество":{{reference}} }]}""");
        async Task<JsonElement> PreparedRow() => ((JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data["Материалы"]!)[0];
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
