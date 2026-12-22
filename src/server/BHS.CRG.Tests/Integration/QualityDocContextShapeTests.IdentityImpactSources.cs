using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Objects;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class QualityDocContextShapeTests
{
    [Fact]
    public async Task IdentityImpact_MatchesPreparedGenerationForInheritedPluginAndProfileValues()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope, IdentitySchema("Артикул", "Марка"));
        var fields = string.Join(",", new[] { "ИзОсновы", "Свои", "ИзПлагина" }
            .Select(field => $$"""{'key':'{{field}}','type':'array','typeId':'{{seed.MaterialTypeId}}'}"""));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($"{{'fields':[{fields}]}}")));
        var basisType = await m.Send(new CreateDocumentTypeCommand("Основа акта", "IdentityImpactBasis",
            DocumentTypeKind.Composite, null,
            J("{'fields':[{'key':'ИзОсновы','type':'array'},{'key':'Свои','type':'array'},{'key':'ИзПлагина','type':'array'}]}")));
        var basis = await m.Send(new CreateCommonDataEntryCommand("Архивная основа акта", basisType.Id,
            J($"{{'ИзОсновы':{Row("base")},'Свои':{Row("shadow-base")},'ИзПлагина':{Row("shadow-base-plugin")}}}"),
            CatalogScope.System, null));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'_baseRef':{'kind':'catalog','id':'{{basis.Id}}'},'Свои':{{Row("own")}},'ИзПлагина':{{Row("shadow-own")}}}
            """)));
        await m.Send(new UpdatePluginDataCommand(act.Id, J($"{{'ИзПлагина':{Row("plugin")}}}")));
        Assert.Equal(ArchiveOutcome.Changed,
            await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(basis.Id, true));

        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var section = (await scope.ServiceProvider.GetRequiredService<IRepository<Section>>().GetByIdAsync(set.SectionId))!;
        var profileItem = await m.Send(new CreateDocumentTypeCommand("Строка профиля", "IdentityImpactProfileItem",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}")));
        var profiles = new[]
        {
            (CatalogScope.Construction, section.ConstructionId, "construction", "стройка"),
            (CatalogScope.Section, section.Id, "section", "раздел"),
            (CatalogScope.Set, set.Id, "set", "комплект"),
        };
        var profileTypes = new Dictionary<string, Guid>(StringComparer.Ordinal);
        foreach (var (level, owner, tag, key) in profiles)
        {
            var type = await m.Send(new CreateDocumentTypeCommand($"Профиль {tag}", $"ImpactProfile-{tag}",
                DocumentTypeKind.Composite, null, J($$"""
                {'tags':['profile.{{tag}}'],'fields':[{'key':'Позиции','type':'array','typeId':'{{profileItem.Id}}'}]}
                """)));
            await m.Send(new CreateCommonDataEntryCommand($"Профиль {tag}", type.Id, J($"{{'Позиции':{Row(tag)}}}"), level, owner));
            profileTypes.Add(key, type.Id);
        }

        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-PARITY");
        using var draft = J(IdentitySchema("Марка", "Артикул"));
        var values = new (string Field, string? Profile, string Article)[]
        {
            ("ИзОсновы", null, "base"), ("Свои", null, "own"), ("ИзПлагина", null, "plugin"),
            ("Позиции", "стройка", "construction"), ("Позиции", "раздел", "section"), ("Позиции", "комплект", "set"),
        };
        foreach (var (field, profile, article) in values)
        {
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(article)], certificate.Id));
            var preview = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
            Assert.True(preview.Changed);
            Assert.Equal(1, preview.AffectedLinks);
            Assert.Equal(0, preview.LostLinks);
            Assert.Equal(0, preview.ConflictingLinks);
            Assert.Equal(new[] { "Артикул" }, preview.Before);
            Assert.Equal(new[] { "Марка" }, preview.After);

            var prepared = await BuildPreparedAsync(scope, act.Id);
            var rows = profile is null ? (JsonElement)prepared.Data[field]!
                : ((JsonElement)prepared.Data["уровень"]!).GetProperty(profile).GetProperty(field);
            var row = Assert.Single(rows.EnumerateArray());
            Assert.Equal(article, row.GetProperty("Артикул").GetString());
            Assert.Equal("QA-PARITY", CertificateName(row));
            if (profile is not null)
            {
                using var withoutProfileTag = J($$"""
                    {'fields':[{'key':'Позиции','type':'array','typeId':'{{profileItem.Id}}'}]}
                    """);
                var omitted = await m.Send(new MaterialIdentityImpactQuery(profileTypes[profile], withoutProfileTag));
                Assert.Equal(1, omitted.LostLinks);
                Assert.Equal(0, omitted.ConflictingLinks);
            }
            var link = Assert.Single(await m.Send(new ListMaterialLinksQuery(CatalogScope.Set, seed.SetId)));
            await m.Send(new RemoveMaterialLinkCommand(link.Id));
        }
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId,
            [new("shadow-base"), new("shadow-base-plugin"), new("shadow-own")], certificate.Id));
        var shadowed = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.Equal(3, shadowed.LostLinks);
        Assert.Equal(0, shadowed.ConflictingLinks);

        static string Row(string article) => $$"""[{'Артикул':'{{article}}','Марка':'new-{{article}}'}]""";
        static string IdentitySchema(string key, string other) => $$"""
            {'fields':[{'key':'{{key}}','type':'string','tags':['identity']},{'key':'{{other}}','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;
    }

    [Theory]
    [InlineData(0)]
    [InlineData(RefReader.MaxReferenceDepth)]
    public async Task IdentityImpact_UsesCurrentAndProposedFieldsOfReferencedDocuments(int intermediateDocuments)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = await DefineUnitsAsync(scope);
        var firstUnit = await AddCatalogRowAsync(scope, units.Id, "Штука", J("{'Наименование':'Штука'}"));
        var nextUnit = await AddCatalogRowAsync(scope, units.Id, "Комплект", J("{'Наименование':'Комплект'}"));
        using var referenceSchema = J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
                {'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']},
                {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, referenceSchema));
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник единицы", "UnitSource",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}'}]}""")));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(source.Id, UnitData(firstUnit.Id)));
        var referencedId = source.Id;
        for (var i = 0; i < intermediateDocuments; i++)
        {
            var intermediate = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
            await m.Send(new UpdateRequisitesCommand(intermediate.Id, J($$"""
                {'Единица':{'$ref':'document','instanceId':'{{referencedId}}','fieldKey':'Единица'} }
                """)));
            referencedId = intermediate.Id;
        }
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'Муфта','Единица':{'$ref':'document','instanceId':'{{referencedId}}','fieldKey':'Единица'} }]}
            """)));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-DOCUMENT-FIELD");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new($"муфта | {firstUnit.Id}", null)], cert.Id));
        Assert.True(await HasCertificateAsync());

        using var textSchema = J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'string','tags':['identity:2']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        using var proposedSource = UnitData(nextUnit.Id);
        var schemaImpact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, textSchema));
        var dataImpact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, referenceSchema,
            [new(source.Id, proposedSource.RootElement)]));
        Assert.True(schemaImpact.Changed);
        Assert.Equal(1, schemaImpact.AffectedLinks);
        Assert.Equal(0, schemaImpact.LostLinks);
        Assert.True(dataImpact.Changed);
        Assert.Equal(1, dataImpact.AffectedLinks);
        Assert.True(await HasCertificateAsync());
        await m.Send(new UpdateRequisitesCommand(source.Id, proposedSource));
        Assert.False(await HasCertificateAsync());

        async Task<bool> HasCertificateAsync() => ((JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data["Материалы"]!)
            .EnumerateArray().Single().TryGetProperty("Качество", out _);
    }

    [Fact]
    public async Task IdentityImpact_UsesStoredLabelOfNestedInstanceStub()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        const string schema = """
            {'fields':[{'key':'displayName','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """;
        var seed = await SeedAsync(scope, schema);
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник вложенной ссылки", "NestedInstanceSource",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'Вложенный','type':'doc-ref'}]}")));
        var nested = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(source.Id, SourceData("Муфта")));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Источник':{'$ref':'instance','instanceId':'{{source.Id}}'} }
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-STUB");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта")], certificate.Id));
        Assert.Equal("QA-STUB", CertificateName(await PreparedStub()));

        using var replacement = SourceData("Фланец");
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, J(schema),
            [new(source.Id, replacement.RootElement)]));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(0, impact.LostLinks);
        await m.Send(new UpdateRequisitesCommand(source.Id, replacement));
        var stub = await PreparedStub();
        Assert.Equal("Фланец", stub.GetProperty("displayName").GetString());
        Assert.False(stub.TryGetProperty("$ref", out _));
        Assert.False(stub.TryGetProperty("Качество", out _));

        JsonDocument SourceData(string name) => J($$"""
            {'Вложенный':{'$ref':'instance','instanceId':'{{nested.Id}}','displayName':'{{name}}'} }
            """);
        async Task<JsonElement> PreparedStub() =>
            ((JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data["Источник"]!).GetProperty("Вложенный");
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("document")]
    [InlineData("linked-document-plugin")]
    [InlineData("owner-plugin")]
    [InlineData("catalog")]
    public async Task IdentityImpact_FindsLossInRowsWithoutMaterialTag(string sourceKind)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},
              {'key':'Марка','type':'string'},{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var useDocumentReference = sourceKind is "document" or "linked-document-plugin";
        var rowKind = useDocumentReference ? DocumentTypeKind.Document : DocumentTypeKind.Composite;
        var rowType = await m.Send(new CreateDocumentTypeCommand("Строка другой схемы", "InlineRowWithoutTag",
            rowKind, null, J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}")));
        var fieldKind = useDocumentReference ? "doc-ref" : sourceKind == "catalog" ? "complex" : "array";
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с двумя таблицами", "InlineMixedAct",
            DocumentTypeKind.Document, null, J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'ПрочиеСтроки','type':'{{fieldKind}}','typeId':'{{rowType.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        const string different = "{'Артикул':'Муфта','Марка':'Другая'}";
        const string same = "{'Артикул':'Муфта','Марка':'Муфта'}";
        var otherRows = $"[{different}]";
        if (useDocumentReference)
        {
            var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, rowType.Id));
            await m.Send(new UpdateRequisitesCommand(source.Id, J(sourceKind == "linked-document-plugin" ? same : different)));
            if (sourceKind == "linked-document-plugin")
                await m.Send(new UpdatePluginDataCommand(source.Id, J("{'Марка':'Другая'}")));
            otherRows = $$"""{'$ref':'instance','instanceId':'{{source.Id}}'}""";
        }
        else if (sourceKind == "owner-plugin")
        {
            otherRows = $"[{same}]";
            await m.Send(new UpdatePluginDataCommand(act.Id, J($$"""{'ПрочиеСтроки':[{{different}}] }""")));
        }
        else if (sourceKind == "catalog")
        {
            var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
            var basis = DomainObject.Create(rowType.Id, "Карточка-основа", J(different), CatalogScope.System, null);
            var source = DomainObject.Create(rowType.Id, "Карточка по ссылке",
                J($$"""{'_baseRef':{'kind':'catalog','id':'{{basis.Id}}'} }"""), CatalogScope.System, null);
            await records.AddAsync(basis);
            await records.AddAsync(source);
            await records.SaveChangesAsync();
            otherRows = $$"""{'$ref':'catalog','entryId':'{{source.Id}}'}""";
        }
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'}],'ПрочиеСтроки':{{otherRows}}}
            """)));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-INLINE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта", null)], certificate.Id));
        Assert.True(await HasCertificateAsync("ПрочиеСтроки"));

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.ConflictingLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        Assert.True(await HasCertificateAsync("Материалы"));
        Assert.False(await HasCertificateAsync("ПрочиеСтроки"));

        async Task<bool> HasCertificateAsync(string key)
        {
            var value = (JsonElement)(await BuildPreparedAsync(scope, act.Id)).Data[key]!;
            var row = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Single() : value;
            return row.TryGetProperty("Качество", out _);
        }
    }

    [Theory]
    [InlineData("{}", true)]
    [InlineData("{'Номер':'Ручной'}", false)]
    [InlineData(null, false)]
    public async Task IdentityImpact_UsesResolvedQualityFieldBeforeDecidingWhetherToAutofill(
        string? storedValue, bool expectedAutofill)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var requisites = await m.Send(new CreateDocumentTypeCommand("Реквизиты качества", "ReferencedQualityDetails",
            DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Номер','type':'string'}]}")));
        using var current = MaterialSchema("Артикул", "Марка");
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, current));
        var sourceType = await m.Send(new CreateDocumentTypeCommand("Источник реквизитов", "QualityRequisitesSource",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Реквизиты','type':'complex','typeId':'{{requisites.Id}}'}]}
                """)));
        var source = await m.Send(new AddDocumentToSetCommand(seed.SetId, sourceType.Id));
        if (storedValue is not null)
            await m.Send(new UpdateRequisitesCommand(source.Id, J($$"""{'Реквизиты':{{storedValue}} }""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await m.Send(new UpdateRequisitesCommand(act.Id, J($$"""
            {'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'},
              {'Артикул':'Муфта','Марка':'Другая','Качество':{'$ref':'document','instanceId':'{{source.Id}}','fieldKey':'Реквизиты'} }]}
            """)));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-FROM-LINK");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта", null)], cert.Id));

        await AssertQualityAsync(expectedAutofill);
        using var draft = MaterialSchema("Марка", "Артикул");
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.True(impact.Changed);
        Assert.Equal(expectedAutofill ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        await AssertQualityAsync(false);

        JsonDocument MaterialSchema(string activeKey, string otherKey) => J($$"""
            {'fields':[{'key':'{{activeKey}}','type':'string','tags':['identity']},
              {'key':'{{otherKey}}','type':'string'},
              {'key':'Качество','type':'complex','typeId':'{{requisites.Id}}','tags':['material.qualityDocLink']}]}
            """);

        async Task AssertQualityAsync(bool filled)
        {
            using var read = fixture.Services.CreateScope();
            var rows = (JsonElement)(await BuildPreparedAsync(read, act.Id)).Data["Материалы"]!;
            Assert.Equal("QA-FROM-LINK", rows[0].GetProperty("Качество").GetProperty("displayName").GetString());
            var quality = rows[1].GetProperty("Качество");
            Assert.Equal(filled, quality.TryGetProperty("displayName", out _));
            if (storedValue is null) Assert.True(quality.TryGetProperty("$ref", out _));
            else if (!expectedAutofill) Assert.Equal("Ручной", quality.GetProperty("Номер").GetString());
        }
    }

    [Theory]
    [InlineData(true, 0)]
    [InlineData(false, 0)]
    [InlineData(true, 8)]
    public async Task IdentityImpact_UsesVisibleQualityLibraryReferences(bool visible, int baseHops)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, MaterialSchema("Артикул", "Марка")));
        var register = await m.Send(new CreateDocumentTypeCommand("Ведомость качества", "ReferencedQualityRegister",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Строки','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var set = (await m.Send(new GetDocumentSetQuery(seed.SetId)))!;
        var another = await m.Send(new CreateDocumentSetCommand(set.SectionId, "Другой комплект"));
        const string rowData = "{'Артикул':'Муфта','Марка':'Фланец'}";
        var row = rowData;
        Guid? basisId = null;
        if (baseHops > 0)
        {
            var catalog = await m.Send(new CreateDocumentTypeCommand("Карточки поставщика", "QualityLibrarySupplierRows",
                DocumentTypeKind.Composite, null, J("{'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}")));
            var entry = await m.Send(new CreateCommonDataEntryCommand("Базовая карточка", catalog.Id,
                J(rowData), CatalogScope.System, null));
            basisId = entry.Id;
            for (var hop = 0; hop < baseHops; hop++)
                entry = await m.Send(new CreateCommonDataEntryCommand($"Карточка {hop + 1}", catalog.Id,
                    J($$"""{'_baseRef':{'kind':'catalog','id':'{{entry.Id}}'} }"""), CatalogScope.System, null));
            row = $$"""{'$ref':'catalog','entryId':'{{entry.Id}}'}""";
        }
        var library = await m.Send(new CreateQualityDocumentCommand(register.Id, "Ведомость",
            J($$"""{'Строки':[{{row}}]}"""), CatalogScope.Set,
            visible ? seed.SetId : another.Id, QualityDocSource.Manual, null, null, null));
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'},
              {'key':'Ведомость','type':'doc-ref','typeId':'{{register.Id}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        var cert = await AddCertAsync(scope, seed.CertTypeId, "QA-FROM-LIBRARY");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("муфта", null)], cert.Id));
        using var http = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, "id.document.edit");
        using var requisites = J($$"""
            {'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'}],
              'Ведомость':{'$ref':'instance','instanceId':'{{library.Id}}'} }
            """);
        using var write = await http.PutAsJsonAsync($"/api/document-sets/{seed.SetId}/documents/{act.Id}/requisites", requisites.RootElement);
        write.EnsureSuccessStatusCode();
        if (basisId is { } id)
            Assert.Equal(ArchiveOutcome.Changed,
                await scope.ServiceProvider.GetRequiredService<IRecordArchive>().SetAsync(id, true));
        Assert.Equal(visible, await HasNestedCertificateAsync());

        using var draft = MaterialSchema("Марка", "Артикул");
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.True(impact.Changed);
        Assert.Equal(visible ? 1 : 0, impact.AffectedLinks);
        Assert.Equal(visible ? 1 : 0, impact.ConflictingLinks);
        using var save = await http.PutAsJsonAsync($"/api/document-types/{seed.MaterialTypeId}/schema", new { schema = draft.RootElement.GetRawText() });
        save.EnsureSuccessStatusCode();
        Assert.False(await HasNestedCertificateAsync());

        async Task<bool> HasNestedCertificateAsync()
        {
            using var read = fixture.Services.CreateScope();
            var data = (await BuildPreparedAsync(read, act.Id)).Data;
            Assert.True(((JsonElement)data["Материалы"]!)[0].TryGetProperty("Качество", out _));
            return ((JsonElement)data["Ведомость"]!).TryGetProperty("Строки", out var rows)
                && rows[0].TryGetProperty("Качество", out _);
        }

        static JsonDocument MaterialSchema(string key, string other) => J($$"""
            {'fields':[{'key':'{{key}}','type':'string','tags':['identity']},{'key':'{{other}}','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
    }

    [Theory]
    [InlineData(CatalogScope.Construction, "profile.construction", "стройка", false)]
    [InlineData(CatalogScope.Section, "profile.section", "раздел", false)]
    [InlineData(CatalogScope.Set, "profile.set", "комплект", false)]
    [InlineData(CatalogScope.Set, "profile.set", "комплект", true)]
    public async Task IdentityImpact_FindsCertificateLossInLevelProfile(
        CatalogScope level, string tag, string key, bool malformedBase)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, J("""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity']},{'key':'Марка','type':'string'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """)));
        var item = await m.Send(new CreateDocumentTypeCommand("Оборудование", "LevelProfileEquipment",
            DocumentTypeKind.Composite, null, J("""
                {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string'}]}
                """)));
        var profile = await m.Send(new CreateDocumentTypeCommand("Профиль для расчёта", "MaterialLevelProfile",
            DocumentTypeKind.Composite, null, J($$"""
                {'tags':['{{tag}}'],'fields':[{'key':'Оборудование','type':'array','typeId':'{{item.Id}}'}]}
                """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с профилем", "ActWithLevelProfile",
            DocumentTypeKind.Document, null, J($$"""
                {'fields':[{'key':'Материалы','type':'array','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var construction = await m.Send(new CreateConstructionCommand("Стройка с материалами", Guid.NewGuid()));
        var section = await m.Send(new CreateSectionCommand(construction.Id, "Раздел"));
        var set = await m.Send(new CreateDocumentSetCommand(section.Id, "Комплект"));
        var owner = level switch
        {
            CatalogScope.Construction => construction.Id,
            CatalogScope.Section => section.Id,
            _ => set.Id,
        };
        const string equipment = "'Оборудование':[{'Артикул':'Муфта','Марка':'Другая'}]";
        var profileData = $"{{{equipment}}}";
        if (malformedBase)
        {
            var basis = await AddCatalogRowAsync(scope, item.Id, "Повреждённая основа профиля", J("[]"));
            profileData = $"{{'_baseRef':'{basis.Id}',{equipment}}}";
        }
        await m.Send(new CreateCommonDataEntryCommand("Профиль", profile.Id, J(profileData), level, owner));
        var act = await m.Send(new AddDocumentToSetCommand(set.Id, actType.Id));
        await m.Send(new UpdateRequisitesCommand(act.Id, J("{'Материалы':[{'Артикул':'Муфта','Марка':'Муфта'}]}")));
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-PROFILE");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта", null)], certificate.Id));
        Assert.True(await HasProfileCertificate());

        using var draft = J("""
            {'fields':[{'key':'Артикул','type':'string'},{'key':'Марка','type':'string','tags':['identity']},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        var impact = await m.Send(new MaterialIdentityImpactQuery(seed.MaterialTypeId, draft));
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.ConflictingLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        Assert.False(await HasProfileCertificate());

        async Task<bool> HasProfileCertificate()
        {
            var context = await BuildPreparedAsync(scope, act.Id);
            var levels = Assert.IsType<JsonElement>(context.Data["уровень"]);
            return levels.GetProperty(key).GetProperty("Оборудование").EnumerateArray().Single()
                .TryGetProperty("Качество", out _);
        }
    }

    private static JsonDocument UnitData(Guid unitId) => J($$"""{'Единица':{'$ref':'catalog','entryId':'{{unitId}}'} }""");
}
