using System.Net.Http.Json;
using System.Text.Json;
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
    public async Task IdentityImpactFindsConstructionLinkForSectionWithoutSets()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var construction = await m.Send(new CreateConstructionCommand("Стройка", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Пустой раздел"));
        var card = await m.Send(new CreateCommonDataEntryCommand("Муфта", seed.MaterialTypeId,
            J("{'Артикул':'муфта'}"), CatalogScope.Section, section.Id));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CONSTRUCTION");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Construction, construction.Id,
            [new("муфта")], certificate.Id));
        var type = (await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>()
            .GetByIdAsync(seed.MaterialTypeId))!;
        using var changed = J("{'Артикул':'фланец'}");
        var query = new MaterialIdentityImpactQuery(type.Id, type.Schema, [new(card.Id, changed.RootElement)]);

        var empty = await m.Send(query);
        Assert.Equal(1, empty.AffectedLinks);
        Assert.Equal(0, empty.LostLinks);
        Assert.Equal(0, empty.ConflictingLinks);
        await m.Send(new CreateDocumentSetCommand(section.Id, "Пустой комплект"));
        var withSet = await m.Send(query);
        Assert.Equal(empty.AffectedLinks, withSet.AffectedLinks);
        Assert.Equal(empty.LostLinks, withSet.LostLinks);
        Assert.Equal(empty.ConflictingLinks, withSet.ConflictingLinks);
    }

    [Theory]
    [InlineData(false, 0)]
    [InlineData(true, 1)]
    public async Task IdentityImpactUsesGenerationRulesForRootCaseAliases(bool distinctFields, int conflicts)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope, """
            {'fields':[{'key':'Наименование','type':'string','tags':['identity']},
              {'key':'Артикул','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        if (distinctFields)
            await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(document.Id, J("""
            {'Материалы':[{'Наименование':'муфта','Артикул':'номер01'}],
             'материалы':[{'Наименование':'муфта','Артикул':'номер02'}]}
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-MATERIALS");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        var prepared = await BuildPreparedAsync(scope, document.Id);
        var sections = prepared.Data.Where(pair => pair.Key.Equals("Материалы", StringComparison.OrdinalIgnoreCase)).ToArray();
        Assert.Equal(distinctFields ? 2 : 1, sections.Length);
        Assert.All(sections, pair => Assert.Equal("QA-MATERIALS", CertificateName(((JsonElement)pair.Value!)[0])));

        using var draft = IdentityByArticle();
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.Equal(1, preview.AffectedLinks);
        Assert.Equal(0, preview.LostLinks);
        Assert.Equal(conflicts, preview.ConflictingLinks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpactComparesRowsWhenRootCaseAliasesSplitAndMerge(bool typedSecondField)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(document.Id, J("""
            {'Материалы':[{'Артикул':'первый'}],'материалы':[{'Артикул':'второй'}]}
            """)));
        var original = (await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>()
            .GetByIdAsync(seed.ActTypeId))!;
        using var merged = JsonDocument.Parse(original.Schema.RootElement.GetRawText());
        var secondType = typedSecondField ? $",'typeId':'{seed.MaterialTypeId}'" : "";
        using var distinct = J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'Сертификат','type':'doc-ref'},{'key':'материалы','type':'array'{{secondType}}}]}
            """);
        var visible = Assert.Single(await PreparedMaterialsAsync());
        var hidden = visible.GetProperty("Артикул").GetString() == "первый" ? "второй" : "первый";
        var linkedArticle = typedSecondField ? visible.GetProperty("Артикул").GetString()! : hidden;
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CASE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(linkedArticle)], certificate.Id));
        Assert.Equal(typedSecondField ? new[] { linkedArticle } : [], await LinkedArticlesAsync());

        var split = await m.Send(new MaterialIdentityImpactQuery(seed.ActTypeId, distinct));
        Assert.True(split.Changed);
        Assert.Equal(typedSecondField ? 0 : 1, split.AffectedLinks);
        Assert.Equal(typedSecondField ? 0 : 1, split.ConflictingLinks);
        Assert.Equal(0, split.LostLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, distinct));
        Assert.Equal(2, (await PreparedMaterialsAsync()).Length);
        Assert.Equal(new[] { linkedArticle }, await LinkedArticlesAsync());

        var merge = await m.Send(new MaterialIdentityImpactQuery(seed.ActTypeId, merged));
        Assert.True(merge.Changed);
        Assert.Equal(typedSecondField ? 0 : 1, merge.AffectedLinks);
        Assert.Equal(0, merge.ConflictingLinks);
        Assert.Equal(typedSecondField ? 0 : 1, merge.LostLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, merged));
        Assert.Equal(typedSecondField ? new[] { linkedArticle } : [], await LinkedArticlesAsync());

        async Task<JsonElement[]> PreparedMaterialsAsync()
        {
            var context = await BuildPreparedAsync(scope, document.Id);
            return context.Data.Where(pair => pair.Key.Equals("Материалы", StringComparison.OrdinalIgnoreCase))
                .Select(pair => ((JsonElement)pair.Value!)[0]).ToArray();
        }

        async Task<string[]> LinkedArticlesAsync() => (await PreparedMaterialsAsync())
            .Where(row => row.TryGetProperty("Качество", out _))
            .Select(row => row.GetProperty("Артикул").GetString()!).ToArray();
    }

    [Theory]
    [InlineData(false, true)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    public async Task IdentityImpactCountsLinkLossWhenRootAliasesMerge(bool typedSecondField, bool sameArticle)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var secondArticle = sameArticle ? "первый" : "второй";
        await m.Send(new UpdateRequisitesCommand(document.Id, J($$"""
            {'Материалы':[{'Артикул':'первый'}],'материалы':[{'Артикул':'{{secondArticle}}'}]}
            """)));
        var type = (await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>()
            .GetByIdAsync(seed.ActTypeId))!;
        using var merged = JsonDocument.Parse(type.Schema.RootElement.GetRawText());
        var visible = Assert.Single(await PreparedRowsAsync()).GetProperty("Артикул").GetString();
        var linked = sameArticle || visible == "второй" ? "первый" : "второй";
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-MERGED");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(linked)], certificate.Id));
        var secondType = typedSecondField ? $",'typeId':'{seed.MaterialTypeId}'" : "";
        using var distinct = J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'Сертификат','type':'doc-ref'},{'key':'материалы','type':'array'{{secondType}}}]}
            """);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, distinct));
        var before = await PreparedRowsAsync();
        Assert.Equal(2, before.Length);
        var names = before.Where(row => row.TryGetProperty("Качество", out _)).Select(CertificateName).ToArray();
        Assert.Equal(sameArticle ? new[] { "QA-MERGED", "QA-MERGED" } : ["QA-MERGED"], names);

        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.ActTypeId, merged));
        Assert.True(preview.Changed);
        Assert.Equal(sameArticle ? 0 : 1, preview.AffectedLinks);
        Assert.Equal(sameArticle ? 0 : 1, preview.LostLinks);
        Assert.Equal(0, preview.ConflictingLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, merged));
        var after = Assert.Single(await PreparedRowsAsync());
        Assert.Equal(visible, after.GetProperty("Артикул").GetString());
        if (sameArticle)
            Assert.Equal("QA-MERGED", CertificateName(after));
        else
            Assert.False(after.TryGetProperty("Качество", out _));

        async Task<JsonElement[]> PreparedRowsAsync()
        {
            var context = await BuildPreparedAsync(scope, document.Id);
            return context.Data.Where(pair => pair.Key.Equals("Материалы", StringComparison.OrdinalIgnoreCase))
                .Select(pair => ((JsonElement)pair.Value!)[0]).ToArray();
        }
    }

    [Theory]
    [InlineData(true, 1)]
    [InlineData(false, 0)]
    public async Task IdentityImpactCountsBindingOwnersByDocumentFacet(bool hasFacet, int unverified)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var owner = hasFacet
            ? await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.MaterialTypeId))
            : await m.Send(new CreateCommonDataEntryCommand("Карточка", seed.ActTypeId, J("{}"),
                CatalogScope.Set, seed.SetId));
        Assert.Equal(hasFacet, owner.IsDocument);
        await BindAsync(scope, owner.Id, "Материалы", "N\nМуфта\n", new() { ["Наименование"] = "N" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-BINDING");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        using var draft = J("""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);

        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));

        Assert.True(preview.Changed);
        Assert.Equal(unverified, preview.UnverifiedLinks);
    }

    private static JsonDocument IdentityByArticle() => J("""
        {'fields':[{'key':'Наименование','type':'string'},
          {'key':'Артикул','type':'string','tags':['identity']},
          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
        """);

    [Fact]
    public async Task IdentityOrderPreviewAndPdfPreserveTheExactMatch()
    {
        TypstRequired.Ensure();
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var original = Schema(1, 2);
        var seed = await SeedAsync(scope, original);
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'{{unit.Id}}','Единица':{'$ref':'catalog','entryId':'{{unit.Id}}'} }]}
            """)));
        var documentReader = scope.ServiceProvider.GetRequiredService<IDocumentReferenceSourceReader>();
        var source = Assert.Single(await documentReader.ReadDocumentReferenceSourcesAsync([act.Id, unit.Id], default));
        Assert.Equal(act.Id, source.Id);
        Assert.NotNull(source.Facet);
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"{unit.Id} | {unit.Id}")], exact.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"{unit.Id} | ")], legacy.Id));
        var beforePrepared = await BuildPreparedAsync(scope, act.Id);
        Assert.Equal("QA-EXACT", CertificateName(MaterialOf(beforePrepared)));
        Assert.Contains("QA-EXACT", await PrintOrdinaryPdfAsync());

        using var draft = J(Schema(2, 1));
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.True(preview.Changed);
        Assert.Equal(new[] { "Артикул", "Единица" }, preview.Before);
        Assert.Equal(new[] { "Единица", "Артикул" }, preview.After);
        Assert.Equal(0, preview.AffectedLinks);
        Assert.Equal(0, preview.LostLinks);
        Assert.Equal(0, preview.ConflictingLinks);
        Assert.Equal(0, preview.UnverifiedLinks);

        using var client = await GrantedSignIn.WithPermissionsAsync(fixture, "core.types.edit");
        using var response = await client.PostAsJsonAsync($"/api/document-types/{seed.MaterialTypeId}/identity-impact",
            new { Schema = draft.RootElement.GetRawText() });
        response.EnsureSuccessStatusCode();
        var warning = Assert.IsType<MaterialIdentityImpact>(await response.Content.ReadFromJsonAsync<MaterialIdentityImpact>());
        Assert.True(warning.Changed);
        Assert.Equal(preview.Before, warning.Before.ToArray());
        Assert.Equal(preview.After, warning.After.ToArray());
        Assert.Equal(0, warning.AffectedLinks);
        Assert.False(await CoreCatalogProjectionHandler.HasQualityLinkRiskAsync(m, seed.MaterialTypeId, draft, default));
        var stored = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(seed.MaterialTypeId);
        using var originalSchema = J(original);
        Assert.True(JsonElement.DeepEquals(originalSchema.RootElement, stored!.Schema.RootElement));
        Assert.Contains("QA-EXACT", await PrintOrdinaryPdfAsync());

        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        Assert.Equal("QA-EXACT", CertificateName(MaterialOf(await BuildPreparedAsync(scope, act.Id))));
        Assert.Contains("QA-EXACT", await PrintOrdinaryPdfAsync());
        var links = await scope.ServiceProvider.GetRequiredService<IRepository<MaterialQualityLink>>().GetAllAsync();
        Assert.Equal(new[] { $"{unit.Id} | ", $"{unit.Id} | {unit.Id}" }, links.Select(link => link.MaterialKey).Order());

        string Schema(int articleOrder, int referenceOrder) => $$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:{{articleOrder}}']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:{{referenceOrder}}']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;

        static JsonElement MaterialOf(GenerationContext context) => ((JsonElement)context.Data["Материалы"]!)[0];

        async Task<string> PrintOrdinaryPdfAsync()
        {
            var view = DocumentView.From((await m.Send(new GetDocumentInstanceQuery(act.Id)))!);
            var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
            var context = await builder.BuildAsync(view, TestAccess.All, await builder.LoadSchemasAsync(default), default);
            var generator = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorFactory>().Create(OutputFormat.Pdf);
            var bytes = await generator.GenerateAsync(new("""
                #let row = json("data.json").at("Материалы").first()
                #let cert = row.at("Качество", default: none)
                #if cert == none { [NO-CERT] } else { cert.at("displayName") }
                """, OutputFormat.Pdf, context.Context));
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
            return pdf.GetPage(1).Text;
        }
    }
}
