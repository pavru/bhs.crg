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
    public async Task QualityAudit_ChecksInlineCsvMaterialsWithoutAuditingReferencedCatalogRows()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var wrapper = await m.Send(new CreateDocumentTypeCommand("Строка CSV с материалом", "AuditCsvWrappedMaterial",
            DocumentTypeKind.Composite, null, J($$"""
                {'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}
                """)));
        var docType = await m.Send(new CreateDocumentTypeCommand("Акт с двумя источниками", "AuditCsvDeferredReferences",
            DocumentTypeKind.Document, null, J("{'fields':[{'key':'ПоСсылке','type':'array'},{'key':'Встроенные','type':'array'}]}")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, docType.Id));
        await m.Send(new CreateCommonDataEntryCommand("Карточка", seed.MaterialTypeId,
            J("{'Артикул':'M42'}"), CatalogScope.System, null));
        await BindAsync(scope, act.Id, "ПоСсылке", "N\nКарточка\n", new()
        {
            ["Материал"] = $$"""@@ref:{"strategy":"Name","column":"N","typeId":"{{seed.MaterialTypeId}}"}""",
        }, wrapper.Id);
        await BindAsync(scope, act.Id, "Встроенные", "A\nM43\n", new()
        {
            ["Материал"] = $$"""@@inline:{"typeId":"{{seed.MaterialTypeId}}","fields":{"Артикул":"A"} }""",
        }, wrapper.Id);

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", CorePermissions.DataSetsRead);
        var row = Assert.Single((await reader.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        Assert.Equal("m43", row.Key);
        var context = (await BuildAsync(scope, act.Id)).Context;
        var referenced = Assert.IsType<JsonElement>(context.Data["ПоСсылке"])[0].GetProperty("Материал");
        Assert.Equal("M42", referenced.GetProperty("Артикул").GetString());
        using var audit = fixture.Services.CreateScope();
        var report = await audit.ServiceProvider.GetRequiredService<IQualitySetAuditRunner>()
            .RunAsync(seed.SetId, QualitySetAuditRunner.DefaultLimit, TestAccess.All, null, default);
        Assert.Equal(0, report.Failed);
        Assert.Equal(1, report.MaterialsWithoutDoc);
        Assert.Equal("Встроенные[0].Материал.Качество", Assert.Single(report.Rows).Path);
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
        if (linkedName)
        {
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("a17 изделие | восток", null)], wrong.Id));
            await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new("a17 изделие | север", null)], right.Id));
            using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.quality.edit");
            Assert.Equal(right.Id, Assert.Single(await ReadHistoryAsync(editor, seed.SetId, key)).QualityDocumentId);
            var context = (await BuildAsync(scope, act.Id)).Context;
            Assert.Equal(makerName, Assert.IsType<JsonElement>(context.Data["Материалы"])[0]
                .GetProperty("Производитель").GetProperty("Наименование").GetString());
        }
        var missing = await AuditAsync();
        Assert.Equal(0, missing.Failed);
        Assert.Equal(1, missing.MaterialsWithoutDoc);
        Assert.Equal("Материалы[0].Качество", Assert.Single(missing.Rows).Path);
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key, null)], wrong.Id));

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", CorePermissions.DataSetsRead);
        var row = Assert.Single((await reader.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        IReadOnlyList<string> expectedEvidence = nameForm == "no-name" ? ["A17"] : ["A17", makerName];
        Assert.Equal(expectedEvidence, row.IdValues);
        Assert.Equal($"A17 · {(nameForm == "no-name" ? maker.Id.ToString() : makerName)}", row.Label);
        var initial = await AuditAsync();
        Assert.Equal(0, initial.Failed);
        Assert.Equal(nameForm == "no-name" ? 0 : 1, initial.ImplausibleDocs);
        if (nameForm == "no-name") Assert.Empty(initial.Rows);
        else Assert.Equal("Материалы[0].Качество", Assert.Single(initial.Rows).Path);

        using (var update = fixture.Services.CreateScope())
            await M(update).Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key, null)], right.Id));
        var after = await AuditAsync();
        Assert.Equal(0, after.Failed);
        Assert.Empty(after.Rows);

        async Task<QualityAuditReport> AuditAsync()
        {
            using var read = fixture.Services.CreateScope();
            return await read.ServiceProvider.GetRequiredService<IQualitySetAuditRunner>()
                .RunAsync(seed.SetId, QualitySetAuditRunner.DefaultLimit, TestAccess.All, null, default);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task QualityMaterials_UsesTheActualNomenclatureRoleForAReferenceDeclaredOnItsParent(bool useParent)
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var parent = await m.Send(new CreateDocumentTypeCommand("Единицы номенклатуры", "AuditParentDirectory",
            DocumentTypeKind.Composite, null, J("{'fields':[]}")));
        var products = await m.Send(new CreateDocumentTypeCommand("Изделия", "AuditProductDirectory",
            DocumentTypeKind.Composite, parent.Id, J("{'tags':['role.nomenclature'],'fields':[]}")));
        var product = await m.Send(new CreateCommonDataEntryCommand("Муфта кабельная", products.Id, J("{}"), CatalogScope.System, null));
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
        var wrong = await AddCertAsync(scope, seed.CertTypeId, "A17 автоматы выключатели силовые защиты электрические");
        var key = $"a17 | {product.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.Set, seed.SetId, [new(key, null)], wrong.Id));

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read");
        var row = Assert.Single((await reader.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        Assert.Equal(key, row.Key);
        Assert.Equal(["A17", "Муфта кабельная"], row.IdValues);
        using var audit = fixture.Services.CreateScope();
        var report = await audit.ServiceProvider.GetRequiredService<IQualitySetAuditRunner>()
            .RunAsync(seed.SetId, QualitySetAuditRunner.DefaultLimit, TestAccess.All, null, default);
        Assert.Equal(0, report.Failed);
        Assert.Equal(1, report.ImplausibleDocs);
        Assert.Equal("Материалы[0].Качество", Assert.Single(report.Rows).Path);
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
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var response = await reader.PostAsJsonAsync($"/api/document-types/{seed.MaterialTypeId}/identity-impact",
            new { schema = draft.RootElement.GetRawText() });
        response.EnsureSuccessStatusCode();
        var impact = (await response.Content.ReadFromJsonAsync<IdentityImpact>())!;
        Assert.True(impact.Changed);
        Assert.Equal(1, impact.AffectedLinks);
        Assert.Equal(1, impact.ConflictingLinks);
        Assert.Equal(0, impact.UnverifiedLinks);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, draft));
        Assert.True(await HasCertificateAsync("Материалы"));
        Assert.False(await HasCertificateAsync("ПрочиеСтроки"));

        async Task<bool> HasCertificateAsync(string key)
        {
            var value = (JsonElement)(await BuildAsync(scope, act.Id)).Context.Data[key]!;
            var row = value.ValueKind == JsonValueKind.Array ? value.EnumerateArray().Single() : value;
            return row.TryGetProperty("Качество", out _);
        }
    }

    [Fact]
    public async Task LaterScalarCsvBindingUsesDeclaredMaterialTypeWhenReplacingEarlierSubtype()
    {
        using var scope = fixture.Services.CreateScope();
        var m = M(scope);
        var seed = await SeedAsync(scope);
        var units = (await m.Send(new ProjectModuleTypeCommand(CoreRecordTypes.Unit)))!;
        var unit = await CreateUnitAsync(scope, units.Id, "Штука");
        var baseSchema = J($$"""
            {'fields':[{'key':'Артикул','type':'string','tags':['identity:1']},
              {'key':'Единица','type':'complex','typeId':'{{units.Id}}'},
              {'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}
            """);
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.MaterialTypeId, baseSchema));
        var subtype = await m.Send(new CreateDocumentTypeCommand("Подтип с единицей в ключе", "ScalarBaseSubtype",
            DocumentTypeKind.Composite, seed.MaterialTypeId, J($$"""
            {'fields':[{'key':'Единица','type':'complex','typeId':'{{units.Id}}','tags':['identity:2']}]}
            """)));
        var actType = await m.Send(new CreateDocumentTypeCommand("Акт с одним материалом", "MixedBindingsAct",
            DocumentTypeKind.Document, null, J($$"""{'fields':[{'key':'Материал','type':'complex','typeId':'{{seed.MaterialTypeId}}'}]}""")));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, actType.Id));
        var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY");
        var exact = await AddCertAsync(scope, seed.CertTypeId, "QA-EXACT");
        var exactKey = $"муфта | {unit.Id}";
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта | ", null)], legacy.Id));
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new(exactKey, null)], exact.Id));

        const string csv = "A,U\nМуфта,Штука\n";
        var unitToken = $$"""@@ref:{"strategy":"Name","column":"U","typeId":"{{units.Id}}"}""";
        var columns = new Dictionary<string, string> { ["Артикул"] = "A", ["Единица"] = unitToken };
        await BindAsync(scope, act.Id, "Материал", csv, columns, subtype.Id);
        var before = (await BuildAsync(scope, act.Id)).Context;
        Assert.Equal(subtype.Id, before.TabularBindingTypes["Материал"]);
        Assert.Equal("QA-EXACT", CertificateName((JsonElement)before.Data["Материал"]!));

        var inline = "@@inline:" + JsonSerializer.Serialize(new { typeId = seed.MaterialTypeId, fields = columns });
        await BindAsync(scope, act.Id, null, csv, new() { ["Материал"] = inline });
        var after = (await BuildAsync(scope, act.Id)).Context;
        Assert.False(after.TabularBindingTypes.ContainsKey("Материал"));
        Assert.Equal("QA-LEGACY", CertificateName((JsonElement)after.Data["Материал"]!));
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", CorePermissions.DataSetsRead);
        var row = Assert.Single((await reader.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        Assert.Equal("муфта | ", row.Key);

        static string? CertificateName(JsonElement row) => row.GetProperty("Качество").GetProperty("displayName").GetString();
    }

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
        if (!legacyUnit) Assert.Null((await m.Send(new ProjectCoreCatalogCommand(CoreRecordTypes.Unit))).Reason);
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
                var legacy = await AddCertAsync(scope, seed.CertTypeId, "QA-LEGACY-UNIT");
                await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new("муфта |  | ", null)], legacy.Id));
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

        var key = $"муфта | {unit.Id} | {maker.Id}";
        var certificate = await AddCertAsync(scope, seed.CertTypeId, "QA-WITH-UNIT");
        await m.Send(new SetMaterialLinksCommand(CatalogScope.System, null, [new(key, null)], certificate.Id));
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", CorePermissions.DataSetsRead);
        var row = Assert.Single((await reader.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!);
        Assert.Equal(key, row.Key);
        Assert.Equal($"Муфта · {unitLabel} · Север", row.Label);
        Assert.Equal(["Муфта", "Север"], row.IdValues);
        var material = Assert.IsType<JsonElement>((await BuildAsync(scope, act.Id)).Context.Data["Материал"]);
        Assert.Equal("QA-WITH-UNIT", material.GetProperty("Качество").GetProperty("displayName").GetString());
    }
}
