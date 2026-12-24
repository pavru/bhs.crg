using System.Text.Json;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.DataSets;
using BHS.CRG.Infrastructure.Generation;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData("removed-spelling", "N")]
    [InlineData("inherited-alias", "N")]
    [InlineData("schema-default", "N")]
    [InlineData("saved-material", "@@ref:source")]
    [InlineData("saved-material", "@@file:source")]
    public async Task IdentityImpact_FindsMaterialMaskedByAScalarCsvValue(string fallback, string column)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        using var oldSchema = fallback switch
        {
            "removed-spelling" => J($$"""
                {"fields":[{"key":"Material","type":"string"},{"key":"material","type":"complex","typeId":"{{seed.MaterialTypeId}}"}]}
                """),
            "schema-default" => J("""{"fields":[{"key":"Material","type":"number","defaultValue":{"Артикул":"17"}}]}"""),
            _ => J("""{"fields":[{"key":"Material","type":"number"}]}"""),
        };
        using var draft = J(fallback == "schema-default"
            ? """{"fields":[{"key":"Material","type":"string","defaultValue":{"Артикул":"17"}}]}"""
            : """{"fields":[{"key":"Material","type":"string"}]}""");
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт скалярного CSV", "ScalarCsvMaskingAct",
            DocumentTypeKind.Document, null, oldSchema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        if (fallback == "removed-spelling")
            await m.Send(new UpdateRequisitesCommand(act.Id, J("""{"material":{"Артикул":"17"}}""")));
        if (fallback == "saved-material")
            await m.Send(new UpdateRequisitesCommand(act.Id, J("""{"Material":{"Артикул":"17"}}""")));
        if (fallback == "inherited-alias")
        {
            var basisType = await m.Send(new CreateDocumentTypeCommand("Основа для скалярного CSV", "ScalarCsvMaskingBasis",
                DocumentTypeKind.Composite, null, J("""{"fields":[{"key":"Material","type":"string"},{"key":"material","type":"complex"}]}""")));
            var basis = await m.Send(new CreateCommonDataEntryCommand("Основа", basisType.Id,
                J("""{"Material":"база","material":{"Артикул":"17"}}"""), CatalogScope.System, null));
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
                {"_baseRef":{"kind":"catalog","id":"{{basis.Id}}"},"Material":"своё"}
                """)));
        }
        await BindAsync(scope, act.Id, null, $"{column},X\n,1\n", new() { ["Material"] = column });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-MASKED");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        var before = await ReadPreparedScalarValueAsync(act.Id, fallback == "removed-spelling" ? "material" : "Material");
        Assert.Equal("QA-SCALAR-MASKED", CertificateName(Assert.IsType<JsonElement>(before)));

        var impact = await ReadCsvImpactAsync(actType.Id, draft);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        Assert.Equal("", Assert.IsType<string>(await ReadPreparedScalarValueAsync(act.Id, "Material")));

        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task IdentityImpact_ChecksIfLaterScalarBindingWritesTheSameField(bool sameField, bool computedNull)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с привязками одной колонки", "ScalarCsvWriteOrderAct",
            DocumentTypeKind.Document, null, J($$"""
                {"fields":[{"key":"Material","type":"complex","typeId":"{{seed.MaterialTypeId}}"},
                  {"key":"Примечание","type":"string"},{"key":"Материалы","type":"array","typeId":"{{seed.MaterialTypeId}}"}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J("""{"Материалы":[{"Артикул":"17"}]}""")));
        var column = computedNull ? "R" : "A";
        await BindAsync(scope, act.Id, null, "A,X\n17,1\n", new() { ["Material"] = ScalarInline(seed.MaterialTypeId, "Артикул", column) });
        var data = scope.ServiceProvider.GetRequiredService<IDataSetService>();
        var earlier = Assert.Single(await data.ListBindingsAsync(act.Id, default));
        if (computedNull)
            Assert.NotNull(await data.SetSourceProcessingAsync(earlier.SourceId, new SetSourceProcessingInput
            {
                ComputedColumns = ProcessingPart.Of(new[] { new { alias = column, expr = "A === '17' ? A : null" } }),
            }, TestAccess.All, default));
        Assert.NotNull(await data.CreateBindingAsync(new CreateBindingInput(act.Id, earlier.SourceId, null,
            new() { [sameField ? "Material" : "Примечание"] = column }), default));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-ORDER");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));

        var overwritten = sameField && !computedNull;
        var before = await ReadBoundMaterialAsync();
        if (overwritten) Assert.Equal("17", Assert.IsType<string>(before));
        else Assert.Equal("QA-SCALAR-ORDER", CertificateName(Assert.IsType<JsonElement>(before)));

        using var draft = J("""
            {"fields":[{"key":"Артикул","type":"number","tags":["identity"]},{"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        var impact = await ReadCsvImpactAsync(seed.MaterialTypeId, draft);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        var after = await ReadBoundMaterialAsync();
        if (overwritten) Assert.Equal("17", Assert.IsType<string>(after));
        else
        {
            var row = Assert.IsType<JsonElement>(after);
            Assert.Equal(17, row.GetProperty("Артикул").GetInt32());
            Assert.False(row.TryGetProperty("Качество", out _));
        }
        Assert.Equal("QA-SCALAR-ORDER", CertificateName(Assert.IsType<JsonElement>(
            await ReadPreparedScalarValueAsync(act.Id, "Материалы"))[0]));

        Assert.Equal(overwritten ? 0 : 1, impact.AffectedLinks);
        Assert.Equal(overwritten ? 0 : 1, impact.UnverifiedLinks);

        async Task<object?> ReadBoundMaterialAsync()
        {
            if (!computedNull) return await ReadPreparedScalarValueAsync(act.Id, "Material");
            using var read = fixture.Services.CreateScope();
            var loader = new RepeatedComputedRows();
            var resolver = ActivatorUtilities.CreateInstance<DataSetResolver>(read.ServiceProvider, loader);
            var context = await BuildPreparedAsync(read, act.Id, resolver);
            Assert.Equal(new string?[] { "17", null }, loader.Values);
            return context.Data["Material"];
        }
    }

    [Theory]
    [InlineData("N", true, false, false)]
    [InlineData("N", true, true, false)]
    [InlineData("", true, false, false)]
    [InlineData(null, true, false, false)]
    [InlineData(null, false, false, false)]
    [InlineData("N", true, true, true)]
    public async Task IdentityImpact_ChecksObjectDefaultEditsWithTheSameScalarType(string? column,
        bool mapOther, bool savedMaterial, bool removeRequisite)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        using var oldSchema = Schema(removeRequisite ? "18" : "17");
        using var draft = Schema(removeRequisite ? "17" : "18");
        var type = await m.Send(new CreateDocumentTypeCommand("Акт с умолчанием", "ScalarCsvDefaultEditAct",
            DocumentTypeKind.Document, null, oldSchema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, type.Id));
        if (savedMaterial) await m.Send(new UpdateRequisitesCommand(act.Id, removeRequisite
            ? J("""{"Material":"вручную"}""") : J("""{"Material":{"Артикул":"17"}}""")));
        var mapping = new Dictionary<string, string>();
        if (mapOther) mapping["Other"] = "X";
        if (column is not null) mapping["Material"] = column;
        await BindAsync(scope, act.Id, null, "N,X\n,1\n", mapping);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-DEFAULT-EDIT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        var before = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
        if (removeRequisite) Assert.Equal("вручную", before.GetString());
        else Assert.Equal("QA-SCALAR-DEFAULT-EDIT", CertificateName(before));

        using var replacement = J("{}");
        var impact = await m.Send(new MaterialIdentityImpactQuery(type.Id, draft,
            removeRequisite ? [new(act.Id, replacement.RootElement)] : null));
        var affected = !savedMaterial || removeRequisite;
        Assert.Equal(affected, impact.Changed);
        Assert.Equal(affected ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(affected ? 1 : 0, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(type.Id, draft));
        if (removeRequisite) await m.Send(new UpdateRequisitesCommand(act.Id, replacement));
        var after = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
        Assert.Equal(savedMaterial ? "17" : "18", after.GetProperty("Артикул").GetString());
        if (savedMaterial) Assert.Equal("QA-SCALAR-DEFAULT-EDIT", CertificateName(after));
        else Assert.False(after.TryGetProperty("Качество", out _));

        static JsonDocument Schema(string article) => J($$"""
            {"fields":[{"key":"Material","type":"number","defaultValue":{"Артикул":"{{article}}"} },
              {"key":"Other","type":"string"}]}
            """);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task IdentityImpact_ChecksUnchangedObjectDefaultWhenFieldCasingChanges(bool distinctSpellings)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        using var beforeSchema = Schema("material", distinctSpellings);
        using var draft = Schema(distinctSpellings ? "material" : "Material", separateField: false);
        var type = await m.Send(new CreateDocumentTypeCommand("Регистр умолчания", "ScalarCsvDefaultCase",
            DocumentTypeKind.Document, null, beforeSchema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, type.Id));
        if (distinctSpellings) await m.Send(new UpdateRequisitesCommand(act.Id, J("""{"Material":"вручную"}""")));
        await BindAsync(scope, act.Id, null, "X\n1\n", new() { ["Other"] = "X" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-DEFAULT-CASE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));

        Assert.Equal("QA-SCALAR-DEFAULT-CASE", CertificateName(Assert.IsType<JsonElement>(
            await ReadPreparedScalarValueAsync(act.Id, "material"))));
        await AssertScalarImpactAsync(type.Id, draft, affected: distinctSpellings);
        await m.Send(new UpdateDocumentTypeSchemaCommand(type.Id, draft));
        var after = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "material"));
        if (distinctSpellings) Assert.Equal("вручную", after.GetString());
        else Assert.Equal("QA-SCALAR-DEFAULT-CASE", CertificateName(after));

        static JsonDocument Schema(string key, bool separateField)
        {
            var separate = separateField ? """{"key":"Material","type":"string"},""" : "";
            return J($$"""
                {"fields":[{{separate}} {"key":"{{key}}","type":"number","defaultValue":{"Артикул":"17"} },
                  {"key":"Other","type":"string"}]}
                """);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_ChecksObjectDefaultAfterReplacingTheBaseReference(bool replaceBasis)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        using var schema = J("""{"fields":[{"key":"Material","type":"number","defaultValue":{"Артикул":"17"}}]}""");
        var type = await m.Send(new CreateDocumentTypeCommand("Умолчание после основы", "ScalarCsvBaseDefaultAct",
            DocumentTypeKind.Document, null, schema));
        var basisType = await m.Send(new CreateDocumentTypeCommand("Реквизиты основы", "ScalarCsvBaseDefaultType",
            DocumentTypeKind.Composite, null, J("""{"fields":[{"key":"Material","type":"string"}]}""")));
        var basis = await m.Send(new CreateCommonDataEntryCommand("Основа", basisType.Id,
            J("""{"Material":"вручную"}"""), CatalogScope.System, null));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, type.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""{"_baseRef":{"kind":"catalog","id":"{{basis.Id}}"} }""")));
        await BindAsync(scope, act.Id, null, "N,X\n,1\n", new() { ["Material"] = "N" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-DEFAULT-BASE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));

        Assert.Equal("вручную", Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material")).GetString());
        using var replacement = J("{}");
        var impact = await m.Send(new MaterialIdentityImpactQuery(type.Id, schema,
            [new(replaceBasis ? basis.Id : act.Id, replacement.RootElement)]));
        if (replaceBasis)
        {
            using var editScope = fixture.Services.CreateScope();
            var editor = M(editScope);
            var current = (await editor.Send(new GetCommonDataEntryQuery(basis.Id)))!;
            await editor.Send(new UpdateCommonDataEntryCommand(basis.Id, "Основа", replacement, TestAccess.All, current.Version));
        }
        else await m.Send(new UpdateRequisitesCommand(act.Id, replacement));

        var after = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
        Assert.Equal("QA-SCALAR-DEFAULT-BASE", CertificateName(after));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_ChecksChangesBehindAnUnchangedObjectDefault(bool nestedReference)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var refType = await m.Send(new CreateDocumentTypeCommand("Нейтральный справочник", "ScalarCsvDefaultRefType",
            DocumentTypeKind.Composite, null, J("""{"fields":[{"key":"Артикул","type":"string"}]}""")));
        var card = await m.Send(new CreateCommonDataEntryCommand("Запись", refType.Id,
            J("""{"Артикул":"17"}"""), CatalogScope.System, null));
        var reference = $$"""{"$ref":"catalog","entryId":"{{card.Id}}"}""";
        var defaultValue = nestedReference ? $"[{reference}]" : reference;
        using var schema = J($$"""
            {"fields":[{"key":"Material","type":"number","defaultValue":{{defaultValue}} },
                {"key":"Other","type":"string"}]}
            """);
        var docType = await m.Send(new CreateDocumentTypeCommand("Умолчание-ссылка", "ScalarCsvDefaultRefDoc",
            DocumentTypeKind.Document, null, schema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        await BindAsync(scope, act.Id, null, "N,X\n,1\n", new() { ["Material"] = "N", ["Other"] = "X" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-DEFAULT-REF");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        var before = await ReadMaterialAsync();
        Assert.Equal("QA-SCALAR-DEFAULT-REF", CertificateName(before));
        using var replacement = J("""{"Артикул":"18"}""");
        var other = await m.Send(new CreateCommonDataEntryCommand("Другая запись", refType.Id,
            J("""{"Артикул":"21"}"""), CatalogScope.System, null));
        var unrelated = await m.Send(new MaterialIdentityImpactQuery(docType.Id, schema,
            [new(other.Id, replacement.RootElement)]));
        Assert.False(unrelated.Changed);
        Assert.Equal(0, unrelated.UnverifiedLinks);

        var impact = await m.Send(new MaterialIdentityImpactQuery(docType.Id, schema,
            [new(card.Id, replacement.RootElement)]));
        using var editScope = fixture.Services.CreateScope();
        var editor = M(editScope);
        var current = (await editor.Send(new GetCommonDataEntryQuery(card.Id)))!;
        await editor.Send(new UpdateCommonDataEntryCommand(card.Id, "Запись", replacement, TestAccess.All, current.Version));
        var after = await ReadMaterialAsync();
        Assert.Equal("18", after.GetProperty("Артикул").GetString());
        Assert.False(after.TryGetProperty("Качество", out _));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        async Task<JsonElement> ReadMaterialAsync()
        {
            var value = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
            return nestedReference ? Assert.Single(value.EnumerateArray()) : value;
        }
    }

    [Theory]
    [InlineData(7)]
    [InlineData(8)]
    public async Task IdentityImpact_ChecksDefaultArticleReferenceAtMaterialDepthLimit(int arrays)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник артикула", "ScalarCsvDepthSource",
            DocumentTypeKind.Document, null, J("""{"fields":[{"key":"Article","type":"string"}]}""")));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(source.Id, J("""{"Article":"17"}""")));
        var defaultValue = $$"""{"Артикул":{"$ref":"document","instanceId":"{{source.Id}}","fieldKey":"Article"} }""";
        for (var i = 0; i < arrays; i++) defaultValue = "[" + defaultValue + "]";
        using var schema = J($$"""
            {"fields":[{"key":"Material","type":"number","defaultValue":{{defaultValue}} },
                {"key":"Other","type":"string"}]}
            """);
        var consumerType = await m.Send(new CreateDocumentTypeCommand("Материал на максимальной глубине", "ScalarCsvDepthConsumer",
            DocumentTypeKind.Document, null, schema));
        var consumer = await m.Send(new AddDocumentToSetCommand(seed.SetId, consumerType.Id));
        await BindAsync(scope, consumer.Id, null, "N,X\n,1\n", new() { ["Material"] = "N", ["Other"] = "X" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-DEFAULT-DEPTH");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));

        var before = await ReadMaterialAsync();
        Assert.Equal("17", before.GetProperty("Артикул").GetString());
        var canAttachCertificate = arrays == 7;
        if (canAttachCertificate) Assert.Equal("QA-DEFAULT-DEPTH", CertificateName(before));
        else Assert.False(before.TryGetProperty("Качество", out _));
        using var replacement = J("""{"Article":"18"}""");
        var impact = await m.Send(new MaterialIdentityImpactQuery(consumerType.Id, schema,
            [new(source.Id, replacement.RootElement)]));
        await m.Send(new UpdateRequisitesCommand(source.Id, replacement));
        var after = await ReadMaterialAsync();
        Assert.Equal("18", after.GetProperty("Артикул").GetString());
        Assert.False(after.TryGetProperty("Качество", out _));
        Assert.Equal(canAttachCertificate, impact.Changed);
        Assert.Equal(canAttachCertificate ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(canAttachCertificate ? 1 : 0, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        async Task<JsonElement> ReadMaterialAsync()
        {
            var value = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(consumer.Id, "Material"));
            for (var i = 0; i < arrays; i++) value = Assert.Single(value.EnumerateArray());
            return value;
        }
    }

    [Fact]
    public async Task IdentityImpact_ChecksDefaultInstanceReferenceAfterSourceCaseRulesChange()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        using var beforeSchema = J("""{"fields":[{"key":"Артикул","type":"string"},{"key":"артикул","type":"string"}]}""");
        using var proposedSchema = J("""{"fields":[{"key":"Артикул","type":"string"}]}""");
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник артикула", "ScalarCsvDefaultCaseSource",
            DocumentTypeKind.Document, null, beforeSchema));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(source.Id, J("""{"Артикул":"17"}""")));
        await m.Send(new UpdatePluginDataCommand(source.Id, J("""{"артикул":"18"}""")));
        using var schema = J($$"""
            {"fields":[{"key":"Material","type":"number","defaultValue":{"$ref":"instance","instanceId":"{{source.Id}}"} },
                {"key":"Other","type":"string"}]}
            """);
        var consumerType = await m.Send(new CreateDocumentTypeCommand("Документ с умолчанием", "ScalarCsvDefaultCaseConsumer",
            DocumentTypeKind.Document, null, schema));
        var consumer = await m.Send(new AddDocumentToSetCommand(seed.SetId, consumerType.Id));
        await BindAsync(scope, consumer.Id, null, "N,X\n,1\n", new() { ["Material"] = "N", ["Other"] = "X" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-DEFAULT-REFERENCED-CASE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));

        var before = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(consumer.Id, "Material"));
        Assert.Equal("17", before.GetProperty("Артикул").GetString());
        Assert.Equal("QA-DEFAULT-REFERENCED-CASE", CertificateName(before));
        var impact = await m.Send(new MaterialIdentityImpactQuery(sourceType.Id, proposedSchema));
        await m.Send(new UpdateDocumentTypeSchemaCommand(sourceType.Id, proposedSchema));
        var after = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(consumer.Id, "Material"));
        Assert.Equal("18", after.GetProperty("Артикул").GetString());
        Assert.False(after.TryGetProperty("Качество", out _));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
    }

    [Theory]
    [InlineData("reference", false, true)]
    [InlineData("reference", true, true)]
    [InlineData("text", false, false)]
    [InlineData("manual-quality", false, false)]
    [InlineData("inside-quality", false, false)]
    [InlineData("beside-quality", false, true)]
    [InlineData("empty-quality", false, true)]
    public async Task IdentityImpact_ChecksKeyRoleChangeInUnchangedDefault(string mode, bool nested, bool losesCertificate)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var referenceRow = MaterialRow(unit.Id);
        const string manualQuality = """{"НомерДок":"ручной"}""";
        var material = mode switch
        {
            "text" => $$"""{"Артикул":"Муфта","Единица":"Штука","СправочнаяЕдиница":{"$ref":"catalog","entryId":"{{unit.Id}}"} }""",
            "manual-quality" => referenceRow.Insert(referenceRow.LastIndexOf('}'), $$""","Качество":{{manualQuality}} """),
            "inside-quality" => $$"""{"Качество":{{referenceRow}} }""",
            "beside-quality" => $$"""{"Качество":{{manualQuality}},"Позиция":{{referenceRow}} }""",
            "empty-quality" => referenceRow.Insert(referenceRow.LastIndexOf('}'), ""","Качество":{} """),
            _ => referenceRow,
        };
        var defaultValue = nested ? $"[{material}]" : material;
        using var schema = J($$"""
            {"fields":[{"key":"Material","type":"number","defaultValue":{{defaultValue}} },
                {"key":"Other","type":"string"}]}
            """);
        var docType = await m.Send(new CreateDocumentTypeCommand("Умолчание со ссылочным ключом", "ScalarCsvDefaultKeyMode",
            DocumentTypeKind.Document, null, schema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        await BindAsync(scope, act.Id, null, "N,X\n,1\n", new() { ["Other"] = "X" });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-SCALAR-DEFAULT-REFERENCE-MODE");
        var key = mode == "text" ? "муфта | штука" : $"муфта | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key)], certificate.Id));
        var before = await ReadMaterialAsync();
        using var draft = J("""
            {"fields":[{"key":"Артикул","type":"string","tags":["identity:1"]},
                {"key":"Единица","type":"string","tags":["identity:2"]},
                {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        var after = await ReadMaterialAsync();
        if (mode is "manual-quality" or "inside-quality" or "beside-quality")
        {
            var priorQuality = before.GetProperty("Качество");
            var nextQuality = after.GetProperty("Качество");
            Assert.True(JsonElement.DeepEquals(priorQuality, nextQuality));
            if (mode == "inside-quality")
            {
                Assert.Equal("Муфта", nextQuality.GetProperty("Артикул").GetString());
                Assert.False(nextQuality.TryGetProperty("Качество", out _));
            }
            else Assert.Equal("ручной", nextQuality.GetProperty("НомерДок").GetString());
        }
        if (mode is not ("manual-quality" or "inside-quality"))
        {
            var beforeRow = mode == "beside-quality" ? before.GetProperty("Позиция") : before;
            var afterRow = mode == "beside-quality" ? after.GetProperty("Позиция") : after;
            Assert.Equal("QA-SCALAR-DEFAULT-REFERENCE-MODE", CertificateName(beforeRow));
            if (losesCertificate) Assert.False(MaterialIdentity.HasQualityDoc(afterRow, "Качество"));
            else Assert.Equal("QA-SCALAR-DEFAULT-REFERENCE-MODE", CertificateName(afterRow));
        }
        Assert.Equal(losesCertificate ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(losesCertificate ? 1 : 0, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        async Task<JsonElement> ReadMaterialAsync()
        {
            var value = Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Material"));
            return nested ? Assert.Single(value.EnumerateArray()) : value;
        }
    }

    private sealed class RepeatedComputedRows : IDataSetRowLoader
    {
        public List<string?> Values { get; } = [];

        public Task<LoadedRows> LoadAsync(DataSetSource source, DataAccess access, CancellationToken ct)
        {
            // Обработчик запускается на каждую привязку. Вторая оценка даёт null.
            var rows = DataSetComputedColumnExecutor.Apply(source.ComputedColumns,
                [new Dictionary<string, string?> { ["A"] = Values.Count == 0 ? "17" : null }]);
            Values.Add(Assert.Single(rows)["R"]);
            return Task.FromResult(new LoadedRows(rows, 1));
        }

        public async Task<List<IReadOnlyDictionary<string, string?>>> LoadRowsAsync(DataSetSource source, DataAccess access, CancellationToken ct)
            => [.. (await LoadAsync(source, access, ct)).Rows];
    }
}
