using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task IdentityImpact_ChecksOnlyEnabledCsvVariants(bool materialVariants)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var active = await m.Send(new CreateDocumentTypeCommand("Подключённый вариант", "ActiveCsvVariant",
            DocumentTypeKind.Composite, null, PartSchema("string")));
        var disabled = await m.Send(new CreateDocumentTypeCommand("Отключённый вариант", "DisabledCsvVariant",
            DocumentTypeKind.Composite, null, PartSchema("string")));
        var union = await m.Send(new CreateDocumentTypeCommand("Выбор варианта CSV", "UnionCsvVariant",
            DocumentTypeKind.Composite, null, J($$"""
                {'tags':['type.union'],'fields':[{'key':'Active','type':'complex','typeId':'{{active.Id}}'},
                  {'key':'Disabled','type':'complex','typeId':'{{disabled.Id}}'}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из вариантов CSV", "UnionCsvAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Строки','type':'array','typeId':'{{union.Id}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var discriminator = new MaterializeDiscriminatorConfig("Type", MaterializeDiscriminatorConfig.ByTypeCode,
            new() { ["Active"] = [actType.Id] });
        await BindAsync(scope, act.Id, "Строки", $"A,Type\n17,{actType.Code}\n",
            new() { ["Active"] = Inline(active.Id), ["Disabled"] = Inline(disabled.Id) }, union.Id, discriminator: discriminator);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-ACTIVE-CSV-VARIANT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], cert.Id));
        var original = await ReadPreparedCsvRowAsync(act.Id, "Строки");
        Assert.True(original.GetProperty("Active").TryGetProperty("Качество", out _));
        Assert.False(original.TryGetProperty("Disabled", out _));

        using var draft = PartSchema("number");
        var forDisabled = await ReadCsvImpactAsync(disabled.Id, draft);
        Assert.Equal(materialVariants, forDisabled.Changed);
        Assert.Equal(0, forDisabled.AffectedLinks);
        Assert.Equal(0, forDisabled.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(disabled.Id, draft));
        Assert.True(JsonElement.DeepEquals(original, await ReadPreparedCsvRowAsync(act.Id, "Строки")));

        var forActive = await ReadCsvImpactAsync(active.Id, draft);
        Assert.Equal(1, forActive.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(active.Id, draft));
        var changed = (await ReadPreparedCsvRowAsync(act.Id, "Строки")).GetProperty("Active");
        Assert.Equal(17, changed.GetProperty("Артикул").GetInt32());
        Assert.False(changed.TryGetProperty("Качество", out _));

        JsonDocument PartSchema(string type) => materialVariants
            ? J($$"""{"fields":[{"key":"Артикул","type":"{{type}}","tags":["identity"]},{"key":"Качество","type":"complex","tags":["material.qualityDocLink"]}]}""")
            : J($$"""{'fields':[{'key':'Артикул','type':'{{type}}'}]}""");
        static string Inline(Guid typeId) => "@@inline:" + JsonSerializer.Serialize(new
        {
            typeId, fields = new Dictionary<string, string> { ["Артикул"] = "A" },
        });
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task IdentityImpact_WarnsWhenCsvCanNoLongerResolveCatalogIdentity(bool scalar, bool useSourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Справочник единиц поставщика", "CsvLookupUnits",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Uom','type':'string','tags':['identity']},{'key':'Code','type':'string'}]}")));
        var unit = DomainObject.Create(units.Id, "Штука", J("{'Uom':'pc','Code':'1'}"), CatalogScope.System, null);
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        await records.AddAsync(unit);
        await records.SaveChangesAsync();
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var actType = scalar ? (await m.Send(new CreateDocumentTypeCommand("Акт со ссылкой из CSV", "CsvScalarLookupAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}
                """)))).Id : seed.ActTypeId;
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType));
        var mapping = new Dictionary<string, string>
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Uom":"U"},"typeId":"{{units.Id}}"}""",
        };
        if (scalar) mapping = new()
        {
            ["Материал"] = "@@inline:" + JsonSerializer.Serialize(new { typeId = seed.MaterialTypeId, fields = mapping }),
        };
        await BindAsync(scope, act.Id, scalar ? null : "Материалы", "A,U\nflange,pc\n", mapping,
            useSourceMapping ? seed.MaterialTypeId : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-LOOKUP");
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var unrelatedSet = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Другой комплект"));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, unrelatedSet.Id, [new($"flange | {unit.Id}", null)], cert.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"flange | {unit.Id}", null)], cert.Id));
        var unrelatedAct = await m.Send(new AddDocumentToSetCommand(unrelatedSet.Id, seed.ActTypeId));
        await BindAsync(scope, unrelatedAct.Id, "Материалы", "A,U\nflange,Штука\n", new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        });
        Assert.True((await ReadPreparedCsvRowAsync(unrelatedAct.Id, "Материалы")).TryGetProperty("Качество", out _));
        Assert.True(await HasCertificateAsync());

        using var sameLookup = J("""
            {'fields':[{'key':'Uom','type':'string','title':'Обозначение','tags':['identity']},{'key':'Code','type':'string'}]}
            """);
        Assert.False((await ReadCsvImpactAsync(units.Id, sameLookup)).Changed);
        using var newLookup = J("{'fields':[{'key':'Uom','type':'string'},{'key':'Code','type':'string','tags':['identity']}]}");
        var impact = await ReadCsvImpactAsync(units.Id, newLookup);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(units.Id, newLookup));
        Assert.False(await HasCertificateAsync());
        Assert.True((await ReadPreparedCsvRowAsync(unrelatedAct.Id, "Материалы")).TryGetProperty("Качество", out _));

        async Task<bool> HasCertificateAsync()
        {
            var material = scalar ? Assert.IsType<JsonElement>(await ReadPreparedScalarValueAsync(act.Id, "Материал"))
                : await ReadPreparedCsvRowAsync(act.Id, "Материалы");
            return material.TryGetProperty("Качество", out _);
        }
    }

    [Fact]
    public async Task IdentityImpact_WarnsWhenUntypedCsvTargetDisappears()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "RemovedCsvTargetAct",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Строки','type':'array'}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "Строки", "A\ncoupling\n", new() { ["Артикул"] = "A" });
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-TARGET");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("coupling", null)], cert.Id));
        Assert.True((await ReadPreparedCsvRowAsync(act.Id, "Строки")).TryGetProperty("Качество", out _));

        using var draft = J("{'fields':[{'key':'СтрокиАкта','type':'array'}]}");
        var impact = await ReadCsvImpactAsync(actType.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(actType.Id, draft));
        using var read = fixture.Services.CreateScope();
        Assert.False((await BuildPreparedAsync(read, act.Id)).Data.ContainsKey("Строки"));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task IdentityImpact_WarnsWhenEffectiveCsvRowChangesKeyValues(bool useSourceMapping, bool changeType)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Партия','type':'string','tags':['identity:2']},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var baseRow = await m.Send(new CreateDocumentTypeCommand("Основа строки CSV", "KeyCsvBaseRow",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var row = await m.Send(new CreateDocumentTypeCommand("Строка CSV", "KeyCsvRow",
            DocumentTypeKind.Composite, baseRow.Id, Schema("string", "old-lot")));
        var declared = useSourceMapping ? baseRow.Id : row.Id;
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "EffectiveKeyCsvAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Строки','type':'array','typeId':'{{declared}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        await BindAsync(scope, act.Id, "Строки", "A\n17\n", new() { ["Артикул"] = "A" }, useSourceMapping ? row.Id : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-ROW-SCHEMA");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17 | old-lot", null)], cert.Id));
        var original = await ReadPreparedCsvRowAsync(act.Id, "Строки");
        Assert.True(original.TryGetProperty("Качество", out _));
        if (useSourceMapping)
        {
            using var declaredSubtype = J($$"""{'fields':[{'key':'Строки','type':'array','typeId':'{{row.Id}}'}]}""");
            Assert.False((await ReadCsvImpactAsync(actType.Id, declaredSubtype)).Changed);
        }
        using var text = Schema("text", "old-lot");
        Assert.False((await ReadCsvImpactAsync(row.Id, text)).Changed);
        await m.Send(new UpdateDocumentTypeSchemaCommand(row.Id, text));
        Assert.True(JsonElement.DeepEquals(original, await ReadPreparedCsvRowAsync(act.Id, "Строки")));

        using var sameKey = Schema("text", "OLD-LOT.");
        Assert.False((await ReadCsvImpactAsync(row.Id, sameKey)).Changed);
        using var draft = changeType ? Schema("number", "old-lot") : Schema("string", "new-lot");
        var impact = await ReadCsvImpactAsync(row.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);

        await m.Send(new UpdateDocumentTypeSchemaCommand(row.Id, draft));
        var after = await ReadPreparedCsvRowAsync(act.Id, "Строки");
        Assert.False(after.TryGetProperty("Качество", out _));
        if (changeType) Assert.Equal(17, after.GetProperty("Артикул").GetInt32());
        else Assert.Equal("new-lot", after.GetProperty("Партия").GetString());

        static JsonDocument Schema(string articleType, string lot) => J($$"""
            {'fields':[{'key':'Артикул','type':'{{articleType}}'},
              {'key':'Партия','type':'string','defaultValue':'{{lot}}'}]}
            """);
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task IdentityImpact_WarnsWhenInlineCsvChangesKeyValues(bool scalar, bool useSourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Партия','type':'string','tags':['identity:2']},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var part = await m.Send(new CreateDocumentTypeCommand("Часть строки", "InlineCsvPart",
            DocumentTypeKind.Composite, null, PartSchema("string")));
        var row = await m.Send(new CreateDocumentTypeCommand("Строка CSV", "InlineCsvRow", DocumentTypeKind.Composite,
            null, J($$"""{'fields':[{'key':'Материал','type':'complex','typeId':'{{part.Id}}'}]}""")));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "InlineCsvAct", DocumentTypeKind.Document,
            null, J($$"""
                {'fields':[{'key':'Строки','type':'array','typeId':'{{row.Id}}'},
                  {'key':'Материал','type':'complex','typeId':'{{part.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var token = "@@inline:" + JsonSerializer.Serialize(new
        {
            typeId = part.Id,
            fields = new Dictionary<string, string> { ["Артикул"] = "A", ["Партия"] = "P" },
        });
        await BindAsync(scope, act.Id, scalar ? null : "Строки", "A,P\n17,old-lot\n", new() { ["Материал"] = token },
            useSourceMapping ? row.Id : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-INLINE");
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var unrelatedSet = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Другой комплект"));
        foreach (var setId in new[] { seed.SetId, unrelatedSet.Id })
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, setId, [new("17 | old-lot", null)], cert.Id));
        Assert.True((await ReadPartAsync()).TryGetProperty("Качество", out _));

        using var unrelatedDraft = PartSchema("string", "number");
        Assert.False((await ReadCsvImpactAsync(part.Id, unrelatedDraft)).Changed);
        using var draft = PartSchema("number");
        var impact = await ReadCsvImpactAsync(part.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(part.Id, draft));
        var after = await ReadPartAsync();
        Assert.Equal(17, after.GetProperty("Артикул").GetInt32());
        Assert.False(after.TryGetProperty("Качество", out _));

        async Task<JsonElement> ReadPartAsync() =>
            scalar ? Assert.IsType<JsonElement>((await BuildQualityDocumentAsync(act.Id)).Context.Data["Материал"])
                : (await ReadFirstRowAsync(act.Id, "Строки")).GetProperty("Материал");

        static JsonDocument PartSchema(string sku, string extra = "string") => J($$"""
            {'fields':[{'key':'Артикул','type':'{{sku}}'},{'key':'Партия','type':'string'},
              {'key':'Примечание','type':'{{extra}}'}]}
            """);
    }

    [Fact]
    public async Task CatalogProjection_ChecksCsvBeforeRestoringTheFirstIdentityTag()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await m.Send(new CreateDocumentTypeCommand("Единица измерения", CoreRecordTypes.UnitCode,
            DocumentTypeKind.Composite, null, UnitSchema(true)));
        var piece = await m.Send(new CreateCommonDataEntryCommand("Штука", units.Id,
            J("{'Наименование':'шт'}"), CatalogScope.System, null));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "A,U\n17,шт\n", new()
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"},"typeId":"{{units.Id}}"}""",
        });
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new($"17 | {piece.Id}", null)], exact.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17 | ", null)], legacy.Id));
        Assert.Equal("QA-EXACT", await CertificateAsync());
        await m.Send(new UpdateDocumentTypeSchemaCommand(units.Id, UnitSchema(false)));
        Assert.Equal("QA-LEGACY", await CertificateAsync());

        using var draft = UnitSchema(true);
        Assert.Equal(2, (await ReadCsvImpactAsync(units.Id, draft)).UnverifiedLinks);
        var catalog = Assert.Single(await m.Send(new CoreCatalogInventoryQuery()), item => item.RootId == units.Id);
        Assert.Contains("подбора документов качества", catalog.Reason);
        var projection = await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Unit));
        Assert.Equal(new CoreCatalogProjectionResult(false, catalog.Reason), projection);
        Assert.Equal("QA-LEGACY", await CertificateAsync());
        using var read = fixture.Services.CreateScope();
        var stored = await read.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetByIdAsync(units.Id);
        using var unchanged = UnitSchema(false);
        Assert.True(JsonElement.DeepEquals(unchanged.RootElement, stored!.Schema.RootElement));
        var row = await read.ServiceProvider.GetRequiredService<IRepository<DomainObject>>().GetByIdAsync(piece.Id);
        Assert.Equal((units.Id, "шт"), (row!.CompositeTypeId, row.Data.RootElement.GetProperty("Наименование").GetString()));
        var links = await read.ServiceProvider.GetRequiredService<IRepository<MaterialQualityLink>>().GetAllAsync();
        Assert.Equal(legacy.Id, Assert.Single(links, link => link.MaterialKey == "17 | ").QualityDocumentId);
        Assert.Equal(exact.Id, Assert.Single(links, link => link.MaterialKey == $"17 | {piece.Id}").QualityDocumentId);

        async Task<string?> CertificateAsync() => (await ReadFirstRowAsync(act.Id, "Материалы"))
            .GetProperty("Качество").GetProperty("displayName").GetString();
        static JsonDocument UnitSchema(bool identity) => J(identity
            ? "{'fields':[{'key':'Наименование','type':'string','tags':['identity']}]}"
            : "{'fields':[{'key':'Наименование','type':'string'}]}");
    }

    [Theory]
    [InlineData(false, "Нет", true)]
    [InlineData(true, "Нет", false)]
    [InlineData(false, " ", false)]
    public async Task IdentityImpact_ChecksCertificateDefaultInAnUnmappedCsvField(bool mapped, string defaultValue, bool affected)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var rowType = await m.Send(new CreateDocumentTypeCommand("Строка CSV", "CsvQualityDefault",
            DocumentTypeKind.Composite, null,
            J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Качество','type':'string'}]}")));
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт с таблицей", "CsvQualityDefaultAct",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Строки','type':'array','typeId':'{{rowType.Id}}'}]}
                """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        var mapping = new Dictionary<string, string> { ["Артикул"] = "A" };
        if (mapped) mapping["Качество"] = "Q";
        await BindAsync(scope, act.Id, "Строки", "A,Q\n17,\n", mapping);
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-CSV-DEFAULT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        Assert.Equal("QA-CSV-DEFAULT", (await ReadFirstRowAsync(act.Id, "Строки"))
            .GetProperty("Качество").GetProperty("displayName").GetString());

        var serializedDefault = JsonSerializer.Serialize(defaultValue);
        using var draft = J($$"""
            {'fields':[{'key':'Артикул','type':'string'},
              {'key':'Качество','type':'string','defaultValue':{{serializedDefault}} }]}
            """);
        var impact = await ReadCsvImpactAsync(rowType.Id, draft);
        Assert.Equal(affected, impact.Changed);
        Assert.Equal(affected ? 1 : 0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(rowType.Id, draft));
        var quality = (await ReadFirstRowAsync(act.Id, "Строки")).GetProperty("Качество");
        if (affected) Assert.Equal(defaultValue, quality.GetString());
        else Assert.Equal("QA-CSV-DEFAULT", quality.GetProperty("displayName").GetString());
    }

    [Fact]
    public async Task IdentityImpact_ChecksInlineCertificateCoercionInATabularBinding()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var certificateFields = await m.Send(new CreateDocumentTypeCommand("Поля сертификата", "CsvCertificateFields",
            DocumentTypeKind.Composite, null, Schema("number")));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','typeId':'{{certificateFields.Id}}','tags':['material.qualityDocLink']}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "A,N\n17,\n", new()
        {
            ["Артикул"] = "A",
            ["Качество"] = "@@inline:" + JsonSerializer.Serialize(new
            {
                typeId = certificateFields.Id, fields = new Dictionary<string, string> { ["Примечание"] = "N" },
            }),
        });
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-AUTOMATIC");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("17", null)], certificate.Id));
        Assert.Equal("QA-AUTOMATIC", (await ReadFirstRowAsync(act.Id, "Материалы"))
            .GetProperty("Качество").GetProperty("displayName").GetString());

        using var draft = Schema("string");
        var impact = await ReadCsvImpactAsync(certificateFields.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(certificateFields.Id, draft));
        var quality = (await ReadFirstRowAsync(act.Id, "Материалы")).GetProperty("Качество");
        Assert.Equal("", quality.GetProperty("Примечание").GetString());
        Assert.False(quality.TryGetProperty("displayName", out _));

        static JsonDocument Schema(string type) => J($$"""{'fields':[{'key':'Примечание','type':'{{type}}'}]}""");
    }

    [Fact]
    public async Task IdentityImpact_WarnsOnlyForUntypedCsvWhenAReferenceKeyBecomesAmbiguous()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var unit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'шт'}"));
        using var material = J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, material));
        var secondary = await m.Send(new CreateDocumentTypeCommand("Другой материал", "OtherCsvMaterial",
            DocumentTypeKind.Composite, null, J("""
                {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                  {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
                """)));
        var untypedAct = await m.Send(new CreateDocumentTypeCommand("Акт из CSV", "UntypedReferenceCsvAct",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Материалы','type':'array'}]}")));
        var untyped = await m.Send(new AddDocumentToSetCommand(seed.SetId, untypedAct.Id));
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var typedSet = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Типизированный комплект"));
        var typed = await m.Send(new AddDocumentToSetCommand(typedSet.Id, seed.ActTypeId));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-UNTYPED-REFERENCE");
        var link = new MaterialLinkInput($"flange | {unit.Id}", null);
        var mapping = new Dictionary<string, string>
        {
            ["Артикул"] = "A",
            ["Единица"] = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""",
        };
        foreach (var (docId, setId) in new[] { (untyped.Id, seed.SetId), (typed.Id, typedSet.Id) })
        {
            await BindAsync(scope, docId, "Материалы", "A,U\nflange,Штука\n", mapping);
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, setId, [link], cert.Id));
            Assert.True((await ReadPreparedCsvRowAsync(docId, "Материалы")).TryGetProperty("Качество", out _));
        }

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']},{'key':'Единица','type':'string'}]}
            """);
        var impact = await ReadCsvImpactAsync(secondary.Id, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(secondary.Id, draft));
        Assert.False((await ReadPreparedCsvRowAsync(untyped.Id, "Материалы")).TryGetProperty("Качество", out _));
        Assert.True((await ReadPreparedCsvRowAsync(typed.Id, "Материалы")).TryGetProperty("Качество", out _));
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    public async Task IdentityImpact_ChecksDocumentReferenceInNonKeyCsvField(bool scalar, bool sourceMapping)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(source.Id, J("{'Материалы':[{'Артикул':'Муфта'}]}")));
        using var referenceSchema = J($$"""{"fields":[{"key":"Документ","type":"doc-ref","typeId":"{{seed.ActTypeId}}"}]}""");
        var rowType = scalar ? null : await m.Send(new CreateDocumentTypeCommand("Строка CSV со ссылкой", "TabularDocumentReferenceRow",
            DocumentTypeKind.Composite, null, referenceSchema));
        var docType = await m.Send(new CreateDocumentTypeCommand("Реестр CSV со ссылкой", "TabularDocumentReferenceRegistry",
            DocumentTypeKind.Document, null, scalar ? referenceSchema
                : J($$"""{"fields":[{"key":"Строки","type":"array","typeId":"{{rowType!.Id}}"}]}""")));
        var document = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        await BindAsync(scope, document.Id, scalar ? null : "Строки", $"D\n{source.Id}\n", new() { ["Документ"] = "D" },
            sourceMapping ? rowType!.Id : null);
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-TABULAR-DOC-REF");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], cert.Id));

        var before = Assert.IsType<JsonElement>(await ReadBoundDocumentAsync());
        var material = Assert.Single(before.GetProperty("Материалы").EnumerateArray());
        Assert.Equal("QA-TABULAR-DOC-REF", CertificateName(material));

        using var draft = J("{'fields':[{'key':'Документ','type':'string'}]}");
        var changedType = rowType?.Id ?? docType.Id;
        var impact = await ReadCsvImpactAsync(changedType, draft);
        Assert.True(impact.Changed);
        Assert.Equal(impact.Before.ToArray(), impact.After.ToArray());
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.UnverifiedLinks);
        Assert.Equal(0, impact.LostLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(changedType, draft));
        var after = await ReadBoundDocumentAsync();
        Assert.Equal(source.Id.ToString(), scalar ? Assert.IsType<string>(after) : Assert.IsType<JsonElement>(after).GetString());
        Assert.Equal("QA-TABULAR-DOC-REF", CertificateName(await ReadPreparedCsvRowAsync(source.Id, "Материалы")));

        async Task<object?> ReadBoundDocumentAsync() => scalar ? await ReadPreparedScalarValueAsync(document.Id, "Документ")
            : (await ReadPreparedCsvRowAsync(document.Id, "Строки")).GetProperty("Документ");
    }

    private async Task<MaterialIdentityImpact> ReadCsvImpactAsync(Guid type, JsonDocument draft)
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "core.types.edit");
        using var response = await editor.PostAsJsonAsync($"/api/document-types/{type}/identity-impact",
            new { Schema = draft.RootElement.GetRawText() });
        response.EnsureSuccessStatusCode();
        return Assert.IsType<MaterialIdentityImpact>(await response.Content.ReadFromJsonAsync<MaterialIdentityImpact>());
    }

    private async Task<JsonElement> ReadFirstRowAsync(Guid document, string field) =>
        Assert.Single(Assert.IsType<JsonElement>((await BuildQualityDocumentAsync(document)).Context.Data[field]).EnumerateArray());

    private async Task<JsonElement> ReadPreparedCsvRowAsync(Guid document, string field)
    {
        using var scope = fixture.Services.CreateScope();
        var data = (await BuildPreparedAsync(scope, document)).Data;
        return Assert.Single(Assert.IsType<JsonElement>(data[field]).EnumerateArray());
    }
}
