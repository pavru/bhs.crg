using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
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
    private async Task<Seed> SeedAsync(IServiceScope scope)
    {
        var m = M(scope);
        var certType = await m.Send(new CreateDocumentTypeCommand("Сертификат", $"CERT{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'НомерДок','type':'string'}]}")));

        var materialType = await m.Send(new CreateDocumentTypeCommand("Материал", $"MAT{Guid.NewGuid():N}"[..12],
            DocumentTypeKind.Composite, null, J("""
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

    /// <summary>
    /// Сертификат, пришедший ЧЕРЕЗ СВЯЗЬ МАТЕРИАЛА, несёт наименование, штамп типа и скан — ровно
    /// как пришедший ссылкой. Раньше здесь были голые реквизиты, и «.Скан» в шаблоне давал пустоту.
    /// </summary>
    [Fact]
    public async Task MaterialLink_YieldsEnrichedShape()
    {
        using var scope = fixture.Services.CreateScope();
        var seed = await SeedAsync(scope);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "EKF — автоматы");
        await M(scope).Send(new SetMaterialLinksCommand(
            CatalogScope.Set, seed.SetId, [new MaterialLinkInput("ВВГ-3х2.5", "Кабель")], cert.Id));

        var act = await M(scope).Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await M(scope).Send(new UpdateRequisitesCommand(act.Id,
            J("{'Материалы':[{'Артикул':'ВВГ-3х2.5'}]}")));

        var ctx = await ResolveAsync(scope, act.Id);
        var material = ((JsonElement)ctx.Data["Материалы"]!).EnumerateArray().Single();
        var quality = material.GetProperty("Качество");

        Assert.Equal("ЕАЭС RU С-CN.1", quality.GetProperty("НомерДок").GetString());
        Assert.Equal("EKF — автоматы", quality.GetProperty(QualityDocShape.DisplayNameKey).GetString());
        Assert.Equal(seed.CertTypeId.ToString(), quality.GetProperty(TypeStamper.TypeIdKey).GetString());

        var scan = quality.GetProperty(QualityDocShape.ScanKey);
        Assert.Equal("file", scan.GetProperty("$type").GetString());
        Assert.Equal("quality/scan.pdf", scan.GetProperty("blobPath").GetString());
    }

    [Fact]
    public async Task UnitInIdentity_PdfKeepsBothCertificatesAfterDistinctReferenceReplacements()
    {
        TypstRequired.Ensure();
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var unitType = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var material = (await types.GetByIdAsync(seed.MaterialTypeId))!;
        var child = DocumentType.Create("Подтип материала", "MatSubtype", DocumentTypeKind.Composite, material.Id,
            J("{'fields':[]}"), TypeOwner.Core, TypeVisibility.Shared);
        var legacy = DocumentType.Create("Материал с текстовой единицей", "LegacyMat", DocumentTypeKind.Composite, null,
            J("{'fields':[{'key':'Артикул','type':'string','tags':['identity']},{'key':'Качество','tags':['material.qualityDocLink']}]}"),
            TypeOwner.Core, TypeVisibility.Shared);
        await types.AddAsync(child);
        await types.AddAsync(legacy);
        await types.SaveChangesAsync();
        var firstUnit = DomainObject.Create(unitType.Id, "Штука", J("{'Наименование':'Штука'}"), CatalogScope.System, null);
        var secondUnit = DomainObject.Create(unitType.Id, "Упаковка", J("{'Наименование':'Упаковка'}"), CatalogScope.System, null);
        var missingUnit = DomainObject.Create(unitType.Id, "Комплект", J("{'Наименование':'Комплект'}"), CatalogScope.System, null);
        var first = DomainObject.Create(material.Id, "Муфта", J("{'Артикул':'шт.'}"), CatalogScope.System, null);
        var second = DomainObject.Create(child.Id, "Муфта", J("{'Артикул':'уп.'}"), CatalogScope.System, null);
        foreach (var row in new[] { firstUnit, secondUnit, missingUnit, first, second }) await records.AddAsync(row);
        await records.SaveChangesAsync();
        var cert1 = await AddCertAsync(scope, seed.CertTypeId, "QA-FIRST");
        var cert2 = await AddCertAsync(scope, seed.CertTypeId, "QA-SECOND");
        await SetLinksAsync();

        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, Requisites(first.Data, J("{'Артикул':'компл.'}"))));
        var before = await PrintAsync(act.Id);

        var draft = JsonDocument.Parse($$"""
            {"fields":[{"key":"Артикул","type":"complex","typeId":"{{unitType.Id}}","referenceOnly":true,"tags":["identity"]},
                {"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}
            """);
        var newFirst = DataWithUnit(firstUnit.Id);
        var newSecond = DataWithUnit(secondUnit.Id);
        var newRequisites = Requisites(newFirst, DataWithUnit(missingUnit.Id));
        var impact = await m.Send(new IdentityImpactQuery(material.Id, draft,
            [new(first.Id, newFirst.RootElement), new(second.Id, newSecond.RootElement), new(act.Id, newRequisites.RootElement)]));
        Assert.Equal(0, impact.ConflictingLinks);
        Assert.Equal(0, impact.LostLinks);
        Assert.Equal(2, impact.AffectedLinks);

        // Утверждённое преобразование имитируем в тесте; мастер выполнит его в следующей вехе.
        material.UpdateSchema(draft);
        first.SetData(newFirst);
        second.SetData(newSecond);
        await types.SaveChangesAsync();
        await m.Send(new UpdateRequisitesCommand(act.Id, newRequisites));
        await SetLinksAsync();
        var after = await PrintAsync(act.Id);
        Assert.Equal(before, after);

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read");
        var materialRows = await reader.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}");
        var exactKey = firstUnit.Id.ToString();
        Assert.Contains(materialRows!, row => row.Key == exactKey);
        var replacement = await AddCertAsync(scope, seed.CertTypeId, "QA-REPLACEMENT");
        using (var editScope = fixture.Services.CreateScope())
            await M(editScope).Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new(exactKey, null)], replacement.Id));
        Assert.DoesNotContain("QA-FIRST", await PrintAsync(act.Id, "QA-REPLACEMENT"));

        static JsonDocument DataWithUnit(Guid unit) =>
            JsonDocument.Parse($$"""{"Артикул":{"$ref":"catalog","entryId":"{{unit}}"} }""");

        JsonDocument Requisites(JsonDocument inline, JsonDocument unlinked) => JsonDocument.Parse($$"""
            {"Материалы":[{{inline.RootElement.GetRawText()}},{"$ref":"catalog","entryId":"{{second.Id}}"},{{unlinked.RootElement.GetRawText()}}],
              "Идентификаторы":{"_entryId":"внешняя запись","_instanceId":"внешний экземпляр"}
            }
            """);

        async Task SetLinksAsync()
        {
            var referenceFields = new HashSet<string> { "Артикул" };
            await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null,
                [new(MaterialIdentity.KeyOf(first.Data.RootElement, ["Артикул"], referenceFields))], cert1.Id));
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
                [new(MaterialIdentity.KeyOf(second.Data.RootElement, ["Артикул"], referenceFields))], cert2.Id));
        }

        async Task<string> PrintAsync(Guid actId, string firstCertificate = "QA-FIRST")
        {
            var instance = (await m.Send(new GetDocumentInstanceQuery(actId)))!;
            var builder = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
            var schemas = await builder.LoadSchemasAsync(default);
            var built = await builder.BuildAsync(DocumentView.From(instance), TestAccess.All, schemas, default);
            var identifiers = (JsonElement)built.Context.Data["Идентификаторы"]!;
            Assert.Equal("внешняя запись", identifiers.GetProperty(RefProvenance.EntryIdKey).GetString());
            Assert.Equal("внешний экземпляр", identifiers.GetProperty(RefProvenance.InstanceIdKey).GetString());
            Assert.DoesNotContain("$quality-entry-", JsonSerializer.Serialize(built.Context.Data));
            var warning = Assert.Single(built.Checks, entry => entry.Code == QualityLinkScanner.Code);
            Assert.Equal("Материалы[2].Качество", warning.Path);
            var generator = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorFactory>().Create(OutputFormat.Pdf);
            var bytes = await generator.GenerateAsync(new("""
                #let rows = json("data.json").at("Материалы")
                #rows.at(0).at("Качество").at("displayName") / #rows.at(1).at("Качество").at("displayName")
                """, OutputFormat.Pdf, built.Context));
            using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
            var text = pdf.GetPage(1).Text;
            Assert.Contains(firstCertificate, text);
            Assert.Contains("QA-SECOND", text);
            return text;
        }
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
