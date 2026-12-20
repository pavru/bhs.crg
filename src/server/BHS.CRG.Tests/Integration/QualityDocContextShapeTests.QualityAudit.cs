using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Generation;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QualityAudit_ChecksInlineCsvMaterialsWithoutAuditingReferencedCatalogRows(bool typedRow)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var wrapper = await m.Send(new CreateDocumentTypeCommand("Строка CSV с материалом", "AuditCsvWrappedMaterial",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт с двумя источниками", "AuditCsvDeferredReferences",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'ПоСсылке','type':'array'},{'key':'Встроенные','type':'array'},
                  {'key':'ИзРеквизитов','type':'complex','typeId':'{{wrapper.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        var card = await m.Send(new CreateCommonDataEntryCommand("Карточка", seed.MaterialTypeId,
            J("{'Артикул':'M42'}"), CatalogScope.System, null));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'ИзРеквизитов':{'Материал':{'$ref':'catalog','entryId':'{{card.Id}}'} } }
            """)));
        await BindAsync(scope, act.Id, "ПоСсылке", "N\nКарточка\n", new()
        {
            ["Материал"] = $$"""@@ref:{"strategy":"Name","column":"N","typeId":"{{seed.MaterialTypeId}}"}""",
        }, wrapper.Id);
        await BindAsync(scope, act.Id, "Встроенные", "A\nM43\n", new()
        {
            ["Материал"] = $$"""@@inline:{"typeId":"{{seed.MaterialTypeId}}","fields":{"Артикул":"A"} }""",
        }, typedRow ? wrapper.Id : null);

        var selectable = Assert.Single(await ReadQualityMaterialsAsync(act.Id), row => row.Key == "m43");
        Assert.Equal(seed.MaterialTypeId, selectable.MaterialTypeId);
        var audit = await BuildQualityAuditAsync(act.Id);
        Assert.Equal(typedRow ? wrapper.Id : (Guid?)null, audit.Context.TabularBindingTypes["Встроенные"]);
        var referenced = Assert.IsType<JsonElement>(audit.Context.Data["ПоСсылке"])[0].GetProperty("Материал");
        Assert.Equal("M42", referenced.GetProperty("Артикул").GetString());
        var requisite = Assert.IsType<JsonElement>(audit.Context.Data["ИзРеквизитов"]).GetProperty("Материал");
        Assert.Equal("M42", requisite.GetProperty("Артикул").GetString());
        var missing = Assert.Single(audit.Checks);
        Assert.Equal(QualityLinkScanner.Code, missing.Code);
        Assert.Equal("Встроенные[0].Материал.Качество", missing.Path);
    }

    [Theory]
    [InlineData("complex", false)]
    [InlineData("array", false)]
    [InlineData("complex", true)]
    [InlineData("array", true)]
    public async Task QualityAudit_OnlyReportsMissingCertificateInSourceDocument(string fieldType, bool computedArticle)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var sourceMaterialType = computedArticle
            ? (await m.Send(new CreateDocumentTypeCommand("Материал с вычисляемым артикулом", "AuditComputedMaterial",
                DocumentTypeKind.Composite, seed.MaterialTypeId, J("""
                    {'fields':[{'key':'Артикул','type':'string','tags':['identity'],'computed':true,'expression':'String(44)'}]}
                    """)))).Id
            : seed.MaterialTypeId;
        var wrapper = await m.Send(new CreateDocumentTypeCommand("Обёртка материала", "AuditLinkedWrapper",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Материал','type':'{{fieldType}}','typeId':'{{sourceMaterialType}}'}]}
                """)));
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт со ссылкой на материал", "AuditLinkedMaterial",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Источник','type':'{{fieldType}}','typeId':'{{sourceMaterialType}}'},
                           {'key':'Обёртка','type':'complex','typeId':'{{wrapper.Id}}'},
                           {'key':'СвойМатериал','type':'complex','typeId':'{{seed.MaterialTypeId}}'},
                           {'key':'ПустойСертификат','type':'complex'}]}
                """)));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        var consumer = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        var material = computedArticle ? "{}" : "{'Артикул':'M42'}";
        var isArray = fieldType == "array";
        var sourceValue = isArray ? $"[{material}]" : material;
        await m.Send(new UpdateRequisitesCommand(source.Id, J($$"""
            {'Источник':{{sourceValue}},'ПустойСертификат':{} }
            """)));
        await m.Send(new UpdateRequisitesCommand(consumer.Id, J($$"""
            {'Обёртка':{'Материал':{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'Источник'} },
             'СвойМатериал':{'Артикул':'M43',
               'Качество':{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'ПустойСертификат'} } }
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "M43");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("m43", null)], certificate.Id));

        var sourceAudit = await BuildQualityAuditAsync(source.Id);
        var missing = Assert.Single(sourceAudit.Checks);
        Assert.Equal(QualityLinkScanner.Code, missing.Code);
        Assert.Equal(isArray ? "Источник[0].Качество" : "Источник.Качество", missing.Path);

        var consumerAudit = await BuildQualityAuditAsync(consumer.Id);
        var value = Assert.IsType<JsonElement>(consumerAudit.Context.Data["Обёртка"]).GetProperty("Материал");
        Assert.Equal(computedArticle ? "44" : "M42", (isArray ? value[0] : value).GetProperty("Артикул").GetString());
        Assert.DoesNotContain("$quality-entry-", value.GetRawText(), StringComparison.Ordinal);
        Assert.Equal(certificate.DisplayName, CertificateName(Assert.IsType<JsonElement>(consumerAudit.Context.Data["СвойМатериал"])));
        Assert.Empty(consumerAudit.Checks);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task QualityAudit_ChecksSavedInlineAfterReplacingAndDeletingWrapperType(bool replacementIsMaterial)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var oldType = await m.Send(new CreateDocumentTypeCommand("Прежняя обёртка", "AuditSavedInlineWrapper",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var replacementType = replacementIsMaterial ? seed.MaterialTypeId
            : (await m.Send(new CreateDocumentTypeCommand("Новая обёртка", "AuditCurrentInlineWrapper",
                DocumentTypeKind.Composite, null, J("{'fields':[]}")))).Id;
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт с сохранённой привязкой", "AuditSavedInline",
            DocumentTypeKind.Document, null, WrapperSchema(oldType.Id)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        var inner = $$"""@@inline:{"typeId":"{{seed.MaterialTypeId}}","fields":{"Артикул":"A"} }""";
        var outer = new { typeId = oldType.Id, fields = new Dictionary<string, string> { ["Материал"] = inner } };
        await BindAsync(scope, act.Id, null, "A\nM45\n", new()
        {
            ["Обёртка"] = "@@inline:" + JsonSerializer.Serialize(outer),
        });
        Assert.Equal("Обёртка.Материал.Качество", Assert.Single((await BuildQualityAuditAsync(act.Id)).Checks).Path);

        await m.Send(new UpdateDocumentTypeSchemaCommand(docType.Id, WrapperSchema(replacementType)));
        await m.Send(new DeleteDocumentTypeCommand(oldType.Id));

        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal(("m45", (Guid?)seed.MaterialTypeId), (row.Key, row.MaterialTypeId));
        var missing = Assert.Single((await BuildQualityAuditAsync(act.Id)).Checks);
        Assert.Equal(QualityLinkScanner.Code, missing.Code);
        Assert.Equal("Обёртка.Материал.Качество", missing.Path);

        var certificate = await AddCertAsync(scope, seed.CertTypeId, "M45");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(row.Key, row.Label)], certificate.Id));
        var matched = await BuildQualityAuditAsync(act.Id);
        var nestedMaterial = Assert.IsType<JsonElement>(matched.Context.Data["Обёртка"]).GetProperty("Материал");
        Assert.Equal(certificate.DisplayName, CertificateName(nestedMaterial));
        Assert.Empty(matched.Checks);

        static JsonDocument WrapperSchema(Guid typeId) => J($$"""
            {'fields':[{'key':'Обёртка','type':'complex','typeId':'{{typeId}}'}]}
            """);
    }

    [Fact]
    public async Task QualityAudit_UsesMaterializedCsvTypeAndHonorsExcludedQualityField()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope, "{'fields':[{'key':'Артикул','type':'string','tags':['identity']}]}");
        var material = await m.Send(new CreateDocumentTypeCommand("Подтип материала", "AuditCsvMaterial",
            DocumentTypeKind.Composite, seed.MaterialTypeId,
            J("{'fields':[{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}")));
        var withoutCertificate = await m.Send(new CreateDocumentTypeCommand("Подтип без сертификата", "AuditCsvNoQuality",
            DocumentTypeKind.Composite, material.Id, J("{'excludedFields':['Качество'],'fields':[]}")));
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт с базовыми и производными строками", "AuditCsvTypes",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[
                  {'key':'Базовые','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'Исключения','type':'array','typeId':'{{material.Id}}'}
                ]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        await BindAsync(scope, act.Id, "Базовые", "A\nA40\n", new() { ["Артикул"] = "A" }, seed.MaterialTypeId);
        await BindAsync(scope, act.Id, "Материалы", "A\nA41\nA42\n", new() { ["Артикул"] = "A" }, material.Id);
        await BindAsync(scope, act.Id, "Исключения", "A\nA43\n", new() { ["Артикул"] = "A" }, withoutCertificate.Id);

        var report = await BuildQualityAuditAsync(act.Id);
        Assert.Equal(seed.MaterialTypeId, report.Context.TabularBindingTypes["Базовые"]);
        Assert.Equal(material.Id, report.Context.TabularBindingTypes["Материалы"]);
        Assert.Equal(withoutCertificate.Id, report.Context.TabularBindingTypes["Исключения"]);
        Assert.Equal(["Материалы[0].Качество", "Материалы[1].Качество"], report.Checks.Select(row => row.Path));
        Assert.All(report.Checks, row => Assert.Equal(QualityLinkScanner.Code, row.Code));

        // Штатный BuildAsync до 2U по-прежнему исходит из объявленного типа поля документа.
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var view = DocumentView.From((await m.Send(new GetDocumentInstanceQuery(act.Id)))!);
        var legacy = await builder.BuildAsync(view, TestAccess.All, await builder.LoadSchemasAsync(default), default);
        var legacyMissing = Assert.Single(legacy.Checks, row => row.Code == QualityLinkScanner.Code);
        Assert.Equal("Исключения[0].Качество", legacyMissing.Path);

        var certificate = await AddCertAsync(scope, seed.CertTypeId, "A41");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("a41", null)], certificate.Id));
        var after = await BuildQualityAuditAsync(act.Id);
        Assert.Equal("Материалы[1].Качество", Assert.Single(after.Checks).Path);
    }

    [Theory]
    [InlineData("typed-csv", "display")]
    [InlineData("untyped-csv", "display")]
    [InlineData("requisites", "display")]
    [InlineData("typed-csv", "different-field")]
    [InlineData("untyped-csv", "different-field")]
    [InlineData("requisites", "different-field")]
    [InlineData("typed-csv", "field")]
    [InlineData("untyped-csv", "inherited-field")]
    [InlineData("requisites", "field")]
    [InlineData("typed-csv", "no-name")]
    [InlineData("typed-csv", "computed-field")]
    [InlineData("untyped-csv", "computed-field")]
    [InlineData("requisites", "computed-field")]
    [InlineData("typed-csv", "linked-computed-field")]
    [InlineData("untyped-csv", "linked-computed-field")]
    [InlineData("requisites", "linked-computed-field")]
    public async Task QualityAudit_UsesTheSameReferenceNamesAsTheLibrary(string source, string nameForm)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var linkedName = nameForm == "linked-computed-field";
        var manufacturerSchema = nameForm == "computed-field" || linkedName
            ? JsonDocument.Parse("""
                {"fields":[{"key":"Марка","type":"string"},
                  {"key":"Наименование","type":"string","computed":true,"expression":"get('Марка') === 'Север' ? 'Север' : 'Восток'"}]}
                """)
            : J("{'fields':[{'key':'Наименование','type':'string'}]}");
        var manufacturers = await m.Send(new CreateDocumentTypeCommand("Производители", "AuditMakerDirectory",
            DocumentTypeKind.Composite, null, manufacturerSchema));
        const string makerName = "Север";
        var displayName = nameForm is "display" or "different-field" ? makerName : " ";
        var lookupName = string.IsNullOrWhiteSpace(displayName) ? "Завод из CSV" : displayName;
        var makerData = nameForm switch
        {
            "different-field" => "{'Наименование':'Восток'}",
            "field" => "{'Наименование':'Север'}",
            "computed-field" => "{'Марка':'Север'}",
            _ => "{}",
        };
        if (nameForm == "inherited-field")
        {
            var baseMaker = await m.Send(new CreateCommonDataEntryCommand("Базовая карточка", manufacturers.Id,
                J("{'Наименование':'Север'}"), CatalogScope.System, null));
            makerData = $$"""{'_baseRef':'{{baseMaker.Id}}'}""";
        }
        if (linkedName)
        {
            var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник марки", "AuditMakerSource",
                DocumentTypeKind.Document, null, J("{'fields':[]}")));
            var sourceDocument = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
            var fields = new Dictionary<string, object> { ["Марка0"] = makerName };
            for (var index = 1; index < RefReader.MaxReferenceDepth; index++)
                fields[$"Марка{index}"] = new Dictionary<string, object>
                {
                    ["$ref"] = "document", ["instanceId"] = sourceDocument.Id, ["fieldKey"] = $"Марка{index - 1}",
                };
            await m.Send(new UpdateRequisitesCommand(sourceDocument.Id, JsonSerializer.SerializeToDocument(fields)));
            makerData = $$"""
                {'Марка':{'$ref':'document','instanceId':'{{sourceDocument.Id}}','fieldKey':'Марка{{RefReader.MaxReferenceDepth - 1}}'} }
                """;
        }
        var maker = await m.Send(new CreateCommonDataEntryCommand(displayName, manufacturers.Id,
            J(makerData), CatalogScope.System, null, Aliases: [lookupName]));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{manufacturers.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var actTypeId = seed.ActTypeId;
        if (source == "untyped-csv")
            actTypeId = (await m.Send(new CreateDocumentTypeCommand("Акт с типом строк из источника", "AuditSourceRowType",
                DocumentTypeKind.Document, null, J("{'fields':[{'key':'Материалы','type':'array'}]}")))).Id;
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actTypeId));
        if (source is "typed-csv" or "untyped-csv")
            await BindAsync(scope, act.Id, "Материалы", $"A,M\nA17,{lookupName}\n", new()
            {
                ["Артикул"] = "A",
                ["Производитель"] = $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{manufacturers.Id}}"}""",
            }, source == "untyped-csv" ? seed.MaterialTypeId : null);
        else
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
                {'Материалы':[{'Артикул':'A17','Производитель':{'$ref':'catalog','entryId':'{{maker.Id}}'} }]}
                """)));
        var wrong = await AddCertAsync(scope, seed.CertTypeId, "A17 Восток изделие крепление муфта стальная кабельная");
        var right = await AddCertAsync(scope, seed.CertTypeId, "A17 Север изделие крепление муфта стальная кабельная");
        var key = $"a17 | {maker.Id}";
        var before = await BuildQualityAuditAsync(act.Id);
        var missing = Assert.Single(before.Checks);
        Assert.Equal(QualityLinkScanner.Code, missing.Code);
        Assert.Equal("Материалы[0].Качество", missing.Path);
        Assert.Contains(key, missing.Message);
        if (linkedName)
            Assert.Equal(makerName, Assert.IsType<JsonElement>(before.Context.Data["Материалы"])[0]
                .GetProperty("Производитель").GetProperty("Наименование").GetString());
        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        if (linkedName)
        {
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("a17 изделие | восток", null)], wrong.Id));
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("a17 изделие | север", null)], right.Id));
            Assert.Equal(key, row.Key);
            Assert.Equal(right.Id, Assert.Single(await ReadHistoryAsync(scope, seed.SetId, row.Key)).QualityDocumentId);
        }
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key, null)], wrong.Id));

        IReadOnlyList<string> expectedEvidence = nameForm == "no-name" ? ["A17"] : ["A17", makerName];
        Assert.Equal(expectedEvidence, row.IdValues);
        Assert.Equal($"A17 · {(nameForm == "no-name" ? maker.Id.ToString() : makerName)}", row.Label);
        var initial = await BuildQualityAuditAsync(act.Id);
        Assert.Equal(wrong.DisplayName, CertificateName(Assert.IsType<JsonElement>(initial.Context.Data["Материалы"])[0]));
        if (nameForm == "no-name") Assert.Empty(initial.Checks);
        else
        {
            var warning = Assert.Single(initial.Checks);
            Assert.Equal(QualityLinkScanner.ImplausibleCode, warning.Code);
            Assert.Equal("Материалы[0].Качество", warning.Path);
        }

        using (var update = fixture.Services.CreateScope())
            await M(update).Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key, null)], right.Id));
        var after = await BuildQualityAuditAsync(act.Id);
        Assert.Equal(right.DisplayName, CertificateName(Assert.IsType<JsonElement>(after.Context.Data["Материалы"])[0]));
        Assert.Empty(after.Checks);
    }

    private async Task<BuiltGenerationContext> BuildQualityAuditAsync(Guid documentId)
    {
        using var scope = fixture.Services.CreateScope();
        var services = scope.ServiceProvider;
        var view = DocumentView.From((await M(scope).Send(new GetDocumentInstanceQuery(documentId)))!);
        var schemas = await services.GetRequiredService<IGenerationContextBuilder>().LoadSchemasAsync(default);
        var entity = services.GetRequiredService<IEntityResolver>();
        var context = await entity.ResolveForQualityLinksAsync(view);
        var resolution = new List<ResolutionDiagnostic>();
        await services.GetRequiredService<IDataSetResolver>().InjectAsync(context, view, TestAccess.All, resolution);
        await entity.ApplyDefaultsAsync(context, view);
        await entity.ResolveEnumLabelsAsync(context, view);
        var unresolved = new Dictionary<string, object?>(context.Data, context.FieldKeyComparer);
        await entity.ResolveQualityInputRefsAsync(context, view.DocumentSetId, default);
        var quality = Assert.IsType<QualityLinkResolver>(services.GetRequiredService<IQualityLinkResolver>());
        await quality.InjectResolvedExactAsync(context, view, entity);
        var sources = new QualityAuditSources(unresolved, new Dictionary<string, object?>(context.Data,
            context.FieldKeyComparer), context.QualityReferenceKey);
        var ids = context.Data.Values.OfType<JsonElement>()
            .SelectMany(value => MaterialIdentity.ReferenceIdsIn(value, sources.ReferenceMarker)).Distinct().ToArray();
        var references = ids.Length == 0 ? null
            : await entity.ReadQualityReferencesAsync(view.DocumentSetId, ids, schemas.DocumentTypes, default);
        RefProvenance.RemoveQualityReferenceMarkers(context);
        await entity.ResolveComputedFieldsAsync(context, view, resolution);
        ResolutionScanner.ScanLeftoverRefs(context, resolution);
        Assert.DoesNotContain(resolution, row => row.Severity == DiagnosticSeverity.Error);

        var diagnostics = new List<ResolutionDiagnostic>();
        QualityLinkScanner.ScanResolved(context, view.DocumentTypeId, schemas, sources, references, diagnostics);
        return new BuiltGenerationContext(context, resolution, diagnostics);
    }
}
