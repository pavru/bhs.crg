using System.Data.Common;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSnapshots;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Templates;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.EntityFrameworkCore.Diagnostics;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData("tabular", false, false)]
    [InlineData("scalar", false, false)]
    [InlineData("scalar-with-stored-case", false, false)]
    [InlineData("requisites", false, false)]
    [InlineData("tabular", true, false)]
    [InlineData("requisites", true, false)]
    [InlineData("requisites", true, true)]
    public async Task QualityMaterials_ShowsReferenceNameFromRequisitesAndCsv(string source, bool legacyUnit, bool okei)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var unitField = okei ? "Мера" : "Единица";
        var units = await m.Send(new CreateDocumentTypeCommand(
            okei ? "ОКЕИ — общероссийский классификатор единиц измерения" : "Справочник единиц",
            okei ? "ОКЕИ" : legacyUnit ? "SupplierUom" : CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Сокращение','type':'string','tags':['identity']}]}")));
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var unitLabel = okei ? "Комплект" : "Штука";
        var unit = DomainObject.Create(units.Id, unitLabel, J(okei ? "{'Сокращение':'компл'}" : "{'Сокращение':'шт'}"),
            CatalogScope.System, null);
        var manufacturers = await m.Send(new CreateDocumentTypeCommand("Производители единиц оборудования", "MakerForQuality",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var maker = DomainObject.Create(manufacturers.Id, "Север", J("{}"), CatalogScope.System, null);
        await records.AddAsync(unit);
        await records.AddAsync(maker);
        await records.SaveChangesAsync();
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'{{unitField}}','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Производитель','title':'Производитель единицы оборудования','type':'complex','typeId':'{{manufacturers.Id}}','tags':['identity:3']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с материалом", "UnitLabelAct",
            DocumentTypeKind.Document, null, J($$"""{"fields":[{"key":"Материал","type":"complex","typeId":"{{seed.MaterialTypeId}}"}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var columns = new Dictionary<string, string>
        {
            ["Артикул"] = "A",
            [unitField] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
            ["Производитель"] = $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{manufacturers.Id}}"}""",
        };
        const string csv = "A,U,M\nМуфта,Штука,Север\n";
        if (source is "scalar" or "scalar-with-stored-case")
        {
            // Скалярная привязка замещает значение, сохраняя исходное написание имени в контексте.
            if (source == "scalar-with-stored-case")
            {
                await m.Send(new UpdateRequisitesCommand(act.Id, J("{'материал':{}}")));
                await m.Send(new CreateDocumentTypeCommand("Материал с текстовой единицей", "TextUnitMaterial",
                    DocumentTypeKind.Composite, null, J("""
                        {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                          {'key':'Единица','type':'string','tags':['identity:2']},
                          {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                        """)));
            }
            var token = "@@inline:" + JsonSerializer.Serialize(new { typeId = seed.MaterialTypeId, fields = columns });
            await BindAsync(scope, act.Id, null, csv, new() { ["Материал"] = token });
        }
        else if (source == "tabular")
            await BindAsync(scope, act.Id, "Материал", csv, columns, seed.MaterialTypeId);
        else
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
                {'Материал':{'Артикул':'Муфта',
                  '{{unitField}}':{'$ref':'catalog','entryId':'{{unit.Id}}','displayName':'{{unitLabel}}'},
                  'Производитель':{'$ref':'catalog','entryId':'{{maker.Id}}','displayName':'Север'} } }
                """)));

        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal($"муфта | {unit.Id} | {maker.Id}", row.Key);
        Assert.Equal($"Муфта · {unitLabel} · Север", row.Label);
        Assert.Equal(["Муфта", "Север"], row.IdValues);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    [InlineData(false, true)]
    public async Task QualityMaterials_UsesTheActualNomenclatureRoleForAReferenceDeclaredOnItsParent(
        bool useParent, bool computedName)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var parent = await m.Send(new CreateDocumentTypeCommand("Единицы номенклатуры", "AuditParentDirectory",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var products = await m.Send(new CreateDocumentTypeCommand("Изделия", "AuditProductDirectory",
            DocumentTypeKind.Composite, parent.Id, JsonDocument.Parse("""
                {"tags":["role.nomenclature"],"fields":[
                  {"key":"Изделие","type":"string"},
                  {"key":"Наименование","type":"string","computed":true,"expression":"get('Изделие') + ' кабельная'"}]}
                """)));
        var source = await AddCatalogRowAsync(scope, products.Id, "Основа", J("{'Изделие':'Муфта'}"));
        var product = await AddCatalogRowAsync(scope, products.Id, computedName ? null : "Муфта кабельная",
            J($$"""{'_baseRef':'{{source.Id}}'}"""));
        var declared = useParent ? parent.Id : products.Id;
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Изделие','type':'complex','typeId':'{{declared}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'A17','Изделие':{'$ref':'catalog','entryId':'{{product.Id}}'} }]}
            """)));
        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id, includeDataSets: false));
        Assert.Equal($"a17 | {product.Id}", row.Key);
        Assert.Equal(["A17", "Муфта кабельная"], row.IdValues);
    }

    [Fact]
    public async Task CertificateRows_IncludeUntypedCsvAndMatchReferenceInMaterializedSubtype()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var plain = await m.Send(new CreateDocumentTypeCommand("Основа строки", "CSVBase", DocumentTypeKind.Composite,
            null, J("{'fields':[]}")));
        var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип материала", "CSVMaterial", DocumentTypeKind.Composite,
            plain.Id, J($$"""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с CSV", "CSVAct", DocumentTypeKind.Document,
            null, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
                  {'key':'ПростойCSV','type':'array'},{'key':'ТипизированныйCSV','type':'array','typeId':'{{plain.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "ПростойCSV", "A\ncoupling\n", new() { ["Артикул"] = "A" });
        await BindAsync(scope, act.Id, "ТипизированныйCSV", "A,U\nflange,Штука\n", new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        }, subtype.Id);
        var exactKey = $"flange | {unit.Id}";
        await m.Send(new SetRecordArchiveCommand(unit.Id, true));

        var rows = await ReadQualityMaterialsAsync(act.Id);
        Assert.Equal(2, rows.Count);
        Assert.Contains(rows, row => row.Key == "coupling | " && row.MaterialTypeId is null);
        var exact = Assert.Single(rows, row => row.Key == exactKey);
        Assert.Equal(subtype.Id, exact.MaterialTypeId);
        Assert.Equal("flange | ", exact.LegacyKey);
        Assert.Equal("flange · Штука", exact.Label);
        Assert.Equal(["flange"], exact.IdValues);
        Assert.Empty(await ReadQualityMaterialsAsync(act.Id, includeDataSets: false));
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BaseCsvReferenceKey_SeparatesRowsWithTheSameName(bool sourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Наименование','type':'string','tags':['identity']}]}")));
        var entries = new List<Guid>();
        foreach (var name in new[] { "шт", "м" })
            entries.Add((await m.Send(new CreateCommonDataEntryCommand(name, units.Id,
                J($$"""{'Наименование':'{{name}}'}"""), CatalogScope.System, null))).Id);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Наименование','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']}]}
            """)));
        await m.Send(new CreateDocumentTypeCommand("Кабель", "Cable", DocumentTypeKind.Composite, seed.MaterialTypeId,
            J("{'fields':[{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "N,U\nКабель,шт\nКабель,м\n", new()
        {
            ["Наименование"] = "N",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"},"typeId":"{{units.Id}}"}""",
        }, sourceMapping ? seed.MaterialTypeId : null);
        var rows = await ReadQualityMaterialsAsync(act.Id);
        Assert.Equal(2, rows.Count);
        foreach (var id in entries)
        {
            var row = Assert.Single(rows, row => row.Key == $"кабель | {id}");
            Assert.Equal(seed.MaterialTypeId, row.MaterialTypeId);
            Assert.Equal("кабель | ", row.LegacyKey);
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task QualityMaterials_KeepsSavedInlineMappingAfterRemovingWrapperType(bool nestedInline, bool ambiguousUnit)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        if (ambiguousUnit)
            await m.Send(new CreateDocumentTypeCommand("Материал с текстовой единицей", "InlineTextUnitMaterial",
                DocumentTypeKind.Composite, null, J("""
                    {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                      {'key':'Единица','type':'string','tags':['identity:2']},
                      {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                    """)));
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var key = $"муфта | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key)], exact.Id));

        var nestedType = nestedInline ? $",'typeId':'{seed.MaterialTypeId}'" : "";
        var wrapper = await m.Send(new CreateDocumentTypeCommand("Обёртка материала", "CsvMaterialWrapper",
            DocumentTypeKind.Composite, null, J($$"""{'fields':[{'key':'Материал','type':'complex'{{nestedType}}}]}""")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с обёрткой материала", "CsvWrapperAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Обёртка','type':'complex','typeId':'{{wrapper.Id}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        string csv;
        string materialMapping;
        if (nestedInline)
        {
            csv = "A,U\nМуфта,Штука\n";
            var materialFields = new Dictionary<string, string>
            {
                ["Артикул"] = "A",
                ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
            };
            materialMapping = "@@inline:" + JsonSerializer.Serialize(new { typeId = seed.MaterialTypeId, fields = materialFields });
        }
        else
        {
            var card = await AddCatalogRowAsync(scope, seed.MaterialTypeId, "Муфта", JsonDocument.Parse(MaterialRow(unit.Id)));
            csv = $"M\n{card.DisplayName}\n";
            materialMapping = $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{seed.MaterialTypeId}}"}""";
        }
        var fields = new Dictionary<string, string> { ["Материал"] = materialMapping };
        var mapping = "@@inline:" + JsonSerializer.Serialize(new { typeId = wrapper.Id, fields });
        await BindAsync(scope, act.Id, null, csv, new() { ["Обёртка"] = mapping });
        Assert.Equal(key, Assert.Single(await ReadQualityMaterialsAsync(act.Id)).Key);

        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, J("{'fields':[{'key':'Обёртка','type':'complex'}]}")));
        if (ambiguousUnit)
            await m.Send(new UpdateDocumentTypeSchemaCommand(wrapper.Id, J("{'fields':[]}")));

        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal(key, row.Key);
        Assert.Equal("муфта | ", row.LegacyKey);
        Assert.Equal("Муфта · Штука", row.Label);
        Assert.Equal(seed.MaterialTypeId, row.MaterialTypeId);
        var prepared = await BuildPreparedAsync(scope, act.Id);
        var value = Assert.IsType<JsonElement>(prepared.Data["Обёртка"]);
        Assert.Equal("QA-EXACT", CertificateName(value.GetProperty("Материал")));
        Assert.DoesNotContain("$quality-entry-", value.GetRawText());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QualityMaterials_KeepsSavedMappingAfterRemovingInnerMaterialField(bool inlineMaterial)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        var key = $"муфта | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key)], exact.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта | ")], legacy.Id));

        var inner = await m.Send(new CreateDocumentTypeCommand("Внутренняя обёртка", "CsvInnerWrapper",
            DocumentTypeKind.Composite, null, J($$"""{'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}""")));
        var outer = await m.Send(new CreateDocumentTypeCommand("Внешняя обёртка", "CsvOuterWrapper",
            DocumentTypeKind.Composite, null, J($$"""{'fields':[{'key':'Внутренняя','type':'complex','typeId':'{{inner.Id}}'}]}""")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с внутренней обёрткой", "CsvInnerWrapperAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Внешняя','type':'complex','typeId':'{{outer.Id}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        string csv;
        string materialMapping;
        if (inlineMaterial)
        {
            csv = "A,U\nМуфта,Штука\n";
            materialMapping = Inline(seed.MaterialTypeId, new()
            {
                ["Артикул"] = "A",
                ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
            });
        }
        else
        {
            var card = await AddCatalogRowAsync(scope, seed.MaterialTypeId, "Муфта", JsonDocument.Parse(MaterialRow(unit.Id)));
            csv = $"M\n{card.DisplayName}\n";
            materialMapping = $$"""@@ref:{"strategy":"Name","column":"M","typeId":"{{seed.MaterialTypeId}}"}""";
        }
        var innerMapping = Inline(inner.Id, new() { ["Материал"] = materialMapping });
        var outerMapping = Inline(outer.Id, new() { ["Внутренняя"] = innerMapping });
        await BindAsync(scope, act.Id, null, csv, new() { ["Внешняя"] = outerMapping });
        Assert.Equal(key, Assert.Single(await ReadQualityMaterialsAsync(act.Id)).Key);

        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, J("{'fields':[{'key':'Внешняя','type':'complex'}]}")));
        Assert.Equal(key, Assert.Single(await ReadQualityMaterialsAsync(act.Id)).Key);
        await m.Send(new UpdateDocumentTypeSchemaCommand(inner.Id, J("{'fields':[]}")));

        var row = Assert.Single(await ReadQualityMaterialsAsync(act.Id));
        Assert.Equal(key, row.Key);
        Assert.Equal("муфта | ", row.LegacyKey);
        Assert.Equal("Муфта · Штука", row.Label);
        Assert.Equal(seed.MaterialTypeId, row.MaterialTypeId);
        var prepared = await BuildPreparedAsync(scope, act.Id);
        var value = Assert.IsType<JsonElement>(prepared.Data["Внешняя"]);
        Assert.Equal("QA-EXACT", CertificateName(value.GetProperty("Внутренняя").GetProperty("Материал")));
        Assert.DoesNotContain("$quality-entry-", value.GetRawText());

        static string Inline(Guid typeId, Dictionary<string, string> fields) =>
            "@@inline:" + JsonSerializer.Serialize(new { typeId, fields });
    }

    [Theory]
    [InlineData("_baseRef")]
    [InlineData("уровень.комплект")]
    [InlineData("Единица")]
    public async Task SnapshotKeepsValidFieldsWhileGenerationRejectsMalformedCatalogBase(string path)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var damaged = await AddCatalogRowAsync(scope, units.Id, "Повреждённая основа", J("[]"));
        var child = await AddCatalogRowAsync(scope, units.Id, "Производная единица",
            J($$"""{'_baseRef':'{{damaged.Id}}','Наименование':'Штука'}"""));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт со снимком реквизитов", "CatalogSnapshotAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Наименование','type':'string'},
                    {'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}
                """)));
        await m.Send(new CreateTemplateCommand(actType.Id, "Акт", "= Проверка основы"));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        if (path == "уровень.комплект")
        {
            var profile = await m.Send(new CreateDocumentTypeCommand("Профиль комплекта со ссылкой", "CatalogSnapshotProfile",
                DocumentTypeKind.Composite, null, J("{'tags':['profile.set'],'fields':[{'key':'Примечание','type':'string'}]}")));
            await m.Send(new CreateCommonDataEntryCommand("Профиль", profile.Id,
                J($$"""{'_baseRef':'{{child.Id}}','Примечание':'Профиль комплекта'}"""), CatalogScope.Set, seed.SetId));
        }
        else if (path == "Единица")
            await m.Send(new UpdateRequisitesCommand(act.Id,
                J($$"""{'Единица':{'$ref':'catalog','entryId':'{{child.Id}}'} }""")));
        else
            await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""{'_baseRef':'{{child.Id}}'}""")));

        var snapshot = await scope.ServiceProvider.GetRequiredService<IDomainSnapshotService>()
            .GetDocumentAsync(act.Id, TestAccess.All);
        Assert.NotNull(snapshot);
        var data = path switch
        {
            "Единица" => Assert.IsAssignableFrom<IReadOnlyDictionary<string, JsonElement>>(snapshot.Entities)[child.Id.ToString()],
            "уровень.комплект" => snapshot.Requisites.GetProperty("уровень").GetProperty("комплект"),
            _ => snapshot.Requisites,
        };
        Assert.Equal("Штука", data.GetProperty("Наименование").GetString());
        if (path == "уровень.комплект") Assert.Equal("Профиль комплекта", data.GetProperty("Примечание").GetString());
        if (path == "Единица")
            Assert.Equal(child.Id.ToString(), snapshot.Requisites.GetProperty(path).GetProperty("$entity").GetString());

        var failure = await Assert.ThrowsAsync<ResolutionValidationException>(() =>
            m.Send(new GenerateDocumentCommand(act.Id, OutputFormat.Pdf, TestAccess.All)).AsTask());
        var diagnostic = Assert.Single(failure.Diagnostics, item => item.Severity == DiagnosticSeverity.Error);
        Assert.Equal(RefUnresolved.InvalidSourceData, diagnostic.Code);
        Assert.Equal(path, diagnostic.Path);
        Assert.Contains($"В записи каталога (id {damaged.Id})", diagnostic.Message);
    }

    [Fact]
    public async Task QualityMaterials_ReadsRepeatedCsvReferencesWithTheSameQueryCount()
    {
        var probe = new MaterialReadQueryProbe();
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddDbContext<AppDbContext>(options => options.AddInterceptors(probe))));
        using var scope = host.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema(units.Id, true)));
        var mapping = new Dictionary<string, string>
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        };
        var one = await AddCsvDocumentAsync(1);
        var many = await AddCsvDocumentAsync(300);

        using var singleScope = host.Services.CreateScope();
        using var manyScope = host.Services.CreateScope();
        var singleReads = await ReadAsync(one, 1, singleScope);
        var repeatedReads = await ReadAsync(many, 300, manyScope);

        Assert.Equal(3, repeatedReads.Catalog);
        Assert.Equal(singleReads, repeatedReads);

        async Task<DocumentView> AddCsvDocumentAsync(int count)
        {
            var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
            var csv = "A,U\n" + string.Concat(Enumerable.Range(0, count).Select(index => $"Муфта-{index},Штука\n"));
            await BindAsync(scope, act.Id, "Материалы", csv, mapping);
            return DocumentView.From((await m.Send(new GetDocumentInstanceQuery(act.Id)))!);
        }

        async Task<(int Total, int Catalog)> ReadAsync(DocumentView view, int rows, IServiceScope readScope)
        {
            var services = readScope.ServiceProvider;
            probe.Reset(services.GetRequiredService<AppDbContext>());
            var materials = await services.GetRequiredService<IGenerationContextBuilder>()
                .ListQualityMaterialsAsync(view, TestAccess.All, includeDataSets: true, default);
            Assert.Equal(rows, materials.Count);
            Assert.All(materials, material => Assert.EndsWith($" | {unit.Id}", material.Key));
            return (probe.TotalReads, probe.CatalogReads);
        }
    }

    private sealed class MaterialReadQueryProbe : DbCommandInterceptor
    {
        private AppDbContext? context;
        public int TotalReads { get; private set; }
        public int CatalogReads { get; private set; }
        public int CatalogNameReads { get; private set; }

        public void Reset(AppDbContext db)
        {
            context = db;
            TotalReads = CatalogReads = CatalogNameReads = 0;
        }

        public override ValueTask<InterceptionResult<DbDataReader>> ReaderExecutingAsync(DbCommand command,
            CommandEventData eventData, InterceptionResult<DbDataReader> result, CancellationToken ct = default)
        {
            if (eventData.Context == context)
            {
                TotalReads++;
                if (command.CommandText.Contains("FROM domain_objects", StringComparison.Ordinal))
                {
                    CatalogReads++;
                    if (command.CommandText.Contains("\"Aliases\"", StringComparison.Ordinal)) CatalogNameReads++;
                }
            }
            return ValueTask.FromResult(result);
        }
    }

    private async Task<IReadOnlyList<QualityMaterialRow>> ReadQualityMaterialsAsync(Guid documentId, bool includeDataSets = true)
    {
        using var scope = fixture.Services.CreateScope();
        return await ReadQualityMaterialsAsync(scope, documentId, includeDataSets);
    }

    private static async Task<IReadOnlyList<QualityMaterialRow>> ReadQualityMaterialsAsync(IServiceScope scope,
        Guid documentId, bool includeDataSets = true)
    {
        var document = await M(scope).Send(new GetDocumentInstanceQuery(documentId));
        var service = scope.ServiceProvider.GetRequiredService<IGenerationContextBuilder>();
        return await service.ListQualityMaterialsAsync(DocumentView.From(document!), TestAccess.All, includeDataSets, default);
    }
}
