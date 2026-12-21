using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

// AsTask: callbacks и проверки исключений требуют Task; ValueTask потребляется один раз.

/// <summary>
/// Единая форма документа качества в контексте генерации (issue #736).
///
/// <para>Он попадает туда двумя путями — развёрнутой instance-ссылкой (#733) и связью
/// материал→документ (#624), — и формы разошлись: ссылка давала реквизиты плюс наименование, штамп
/// типа и скан, а связь — голые реквизиты. Шаблон, написанный на одну форму, молча давал пустоту на
/// другой, и узнать об этом автору было неоткуда: «сертификат» на месте, а <c>.Скан</c> существует
/// только у одного пути. Печать сертификата приложением к акту идёт как раз через связь материала —
/// то есть недостающим оказывался самый нужный ключ.</para>
/// </summary>
[Collection("Integration")]
public partial class QualityDocContextShapeTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    public async Task InitializeAsync() => await fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private static IMediator M(IServiceScope s) => s.ServiceProvider.GetRequiredService<IMediator>();
    private static JsonDocument J(string singleQuoted) => JsonDocument.Parse(singleQuoted.Replace('\'', '"'));

    private sealed record Seed(Guid SetId, Guid CertTypeId, Guid MaterialTypeId, Guid ActTypeId);

    /// <summary>
    /// Тип материала с полем идентичности и полем документа качества (тэги — как в рабочей
    /// настройке), акт со списком материалов и тип сертификата.
    /// </summary>
    private async Task<Seed> SeedAsync(IServiceScope scope, string? materialSchema = null)
    {
        var m = M(scope);
        var certType = await m.Send(new CreateDocumentTypeCommand("Сертификат", $"CERT{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'НомерДок','type':'string'}]}")));

        var materialType = await m.Send(new CreateDocumentTypeCommand("Материал", $"MAT{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J(materialSchema ?? """
              {'fields':[
                {'key':'Артикул','type':'string','tags':['identity']},
                {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}
              ]}
              """)));

        var actType = await m.Send(new CreateDocumentTypeCommand("Акт", $"ACT{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Document, null,
            J($"{{'fields':[{{'key':'Материалы','type':'array','typeId':'{materialType.Id}'}},"
              + "{'key':'Сертификат','type':'doc-ref'}]}")));

        var construction = await m.Send(new CreateConstructionCommand("Объект", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "ЭОМ"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        return new Seed(set.Id, certType.Id, materialType.Id, actType.Id);
    }

    private static Task<QualityDocument> AddCertAsync(IServiceScope scope, Guid typeId, string name) =>
        M(scope).Send(new CreateQualityDocumentCommand(typeId, name, J("{'НомерДок':'ЕАЭС RU С-CN.1'}"),
            CatalogScope.System, null, QualityDocSource.Manual,
            "quality/scan.pdf", "скан.pdf", "application/pdf")).AsTask();

    /// <summary>Полный проход резолва — тот же порядок, что у генерации PDF.</summary>
    private static async Task<GenerationContext> ResolveAsync(IServiceScope scope, Guid instanceId)
    {
        var inst = await M(scope).Send(new GetDocumentInstanceQuery(instanceId));
        var view = DocumentView.From(inst!);
        var entity = scope.ServiceProvider.GetRequiredService<IEntityResolver>();
        var ctx = await entity.ResolveAsync(view);
        await scope.ServiceProvider.GetRequiredService<IQualityLinkResolver>().InjectAsync(ctx, view);
        await entity.ResolveContextRefsAsync(ctx, view.DocumentSetId);
        return ctx;
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, false, false)]
    [InlineData(false, false, true)]
    [InlineData(false, true, true)]
    public async Task HistorySuggestion_SeparatesConfirmedSuppliersAfterRestoringUuid(
        bool sameSupplier, bool sameMakerSpelling, bool secondAliasResolvesToUnit)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await CreateDirectoryAsync("Производители");
        var suppliers = await CreateDirectoryAsync("Поставщики");
        var oldMaker = Guid.NewGuid();
        var oldSupplier = Guid.NewGuid();
        var article = Guid.NewGuid().ToString();
        var seed = await SeedAsync(scope, CompoundMaterialSchema(makers, suppliers));
        var first = await ReadRowAsync("Кабель синий", oldMaker.ToString(sameMakerSpelling ? "D" : "N"), oldSupplier.ToString("D"));
        var second = await ReadRowAsync("Гибкий провод", oldMaker.ToString("D"), oldSupplier.ToString("N"));
        var current = await ReadRowAsync("Кабель синий гибкий медный", oldMaker.ToString("D"), oldSupplier.ToString("B"), article);
        Assert.Contains(oldSupplier.ToString("B"), current.Key);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(first.Key, first.Label, first.MaterialTypeId), new(second.Key, second.Label, second.MaterialTypeId)], certificate.Id));
        Assert.Equal(0.75, Assert.Single(await SuggestAsync(current)).Score);

        await m.Send(new CreateCommonDataEntryCommand("Завод", makers, J("{}"), CatalogScope.System, null,
            Aliases: [oldMaker.ToString("D")]));
        string[] supplierAliases = sameSupplier ? [oldSupplier.ToString("D"), oldSupplier.ToString("N")] : [oldSupplier.ToString("D")];
        var primary = await m.Send(new CreateCommonDataEntryCommand("Первый поставщик", suppliers, J("{}"),
            CatalogScope.System, null, Aliases: supplierAliases));
        Assert.Equal(0.75, Assert.Single(await SuggestAsync(current)).Score);

        if (!sameSupplier)
        {
            var secondType = suppliers;
            if (secondAliasResolvesToUnit)
            {
                var units = await m.Send(new CreateDocumentTypeCommand("Справочник единиц поставщика", $"HC{Guid.NewGuid():N}"[..12],
                    DocumentTypeKind.Composite, suppliers, J("{'fields':[]}")));
                secondType = units.Id;
            }
            await m.Send(new CreateCommonDataEntryCommand("Другая карточка", secondType, J("{}"),
                CatalogScope.System, null, Aliases: [oldSupplier.ToString("N")]));
            Assert.Empty(await SuggestAsync(current));
        }

        var explicitSupplier = await ReadRowAsync("Кабель синий медный", oldMaker.ToString("D"), primary.Id.ToString(), article);
        var specific = Assert.Single(await SuggestAsync(explicitSupplier));
        Assert.Equal(certificate.Id, specific.QualityDocumentId);
        Assert.Equal(0.67, specific.Score);

        if (!sameSupplier)
        {
            var unknown = await ReadRowAsync("Медный экран", oldMaker.ToString("D"), oldSupplier.ToString("B"));
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new(unknown.Key, unknown.Label, unknown.MaterialTypeId)], certificate.Id));
            Assert.Equal(0.75, Assert.Single(await SuggestAsync(current)).Score);
        }

        async Task<Guid> CreateDirectoryAsync(string name) => (await m.Send(new CreateDocumentTypeCommand(
            name, $"HC{Guid.NewGuid():N}"[..12], DocumentTypeKind.Composite, null, J("{'fields':[]}")))).Id;

        async Task<QualityMaterialRow> ReadRowAsync(string label, string maker, string supplier, string requestedArticle = "")
        {
            var doc = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            await BindAsync(scope, doc.Id, "Материалы", $"N,M,S,A\n{label},{maker},{supplier},{requestedArticle}\n", new()
            {
                ["Наименование"] = "N", ["Производитель"] = "M", ["Поставщик"] = "S", ["Артикул"] = "A",
            });
            return Assert.Single(await ReadQualityMaterialsAsync(scope, doc.Id));
        }

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync(QualityMaterialRow row) => m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(row.Key, row.Label) { MaterialTypeId = row.MaterialTypeId }])).AsTask();
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HistorySuggestion_SeparatesConfirmedArticlesInNumberAndBatch(bool sameArticleField)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await m.Send(new CreateDocumentTypeCommand("Производители", $"HC{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var maker = await m.Send(new CreateCommonDataEntryCommand("Завод", makers.Id, J("{}"), CatalogScope.System, null));
        var seed = await SeedAsync(scope, Schema(articleOnNumber: true));
        var secondAct = seed.ActTypeId;
        if (!sameArticleField)
        {
            var material = await m.Send(new CreateDocumentTypeCommand("Кабель с артикулом партии", $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Composite, null, J(Schema(articleOnNumber: false))));
            var act = await m.Send(new CreateDocumentTypeCommand("Акт с артикулом партии", $"HC{Guid.NewGuid():N}"[..12],
                DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Материалы','type':'array','typeId':'{{material.Id}}'}]}""")));
            secondAct = act.Id;
        }
        var number = Guid.NewGuid().ToString();
        var batch = Guid.NewGuid().ToString();
        var first = await ReadRowAsync(seed.ActTypeId, "Кабель синий", number, batch);
        var second = await ReadRowAsync(secondAct, "Гибкий провод", number, batch);
        var current = await ReadRowAsync(seed.ActTypeId, "Кабель синий гибкий медный", "", "");
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(first.Key, first.Label, first.MaterialTypeId), new(second.Key, second.Label, second.MaterialTypeId)], certificate.Id));

        var matches = await m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }]));
        if (sameArticleField)
        {
            var match = Assert.Single(matches);
            Assert.Equal(certificate.Id, match.QualityDocumentId);
            Assert.Equal(0.75, match.Score);
        }
        else Assert.Empty(matches);

        string Schema(bool articleOnNumber) => $$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Производитель','type':'complex','typeId':'{{makers.Id}}','tags':['identity:2']},
              {'key':'Номер','type':'string','tags':['identity:3'{{(articleOnNumber ? ",'nomenclature.article'" : "")}}]},
              {'key':'Партия','type':'string','tags':['identity:4'{{(articleOnNumber ? "" : ",'nomenclature.article'")}}]},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;

        async Task<QualityMaterialRow> ReadRowAsync(Guid actType, string label, string savedNumber, string savedBatch)
        {
            var doc = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType));
            await BindAsync(scope, doc.Id, "Материалы", $"N,M,R,B\n{label},{maker.Id},{savedNumber},{savedBatch}\n", new()
            {
                ["Наименование"] = "N", ["Производитель"] = "M", ["Номер"] = "R", ["Партия"] = "B",
            });
            return Assert.Single(await ReadQualityMaterialsAsync(scope, doc.Id));
        }
    }

    [Theory]
    [InlineData(false, false, false)]
    [InlineData(true, false, false)]
    [InlineData(false, true, false)]
    [InlineData(true, true, false)]
    [InlineData(false, true, true)]
    [InlineData(true, true, true)]
    public async Task HistorySuggestion_CombinesReplayedFieldsWithoutDirectMatch(bool supplierFirst, bool articleInProbe,
        bool differentHistoryNumber)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var makers = await CreateDirectoryAsync("Производители");
        var suppliers = await CreateDirectoryAsync("Поставщики");
        var oldMaker = Guid.NewGuid();
        var oldSupplier = Guid.NewGuid();
        var seed = await SeedAsync(scope, CompoundMaterialSchema(makers, suppliers));
        var first = await ReadRowAsync("Кабель синий", oldMaker.ToString("N"), oldSupplier.ToString("D"),
            number: differentHistoryNumber ? Guid.NewGuid().ToString() : "");
        var second = await ReadRowAsync("Гибкий провод", oldMaker.ToString("D"), oldSupplier.ToString("N"));
        var article = articleInProbe ? Guid.NewGuid().ToString() : "";
        var current = await ReadRowAsync("Кабель синий гибкий медный", oldMaker.ToString("D"), oldSupplier.ToString("D"), article);
        if (articleInProbe)
        {
            Assert.Contains(article, current.Key);
            Assert.DoesNotContain(article, first.Key);
            Assert.DoesNotContain(article, second.Key);
        }
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "Паспорт кабеля");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new(first.Key, first.Label, first.MaterialTypeId), new(second.Key, second.Label, second.MaterialTypeId)], certificate.Id));

        await AssertCoverageAsync();
        await AddAliasAsync(supplierFirst);
        await AssertCoverageAsync();
        await AddAliasAsync(!supplierFirst);
        await AssertCoverageAsync();

        await m.Send(new CreateCommonDataEntryCommand("Другой завод", makers, J("{}"),
            CatalogScope.System, null, Aliases: [oldMaker.ToString("N")]));
        Assert.Empty(await SuggestAsync());

        async Task<Guid> CreateDirectoryAsync(string name) => (await m.Send(new CreateDocumentTypeCommand(
            name, $"HC{Guid.NewGuid():N}"[..12], DocumentTypeKind.Composite, null, J("{'fields':[]}")))).Id;

        async Task AddAliasAsync(bool supplier)
        {
            await m.Send(new CreateCommonDataEntryCommand(supplier ? "Поставка" : "Завод", supplier ? suppliers : makers,
                J("{}"), CatalogScope.System, null, Aliases: [(supplier ? oldSupplier : oldMaker).ToString("D")]));
        }

        async Task<QualityMaterialRow> ReadRowAsync(string label, string maker, string supplier, string article = "", string number = "")
        {
            var doc = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            await BindAsync(scope, doc.Id, "Материалы", $"N,M,S,A,R\n{label},{maker},{supplier},{article},{number}\n", new()
            {
                ["Наименование"] = "N", ["Производитель"] = "M", ["Поставщик"] = "S",
                ["Артикул"] = "A", ["Номер"] = "R",
            });
            return Assert.Single(await ReadQualityMaterialsAsync(scope, doc.Id));
        }

        async Task AssertCoverageAsync()
        {
            var matches = await SuggestAsync();
            if (differentHistoryNumber)
            {
                Assert.Empty(matches);
                return;
            }
            var match = Assert.Single(matches);
            Assert.Equal(certificate.Id, match.QualityDocumentId);
            Assert.Equal(0.75, match.Score);
        }

        Task<IReadOnlyList<LinkSuggestion>> SuggestAsync() => m.Send(new SuggestLinksFromHistoryQuery(seed.SetId,
            [new(current.Key, current.Label) { MaterialTypeId = current.MaterialTypeId }])).AsTask();
    }

    /// <summary>
    /// Сертификат, пришедший ЧЕРЕЗ СВЯЗЬ МАТЕРИАЛА, несёт наименование, штамп типа и скан — ровно
    /// как пришедший ссылкой. Раньше здесь были голые реквизиты, и «.Скан» в шаблоне давал пустоту.
    /// </summary>
    [Fact]
    public async Task SuggestedMaterialLink_YieldsEnrichedShape()
    {
        using var scope = fixture.Services.CreateScope();
        var seed = await SeedAsync(scope, """
            {'fields':[
              {'key':'Артикул','type':'string','tags':['identity:2']},
              {'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}
            ]}
            """);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "EKF — автоматы");
        await M(scope).Send(new SetMaterialLinksCommand(
            CatalogScope.Set, seed.SetId, [new MaterialLinkInput("Кабель | ВВГ-3х2.5", "Кабель")], cert.Id));

        using var client = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
        using var suggestion = await client.PostAsJsonAsync("/api/quality-docs/suggest", new
        {
            seed.SetId,
            Materials = new[] { new { Key = " | ВВГ-3х2.5", Name = "Кабель" } },
        });
        suggestion.EnsureSuccessStatusCode();
        var proposed = Assert.Single((await suggestion.Content.ReadFromJsonAsync<LinkSuggestion[]>())!);
        Assert.Equal(" | ввг-3х2.5", proposed.MaterialKey);
        Assert.Equal(cert.Id, proposed.QualityDocumentId);

        using var saved = await client.PostAsJsonAsync("/api/quality-docs/links", new
        {
            Scope = "Set",
            ScopeId = seed.SetId,
            Materials = new[] { new MaterialLinkInput(proposed.MaterialKey, proposed.MaterialName) },
            proposed.QualityDocumentId,
        });
        saved.EnsureSuccessStatusCode();
        Assert.Equal(1, (await saved.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("linked").GetInt32());

        var act = await M(scope).Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await M(scope).Send(new UpdateRequisitesCommand(act.Id,
            J("{'Материалы':[{'Артикул':'ВВГ-3х2.5'}]}")));

        var inst = await M(scope).Send(new GetDocumentInstanceQuery(act.Id));
        var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        var schemas = await builder.LoadSchemasAsync(CancellationToken.None);
        var built = await builder.BuildAsync(DocumentView.From(inst!), DataAccess.OfSystem("Проверка генерации"),
            schemas, CancellationToken.None);
        var ctx = built.Context;
        var material = ((JsonElement)ctx.Data["Материалы"]!).EnumerateArray().Single();
        var quality = material.GetProperty("Качество");

        Assert.Equal("ЕАЭС RU С-CN.1", quality.GetProperty("НомерДок").GetString());
        Assert.Equal("EKF — автоматы", quality.GetProperty(QualityDocShape.DisplayNameKey).GetString());
        Assert.Equal(seed.CertTypeId.ToString(), quality.GetProperty(TypeStamper.TypeIdKey).GetString());

        var scan = quality.GetProperty(QualityDocShape.ScanKey);
        Assert.Equal("file", scan.GetProperty("$type").GetString());
        Assert.Equal("quality/scan.pdf", scan.GetProperty("blobPath").GetString());
    }

    /// <summary>
    /// Обе двери дают ОДИН объект. Проверяем сравнением, а не двумя списками ключей: разойдись формы
    /// снова хоть одним ключом, шаблон опять начнёт работать через раз, а сломается это молча.
    ///
    /// <para>Реквизиты здесь скалярные, и это не случайность: выравнена ОБОЛОЧКА, а разрешение
    /// вложенных instance-ссылок у двух путей по-прежнему разное (см. <see cref="QualityDocShape"/>).
    /// Сравнивать объекты с такой ссылкой внутри значило бы закреплять тестом то, чего изменение
    /// не обещает.</para>
    /// </summary>
    [Fact]
    public async Task BothPaths_ProduceIdenticalShape()
    {
        using var scope = fixture.Services.CreateScope();
        var seed = await SeedAsync(scope);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "Сертификат на кабель");
        await M(scope).Send(new SetMaterialLinksCommand(
            CatalogScope.Set, seed.SetId, [new MaterialLinkInput("ВВГ-3х2.5", null)], cert.Id));

        var act = await M(scope).Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        // Один и тот же сертификат: слева — через связь материала, справа — instance-ссылкой.
        await M(scope).Send(new UpdateRequisitesCommand(act.Id, J(
            "{'Материалы':[{'Артикул':'ВВГ-3х2.5'}],"
            + $"'Сертификат':{{'$ref':'instance','instanceId':'{cert.Id}'}}}}")));

        var ctx = await ResolveAsync(scope, act.Id);
        var viaLink = ((JsonElement)ctx.Data["Материалы"]!).EnumerateArray().Single().GetProperty("Качество");
        var viaRef = (JsonElement)ctx.Data["Сертификат"]!;

        Assert.Equal(
            JsonSerializer.Serialize(viaLink.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(p => p.Name, p => p.Value.GetRawText())),
            JsonSerializer.Serialize(viaRef.EnumerateObject().OrderBy(p => p.Name, StringComparer.Ordinal)
                .ToDictionary(p => p.Name, p => p.Value.GetRawText())));
    }

    /// <summary>
    /// То, что видит ШАБЛОН: после штамповки у сертификата стоит <c>_type</c> его ФАКТИЧЕСКОГО типа,
    /// а не объявленного типа поля.
    ///
    /// <para>Проверяется отдельно от <c>_typeId</c>, потому что это разные вещи: сырой маркер
    /// <c>TypeStamper</c> потребляет и убирает, а шаблон диспетчеризуется по развёрнутому
    /// <c>_type</c>. Поле документа качества объявлено на БАЗОВЫЙ тип («Документ подтверждающий
    /// качество»), а записи имеют конкретные подтипы — сертификат, декларация, отказное письмо, —
    /// и различать их шаблон раньше не мог: через связь материала фактический тип не приезжал.</para>
    /// </summary>
    [Fact]
    public async Task MaterialLink_StampsActualDocumentType()
    {
        using var scope = fixture.Services.CreateScope();
        var seed = await SeedAsync(scope);
        // Подтип базового типа сертификата — как «Сертификат соответствия» под «Документом
        // подтверждающим качество» в рабочей настройке.
        var subType = await M(scope).Send(new CreateDocumentTypeCommand(
            "Сертификат соответствия", $"SUB{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Document, seed.CertTypeId, J("{'fields':[]}")));
        var cert = await M(scope).Send(new CreateQualityDocumentCommand(
            subType.Id, "EKF — автоматы", J("{'НомерДок':'1'}"),
            CatalogScope.System, null, QualityDocSource.Manual, null, null, null));
        await M(scope).Send(new SetMaterialLinksCommand(
            CatalogScope.Set, seed.SetId, [new MaterialLinkInput("ВВГ-3х2.5", null)], cert.Id));

        var act = await M(scope).Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await M(scope).Send(new UpdateRequisitesCommand(act.Id, J("{'Материалы':[{'Артикул':'ВВГ-3х2.5'}]}")));

        var ctx = await ResolveAsync(scope, act.Id);
        var types = (await M(scope).Send(new ListDocumentTypesQuery())).ToDictionary(t => t.Id);
        TypeStamper.Stamp(ctx, seed.ActTypeId, types);

        var quality = ((JsonElement)ctx.Data["Материалы"]!).EnumerateArray().Single().GetProperty("Качество");
        Assert.Equal("Сертификат соответствия", quality.GetProperty(TypeStamper.MetaKey).GetProperty("name").GetString());
        // Сырой маркер потреблён штамповкой и в вывод не уезжает.
        Assert.False(quality.TryGetProperty(TypeStamper.TypeIdKey, out _));
    }

    /// <summary>
    /// У документа без скана ключа «Скан» нет вовсе. Пустое вложение было бы хуже его отсутствия:
    /// шаблон не отличил бы «скана нет» от «скан не загрузился».
    /// </summary>
    [Fact]
    public async Task WithoutScan_KeyIsAbsent()
    {
        using var scope = fixture.Services.CreateScope();
        var seed = await SeedAsync(scope);
        var cert = await M(scope).Send(new CreateQualityDocumentCommand(
            seed.CertTypeId, "Без скана", J("{'НомерДок':'1'}"),
            CatalogScope.System, null, QualityDocSource.Manual, null, null, null));
        await M(scope).Send(new SetMaterialLinksCommand(
            CatalogScope.Set, seed.SetId, [new MaterialLinkInput("ВВГ-3х2.5", null)], cert.Id));

        var act = await M(scope).Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await M(scope).Send(new UpdateRequisitesCommand(act.Id, J("{'Материалы':[{'Артикул':'ВВГ-3х2.5'}]}")));

        var ctx = await ResolveAsync(scope, act.Id);
        var quality = ((JsonElement)ctx.Data["Материалы"]!).EnumerateArray().Single().GetProperty("Качество");

        Assert.False(quality.TryGetProperty(QualityDocShape.ScanKey, out _));
        Assert.Equal("Без скана", quality.GetProperty(QualityDocShape.DisplayNameKey).GetString());
    }
}
