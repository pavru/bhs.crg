using System.Text;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Templates;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Generation;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task LaterScalarCsvBindingUsesDeclaredMaterialTypeWhenReplacingEarlierSubtype()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, false)));
        var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип с единицей в ключе", "ScalarBaseSubtype",
            DocumentTypeKind.Composite, seed.MaterialTypeId, J($$"""
                {'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с одним материалом", "MixedBindingsAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта | ")], legacy.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new($"муфта | {unit.Id}")], exact.Id));

        const string csv = "A,U\nМуфта,Штука\n";
        var unitToken = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""";
        var columns = new Dictionary<string, string> { ["Артикул"] = "A", ["Единица"] = unitToken };
        await BindAsync(scope, act.Id, "Материал", csv, columns, subtype.Id);
        var before = await BuildPreparedAsync(scope, act.Id);
        Assert.Equal(subtype.Id, before.TabularBindingTypes["Материал"]);
        Assert.Equal("QA-EXACT", CertificateName((JsonElement)before.Data["Материал"]!));

        var inline = "@@inline:" + JsonSerializer.Serialize(new { typeId = seed.MaterialTypeId, fields = columns });
        await BindAsync(scope, act.Id, null, csv, new() { ["Материал"] = inline });
        var after = await BuildPreparedAsync(scope, act.Id);
        Assert.False(after.TabularBindingTypes.ContainsKey("Материал"));
        Assert.Equal("QA-LEGACY", CertificateName((JsonElement)after.Data["Материал"]!));
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task ScalarCsvCatalogReferenceUsesExactCertificateForWholeMaterial(bool declareType, bool nested)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var card = await AddCatalogRowAsync(scope, seed.MaterialTypeId, "Муфта", JsonDocument.Parse(MaterialRow(unit.Id)));
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"муфта | {unit.Id}")], exact.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта | ")], legacy.Id));

        var typeProperty = declareType ? $",'typeId':'{seed.MaterialTypeId}'" : "";
        var materialField = $"{{'key':'Материал','type':'complex'{typeProperty}}}";
        var mapping = $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{seed.MaterialTypeId}}"}""";
        var rootField = "Материал";
        var schema = J($$"""{'fields':[{{materialField}}]}""");
        if (nested)
        {
            rootField = "Обёртка";
            var wrapper = await m.Send(new CreateDocumentTypeCommand("Обёртка материала", "CsvMaterialWrapper",
                DocumentTypeKind.Composite, null, schema));
            schema = J($$"""{'fields':[{'key':'Обёртка','type':'complex','typeId':'{{wrapper.Id}}'}]}""");
            var fields = new Dictionary<string, string> { ["Материал"] = mapping };
            mapping = "@@inline:" + JsonSerializer.Serialize(new { typeId = wrapper.Id, fields });
        }
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со ссылкой на материал", "CsvCatalogMaterialAct",
            DocumentTypeKind.Document, null, schema));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, null, $"M\n{card.DisplayName}\n", new() { [rootField] = mapping });

        var material = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal($"муфта | {unit.Id}", material.Key);
        Assert.Equal("муфта | ", material.LegacyKey);
        Assert.Equal("Муфта · Штука", material.Label);
        Assert.Equal(seed.MaterialTypeId, material.MaterialTypeId);

        var ctx = await BuildPreparedAsync(scope, act.Id);
        var value = (JsonElement)ctx.Data[rootField]!;
        var row = nested ? value.GetProperty("Материал") : value;
        Assert.Equal("Муфта", row.GetProperty("Артикул").GetString());
        Assert.Equal("Штука", row.GetProperty("Единица").GetProperty("Наименование").GetString());
        Assert.True(row.TryGetProperty("Качество", out _), "Сертификат для раскрытой карточки отсутствует");
        Assert.Equal("QA-EXACT", CertificateName(row));
        Assert.DoesNotContain("$quality-entry-", row.GetRawText());
    }

    [Theory]
    [InlineData("Единица", false, false)]
    [InlineData("Единица", true, false)]
    [InlineData("Единица", false, true)]
    [InlineData("Единица", true, true)]
    [InlineData("_baseRef", false, true)]
    [InlineData("уровень.комплект", false, true)]
    public async Task GenerationRejectsMalformedCatalogCard(string path, bool fromCsv, bool inherited)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var damaged = await AddCatalogRowAsync(scope, units.Id, "Повреждённая единица", J("[]"));
        var card = damaged;
        if (inherited)
        {
            var parent = await AddCatalogRowAsync(scope, units.Id, "Промежуточная карточка",
                J($$"""{'_baseRef':'{{damaged.Id}}'}"""));
            card = await AddCatalogRowAsync(scope, units.Id, "Производная единица",
                J($$"""{'_baseRef':'{{parent.Id}}','Наименование':'Штука'}"""));
        }
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со ссылкой на единицу", "InvalidCatalogDataAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        await m.Send(new CreateTemplateCommand(actType.Id, "Акт", "= Проверка ссылки"));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        if (fromCsv)
            await BindAsync(scope, act.Id, null, $"U\n{card.DisplayName}\n", new()
            {
                ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
            });
        else if (path == "_baseRef")
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""{'_baseRef':'{{card.Id}}'}""")));
        else if (path == "уровень.комплект")
        {
            var profile = await m.Send(new CreateDocumentTypeCommand("Профиль комплекта", "InvalidCatalogProfile",
                DocumentTypeKind.Composite, null, J("{'tags':['profile.set'],'fields':[]}")));
            await m.Send(new CreateCommonDataEntryCommand("Профиль", profile.Id,
                J($$"""{'_baseRef':'{{card.Id}}'}"""), CatalogScope.Set, seed.SetId));
        }
        else
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
                {'Единица':{'$ref':'catalog','entryId':'{{card.Id}}'} }
                """)));

        var failure = await Assert.ThrowsAsync<ResolutionValidationException>(() =>
            m.Send(new GenerateDocumentCommand(act.Id, OutputFormat.Pdf, TestAccess.All)).AsTask());
        var error = Assert.Single(failure.Diagnostics, item => item.Severity == DiagnosticSeverity.Error);
        Assert.Equal(RefUnresolved.InvalidSourceData, error.Code);
        Assert.Equal(path, error.Path);
        Assert.Contains($"В записи каталога (id {damaged.Id})", error.Message);
        Assert.Equal(path == "Единица" ? new ResolutionDiagnosticField(path, fromCsv, fromCsv ? null : path) : null, error.Field);
    }

    [Fact]
    public async Task ExactMatchIgnoresReferencesInUnusedAndManuallyOverriddenCertificates()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        // Старая карточка с массивом вместо объекта ломает раскрытие ссылки на неё.
        var card = await m.Send(new CreateCommonDataEntryCommand("Старая запись", units.Id,
            J("[]"), CatalogScope.System, null, CreateAnyway: true));
        var unused = await m.Send(new CreateQualityDocumentCommand(seed.CertTypeId, "QA-UNUSED",
            J($$"""{'Единица':{'$ref':'catalog','entryId':'{{card.Id}}'} }"""),
            CatalogScope.System, null, QualityDocSource.Manual, null, null, null));
        var selected = await AddCertAsync(scope, seed.CertTypeId, "QA-SELECTED");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("кабель"), new("коробка")], unused.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта")], selected.Id));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, J("""
            {'Материалы':[{'Артикул':'Муфта'},{'Артикул':'Коробка','Качество':{'displayName':'QA-MANUAL'}}]}
            """)));

        var ctx = await BuildPreparedAsync(scope, act.Id);
        var rows = (JsonElement)ctx.Data["Материалы"]!;
        Assert.Equal(new[] { "QA-SELECTED", "QA-MANUAL" }, rows.EnumerateArray().Select(CertificateName));
    }

    [Theory]
    [InlineData(RefReader.MaxReferenceDepth, true)]
    [InlineData(2 * RefReader.MaxReferenceDepth, false)]
    public async Task CsvDocumentByIdResolvesMaterialBeforeSelectingCertificate(int hops, bool unitResolves)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var unitRef = $$"""{"$ref":"catalog","entryId":"{{unit.Id}}"}""";
        var certType = await m.Send(new CreateDocumentTypeCommand("Сертификат со ссылкой", "ReferenceQualityDoc",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'ЕдиницаСертификата','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        var exact = await m.Send(new CreateQualityDocumentCommand(certType.Id, "QA-EXACT",
            JsonDocument.Parse($$"""{"ЕдиницаСертификата":{{unitRef}}}"""), CatalogScope.System, null,
            QualityDocSource.Manual, null, null, null));
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"муфта | {unit.Id}")], exact.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта | ")], legacy.Id));

        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник единицы", "CsvUnitReferenceSource",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        for (var i = 0; i < hops; i++)
        {
            var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
            await m.Send(new UpdateRequisitesCommand(source.Id, JsonDocument.Parse($$"""{"Единица":{{unitRef}}}""")));
            unitRef = $$"""{"$ref":"document","instanceId":"{{source.Id}}","fieldKey":"Единица"}""";
        }
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, JsonDocument.Parse($$"""
            {"Материалы":[{"Артикул":"Муфта","Единица":{{unitRef}} }]}
            """)));
        var registryType = await m.Send(new CreateDocumentTypeCommand("Реестр актов", "QualityRegistry",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Акты','type':'doc-array','typeId':'{{seed.ActTypeId}}'}]}
                """)));
        var registry = await m.Send(new AddDocumentToSetCommand(seed.SetId, registryType.Id));
        await BindAsync(scope, registry.Id, "Акты", $"Ид\n{act.Id}\n", new(), seed.ActTypeId, byIdColumn: "Ид");

        var ctx = await BuildPreparedAsync(scope, registry.Id);
        var resolvedAct = Assert.Single(((JsonElement)ctx.Data["Акты"]!).EnumerateArray());
        var row = Assert.Single(resolvedAct.GetProperty("Материалы").EnumerateArray());
        var diagnostics = new List<ResolutionDiagnostic>();
        ResolutionScanner.ScanLeftoverRefs(ctx, diagnostics);
        if (unitResolves)
        {
            Assert.Empty(diagnostics);
            Assert.Equal("Штука", row.GetProperty("Единица").GetProperty("Наименование").GetString());
            Assert.Equal("QA-EXACT", CertificateName(row));
            Assert.Equal("Штука", row.GetProperty("Качество").GetProperty("ЕдиницаСертификата")
                .GetProperty("Наименование").GetString());
        }
        else
        {
            var error = Assert.Single(diagnostics);
            Assert.Equal(DiagnosticSeverity.Error, error.Severity);
            Assert.Equal("ref-depth-limit", error.Code);
            Assert.Equal("Акты[0].Материалы[0].Единица", error.Path);
        }
        Assert.DoesNotContain("$quality-entry-", resolvedAct.GetRawText());
    }

    [Theory]
    [InlineData(null, DiagnosticSeverity.Error, "leftover-ref", "некорректный идентификатор")]
    [InlineData("[]", DiagnosticSeverity.Error, "invalid-source-data", "некорректный формат реквизитов")]
    [InlineData("{}", DiagnosticSeverity.Warning, "source-field-empty", "пока не заполнено")]
    public async Task BuildAsyncDistinguishesInvalidDocumentReferenceFromEmptySourceField(
        string? sourceData, DiagnosticSeverity severity, string code, string message)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var type = await m.Send(new CreateDocumentTypeCommand("Акт со ссылкой", "RequiredDocumentReferenceAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Документ','type':'doc-ref','typeId':'{{seed.ActTypeId}}','required':true}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, type.Id));
        var requisites = J("{'Документ':{'$ref':'instance','instanceId':123}}");
        if (sourceData is not null)
        {
            var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, type.Id));
            await m.Send(new UpdateRequisitesCommand(source.Id, J(sourceData)));
            requisites = J($$"""
                {'Документ':{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'Документ'} }
                """);
        }
        await m.Send(new UpdateRequisitesCommand(act.Id, requisites));
        var instance = (await m.Send(new GetDocumentInstanceQuery(act.Id)))!;
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var built = await builder.BuildAsync(DocumentView.From(instance), TestAccess.All,
            await builder.LoadSchemasAsync(default), default);

        var diagnostic = Assert.Single(built.All);
        Assert.Equal(severity, diagnostic.Severity);
        Assert.Equal(code, diagnostic.Code);
        Assert.Equal("Документ", diagnostic.Path);
        Assert.Contains(message, diagnostic.Message);
    }

    [Theory]
    [InlineData("Источники", "источники", true)]
    [InlineData("K", "K", false)]
    public async Task BuildAsyncUsesServerFieldMatchingForInvalidSourceDiagnostics(string key, string pluginKey, bool fromPlugin)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var receiverType = await m.Send(new CreateDocumentTypeCommand("Реестр источников", "PluginReferenceRegistry",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'{{key}}','type':'doc-array','typeId':'{{seed.ActTypeId}}'}]}
                """)));
        var broken = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var healthy = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var registry = await m.Send(new AddDocumentToSetCommand(seed.SetId, receiverType.Id));
        await m.Send(new UpdateRequisitesCommand(broken.Id, J("[]")));
        await m.Send(new UpdateRequisitesCommand(healthy.Id, J("{'Материалы':[]}")));
        var brokenRef = $"{{'$ref':'document','instanceId':'{broken.Id}','fieldKey':'Материалы'}}";
        var healthyRef = $"{{'$ref':'document','instanceId':'{healthy.Id}','fieldKey':'Материалы'}}";
        await m.Send(new UpdateRequisitesCommand(registry.Id, J($"{{'{key}':[{brokenRef},{(fromPlugin ? brokenRef : healthyRef)}]}}")));
        var pluginValue = fromPlugin ? $"[{brokenRef},{healthyRef}]" : "null";
        await m.Send(new UpdatePluginDataCommand(registry.Id, J($"{{'{pluginKey}':{pluginValue}}}")));

        var instance = (await m.Send(new GetDocumentInstanceQuery(registry.Id)))!;
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var built = await builder.BuildAsync(DocumentView.From(instance), TestAccess.All,
            await builder.LoadSchemasAsync(default), default);

        var diagnostic = Assert.Single(built.All);
        Assert.Equal(DiagnosticSeverity.Error, diagnostic.Severity);
        Assert.Equal("invalid-source-data", diagnostic.Code);
        Assert.Equal($"{key}[0]", diagnostic.Path);
        Assert.Equal(new ResolutionDiagnosticField(key, fromPlugin, fromPlugin ? null : $"{key}[0]"), diagnostic.Field);
    }

    [Theory]
    [InlineData(true, "k[0]", "K[0]")]
    [InlineData(false, "K[0]", "k[0]")]
    public async Task InvalidSourceDiagnosticNamesTheRequisiteThatSuppliesTheValue(
        bool inherited, string contextPath, string requisitePath)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var receiverType = await m.Send(new CreateDocumentTypeCommand("Реестр источников", "AliasedReferenceRegistry",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'K','type':'doc-array','typeId':'{{seed.ActTypeId}}'}]}
                """)));
        var broken = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var healthy = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(broken.Id, J("[]")));
        await m.Send(new UpdateRequisitesCommand(healthy.Id, J("{'Материалы':[]}")));
        var brokenRef = $"{{'$ref':'document','instanceId':'{broken.Id}','fieldKey':'Материалы'}}";
        var healthyRef = $"{{'$ref':'document','instanceId':'{healthy.Id}','fieldKey':'Материалы'}}";
        var registry = await m.Send(new AddDocumentToSetCommand(seed.SetId, receiverType.Id));
        if (inherited)
        {
            var parent = await m.Send(new AddDocumentToSetCommand(seed.SetId, receiverType.Id));
            await m.Send(new UpdateRequisitesCommand(parent.Id, J($"{{'k':[{healthyRef}]}}")));
            await m.Send(new UpdateRequisitesCommand(registry.Id, J($"{{'_baseRef':{{'kind':'instance','id':'{parent.Id}'}},'K':[{brokenRef}]}}")));
        }
        else
        {
            await m.Send(new UpdateRequisitesCommand(registry.Id, J($"{{'K':[{healthyRef}],'k':[{brokenRef}]}}")));
        }

        var instance = (await m.Send(new GetDocumentInstanceQuery(registry.Id)))!;
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var built = await builder.BuildAsync(DocumentView.From(instance), TestAccess.All,
            await builder.LoadSchemasAsync(default), default);

        var diagnostic = Assert.Single(built.Resolution, item => item.Code == "invalid-source-data");
        Assert.Equal(contextPath, diagnostic.Path);
        Assert.Equal(new ResolutionDiagnosticField("K", false, requisitePath), diagnostic.Field);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task InvalidSourceDiagnosticFollowsCsvReplacementAndRemoval(bool deleteFile)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var broken = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(broken.Id, J("[]")));
        var csvAct = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(csvAct.Id, J($$"""
            {'Материалы':[{'Артикул':'Муфта','Качество':{'$ref':'document','instanceId':'{{broken.Id}}','fieldKey':'Материалы'} }]}
            """)));
        var registryType = await m.Send(new CreateDocumentTypeCommand("Реестр источников", "CsvDiagnosticRegistry",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Акты','type':'doc-array','typeId':'{{seed.ActTypeId}}'}]}
                """)));
        var registry = await m.Send(new AddDocumentToSetCommand(seed.SetId, registryType.Id));
        await m.Send(new UpdateRequisitesCommand(registry.Id, J("{'Акты':[]}")));
        var healthyAct = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, registry.Id, "Акты", $"Ид\n{healthyAct.Id}\n", new(), seed.ActTypeId, byIdColumn: "Ид");
        var view = DocumentView.From((await m.Send(new GetDocumentInstanceQuery(registry.Id)))!);
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var schemas = await builder.LoadSchemasAsync(default);
        var data = scope.ServiceProvider.GetRequiredService<IDataSetService>();
        var binding = Assert.Single(await data.ListBindingsAsync(registry.Id, default));
        var fileId = Assert.IsType<BindingFileDto>(binding.Source?.File).Id;

        var initial = await builder.BuildAsync(view, TestAccess.All, schemas, default);
        Assert.DoesNotContain(initial.All, item => item.Code == "invalid-source-data");
        var newCsv = Encoding.UTF8.GetBytes($"Ид\n{csvAct.Id}\n");
        Assert.NotNull(await data.ReplaceFileAsync(fileId, new(newCsv, "replacement.csv", "text/csv", null), default));
        Assert.Equal(binding.Id, Assert.Single(await data.ListBindingsAsync(registry.Id, default)).Id);

        var bound = await builder.BuildAsync(view, TestAccess.All, schemas, default);
        var diagnostic = Assert.Single(bound.Resolution, item => item.Code == "invalid-source-data");
        Assert.Equal("Акты[0].Материалы[0].Качество", diagnostic.Path);
        Assert.Equal(new ResolutionDiagnosticField("Акты", true), diagnostic.Field);

        var removed = deleteFile
            ? await data.DeleteFileAsync(fileId, default)
            : await data.DeleteBindingAsync(binding.Id, default);
        Assert.True(removed);
        var detached = await builder.BuildAsync(view, TestAccess.All, schemas, default);
        Assert.DoesNotContain(detached.All, item => item.Code == "invalid-source-data");
    }

    [Fact]
    public async Task PreparedReferenceKeysKeepBothCertificatesInPdf()
    {
        TypstRequired.Ensure();
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var firstUnit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var secondUnit = await AddCatalogRowAsync(scope, units.Id, "Упаковка", J("{'Наименование':'Упаковка'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип материала", "QualityPdfSubtype",
            DocumentTypeKind.Composite, seed.MaterialTypeId, J("{'fields':[]}")));
        var stored = await AddCatalogRowAsync(scope, subtype.Id, "Муфта", JsonDocument.Parse(MaterialRow(secondUnit.Id)));
        var first = await AddCertAsync(scope, seed.CertTypeId, "QA-FIRST");
        var second = await AddCertAsync(scope, seed.CertTypeId, "QA-SECOND");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new($"муфта | {firstUnit.Id}")], first.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"муфта | {secondUnit.Id}")], second.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта | ")], legacy.Id));

        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник единицы", "QualityPdfSource",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        await m.Send(new UpdateRequisitesCommand(source.Id, J($$"""
            {'Единица':{'$ref':'catalog','entryId':'{{firstUnit.Id}}'} }
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, JsonDocument.Parse($$"""
            {"Материалы":[
                {"Артикул":"Муфта","Единица":{"$ref":"document","instanceId":"{{source.Id}}","fieldKey":"Единица"} },
                {"$ref":"catalog","entryId":"{{stored.Id}}"}],
              "Идентификаторы":{"_entryId":"внешняя запись","_instanceId":"внешний экземпляр"} }
            """)));

        var ctx = await BuildPreparedAsync(scope, act.Id);
        var rows = (JsonElement)ctx.Data["Материалы"]!;
        Assert.Equal(subtype.Id, rows[1].GetProperty(TypeStamper.TypeIdKey).GetGuid());
        Assert.Equal(new[] { "QA-FIRST", "QA-SECOND" }, rows.EnumerateArray().Select(CertificateName));
        var identifiers = (JsonElement)ctx.Data["Идентификаторы"]!;
        Assert.Equal("внешняя запись", identifiers.GetProperty(RefProvenance.EntryIdKey).GetString());
        Assert.Equal("внешний экземпляр", identifiers.GetProperty(RefProvenance.InstanceIdKey).GetString());
        Assert.DoesNotContain("$quality-entry-", JsonSerializer.Serialize(ctx.Data));

        var generator = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorFactory>().Create(OutputFormat.Pdf);
        var bytes = await generator.GenerateAsync(new("""
            #let rows = json("data.json").at("Материалы")
            #rows.at(0).at("Качество").at("displayName") / #rows.at(1).at("Качество").at("displayName")
            """, OutputFormat.Pdf, ctx));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
        var printed = pdf.GetPage(1).Text;
        Assert.Contains("QA-FIRST", printed);
        Assert.Contains("QA-SECOND", printed);

        var instance = (await m.Send(new GetDocumentInstanceQuery(act.Id)))!;
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var built = await builder.BuildAsync(DocumentView.From(instance), TestAccess.All,
            await builder.LoadSchemasAsync(default), default);
        var ordinaryRows = (JsonElement)built.Context.Data["Материалы"]!;
        Assert.Equal(new[] { "QA-LEGACY", "QA-LEGACY" }, ordinaryRows.EnumerateArray().Select(CertificateName));
    }

    private static async Task<GenerationContext> BuildPreparedAsync(IServiceScope scope, Guid id, IDataSetResolver? dataSets = null)
    {
        var view = DocumentView.From((await M(scope).Send(new GetDocumentInstanceQuery(id)))!);
        var entity = scope.ServiceProvider.GetRequiredService<IEntityResolver>();
        var ctx = await entity.ResolveForQualityLinksAsync(view);
        await (dataSets ?? scope.ServiceProvider.GetRequiredService<IDataSetResolver>()).InjectAsync(ctx, view, TestAccess.All);
        await entity.ApplyDefaultsAsync(ctx, view);
        await entity.ResolveEnumLabelsAsync(ctx, view);
        var quality = Assert.IsType<QualityLinkResolver>(scope.ServiceProvider.GetRequiredService<IQualityLinkResolver>());
        await quality.ResolveAndInjectExactAsync(ctx, view, entity);
        return ctx;
    }

    private static Task<DocumentType> DefineUnitsAsync(IServiceScope scope) => M(scope).Send(new CreateDocumentTypeCommand(
        "Единицы для проверки сертификатов", "QualityFixtureUnits", DocumentTypeKind.Composite, null,
        J("{'fields':[{'key':'Наименование','type':'string','tags':['identity']}]}"))).AsTask();

    private static async Task<DomainObject> AddCatalogRowAsync(IServiceScope scope, Guid type, string? name, JsonDocument data)
    {
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var record = DomainObject.Create(type, name, data, CatalogScope.System, null);
        await records.AddAsync(record);
        await records.SaveChangesAsync();
        return record;
    }

    private static JsonDocument MaterialSchema(Guid units, bool unitInKey) => J($$"""
        {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
          {'key':'Единица','type':'complex','typeId':'{{units}}','tags':{{(unitInKey ? "['identity:2']" : "[]")}} },
          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
        """);

    private static string MaterialRow(Guid unit) => $$"""
        {"Артикул":"Муфта","Единица":{"$ref":"catalog","entryId":"{{unit}}"} }
        """;

    private static string? CertificateName(JsonElement row) =>
        row.GetProperty("Качество").GetProperty(QualityDocShape.DisplayNameKey).GetString();

    private static async Task BindAsync(IServiceScope scope, Guid owner, string? target, string csv,
        Dictionary<string, string> mapping, Guid? materializedType = null, string? byIdColumn = null,
        MaterializeDiscriminatorConfig? discriminator = null)
    {
        var data = scope.ServiceProvider.GetRequiredService<IDataSetService>();
        var title = target ?? "Скалярные поля";
        var upload = await data.UploadFileAsync(new UploadFileInput(Encoding.UTF8.GetBytes(csv),
            title + ".csv", "text/csv", "Материалы", "System", null), default);
        var detected = Assert.Single(await data.DetectSourceCandidatesAsync(upload.Id, TestAccess.All, default));
        var source = await data.CreateSourceAsync(upload.Id, new CreateSourceInput(title, detected.SheetOrPath, null), TestAccess.All, default);
        if (materializedType is { } type)
            await data.SetMaterializationAsync(source.Id, type, mapping, discriminator, byIdColumn, default);
        await data.CreateBindingAsync(new CreateBindingInput(owner, source.Id, target, materializedType is null ? mapping : null), default);
    }
}
