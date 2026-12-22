using System.Text.Json;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData("plugin-id", false)]
    [InlineData("plugin-marker", false)]
    [InlineData("plugin-id", true)]
    [InlineData("base", false)]
    [InlineData("base", true)]
    public async Task IdentityImpact_LoadsCatalogReferenceComposedFromSources(string mode, bool archive)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var neutral = await m.Send(new CreateDocumentTypeCommand("Нейтральная карточка", "ComposedReferenceCard",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}")));
        var card = await m.Send(new CreateCommonDataEntryCommand("Муфта", neutral.Id,
            J("{'Артикул':'Муфта','Марка':'Переходная муфта'}"), CatalogScope.System, null));
        Guid actId;
        if (mode == "base")
        {
            var basis = await m.Send(new CreateCommonDataEntryCommand("Основа указателя", neutral.Id,
                J("{'$ref':'catalog'}"), CatalogScope.System, null));
            var composed = await m.Send(new CreateCommonDataEntryCommand("Составной указатель", neutral.Id,
                J($$"""{'_baseRef':'{{basis.Id}}','entryId':'{{card.Id}}'}"""), CatalogScope.System, null));
            var doc = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            await m.Send(new UpdateRequisitesCommand(doc.Id,
                J($$"""{'Источник':{'$ref':'catalog','entryId':'{{composed.Id}}'} }""")));
            actId = doc.Id;
        }
        else
        {
            var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            var marker = J("{'$ref':'catalog'}");
            var id = J($$"""{'entryId':'{{card.Id}}'}""");
            await m.Send(new UpdateRequisitesCommand(source.Id, mode == "plugin-id" ? marker : id));
            await m.Send(new UpdatePluginDataCommand(source.Id, mode == "plugin-id" ? id : marker));
            actId = await CreateDocumentReferencingAsync(scope, seed.SetId, seed.ActTypeId, source.Id);
        }
        if (archive)
            Assert.Equal(ArchiveOutcome.Changed,
                await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(card.Id, true));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-COMPOSED");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        Assert.Equal("QA-COMPOSED", CertificateName(await PreparedRow()));

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        Assert.False((await PreparedRow()).TryGetProperty("Качество", out _));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("переходная муфта")], certificate.Id));
        Assert.Equal("QA-COMPOSED", CertificateName(await PreparedRow()));
        Assert.Equal(1, preview.AffectedLinks);
        Assert.Equal(0, preview.LostLinks);
        Assert.Equal(0, preview.ConflictingLinks);

        async Task<JsonElement> PreparedRow() => (JsonElement)(await BuildPreparedAsync(scope, actId)).Data["Источник"]!;
    }

    [Theory]
    [InlineData("Источник", "источник")]
    [InlineData("источник", "Источник")]
    public async Task IdentityImpact_MatchesExactAndCaseAliasSegmentsInSamePath(string beforeKey, string afterKey)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var distinct = await m.Send(new CreateDocumentTypeCommand("Источник с двумя полями", "MixedPathDistinct",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
            """)));
        var before = await m.Send(new AddDocumentToSetCommand(seed.SetId, distinct.Id));
        var after = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(before.Id, J("{'Материалы':[{'Артикул':'Муфта'}]}")));
        await m.Send(new UpdateRequisitesCommand(after.Id, J("{'Материалы':[{'Артикул':'Муфта'}]}")));
        var actId = await CreateDocumentReferencingAsync(scope, seed.SetId, distinct.Id, before.Id);
        await m.Send(new UpdateRequisitesCommand(actId, Source(beforeKey, before.Id)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-MIXED-PATH");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        Assert.Equal("QA-MIXED-PATH", await PreparedCertificate(beforeKey));

        using var replacement = Source(afterKey, after.Id);
        var material = (await m.Send(new GetDocumentTypeQuery(seed.MaterialTypeId)))!;
        var preview = await m.Send(new MaterialIdentityImpactQuery(material.Id, material.Schema,
            [new(actId, replacement.RootElement)]));
        await m.Send(new UpdateRequisitesCommand(actId, replacement));
        Assert.Equal("QA-MIXED-PATH", await PreparedCertificate(afterKey));
        Assert.False(preview.Changed);
        Assert.Equal(0, preview.AffectedLinks);
        Assert.Equal(0, preview.ConflictingLinks);

        static JsonDocument Source(string key, Guid id) => J($$"""{'{{key}}':{'$ref':'instance','instanceId':'{{id}}'} }""");
        async Task<string?> PreparedCertificate(string key)
        {
            var doc = (JsonElement)(await BuildPreparedAsync(scope, actId)).Data[key]!;
            return CertificateName(Assert.Single(doc.GetProperty("Материалы").EnumerateArray()));
        }
    }
}
