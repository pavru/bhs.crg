using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Generation;
using BHS.CRG.Application.QualityDocs;
using BHS.CRG.Application.Templates;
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
    public async Task UnitInIdentity_PdfKeepsBothCertificatesAfterDistinctReferenceReplacements(bool sameScope)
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
        var firstScope = sameScope ? CatalogScope.Set : CatalogScope.System;
        Guid? firstScopeId = sameScope ? seed.SetId : null;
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
        if (sameScope)
        {
            var collision = await m.Send(new MaterialIdentityImpactQuery(material.Id, draft,
                [new(first.Id, newFirst.RootElement), new(second.Id, newFirst.RootElement), new(act.Id, newRequisites.RootElement)]));
            Assert.Equal(collision.Before, collision.After);
            Assert.Equal(2, collision.AffectedLinks);
            Assert.Equal(2, collision.ConflictingLinks);
            Assert.Equal(before, await PrintAsync(act.Id));
        }

        var impact = await m.Send(new MaterialIdentityImpactQuery(material.Id, draft,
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
            await M(editScope).Send(new SetMaterialLinksCommand(firstScope, firstScopeId, [new(exactKey, null)], replacement.Id));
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
            await m.Send(new SetMaterialLinksCommand(firstScope, firstScopeId,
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

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(true, true)]
    public async Task CsvReferenceKey_SeparatesRowsWithTheSameName(bool sourceMapping, bool auditedMaterial)
    {
        TypstRequired.Ensure();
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
        var subtype = await m.Send(new CreateDocumentTypeCommand("Кабель", "Cable", DocumentTypeKind.Composite, seed.MaterialTypeId,
            J("{'fields':[{'key':'Качество','type':'complex','tags':['material.qualityDocLink']}]}")));
        var rowType = auditedMaterial ? subtype.Id : seed.MaterialTypeId;
        await m.Send(new UpdateDocumentTypeSchemaCommand(seed.ActTypeId, J($$"""
            {'fields':[{'key':'Материалы','type':'array','typeId':'{{rowType}}'}]}
            """)));
        var act = await m.Send(new AddDocumentToSetCommand(seed.SetId, seed.ActTypeId));
        await BindAsync(scope, act.Id, "Материалы", "N,U\nКабель,шт\nКабель,м\n", new()
        {
            ["Наименование"] = "N",
            ["Единица"] = $$"""@@ref:{"strategy":"Identity","identityColumns":{"Наименование":"U"},"typeId":"{{units.Id}}"}""",
        }, sourceMapping ? rowType : null);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, "id.document.read", "core.datasets.read", "id.quality.edit");
        var rows = (await editor.GetFromJsonAsync<QualityMaterialRow[]>($"/api/quality-docs/materials/{act.Id}"))!;
        Assert.Equal(2, rows.Length);
        Assert.Equal(auditedMaterial ? 2 : 0, (await AuditAsync()).MaterialsWithoutDoc);
        var certificates = new[] { "QA-CSV-FIRST", "QA-CSV-SECOND" };
        var index = 0;
        foreach (var id in entries)
        {
            var row = Assert.Single(rows, row => row.Key == $"кабель | {id}");
            Assert.Equal(rowType, row.MaterialTypeId);
            Assert.True(row.IsMaterialFamily);
            Assert.Equal("кабель | ", row.LegacyKey);
            var certificate = await AddCertAsync(scope, seed.CertTypeId, certificates[index]);
            using var linked = await editor.PostAsJsonAsync("/api/quality-docs/links", new
            {
                Scope = "Set", ScopeId = seed.SetId, QualityDocumentId = certificate.Id,
                Materials = new[] { new MaterialLinkInput(row.Key, row.Label, row.MaterialTypeId) },
            });
            linked.EnsureSuccessStatusCode();
            Assert.Equal(auditedMaterial ? 1 - index : 0, (await AuditAsync()).MaterialsWithoutDoc);
            index++;
        }

        var built = await BuildQualityDocumentAsync(act.Id);
        var generator = scope.ServiceProvider.GetRequiredService<IDocumentGeneratorFactory>().Create(OutputFormat.Pdf);
        var bytes = await generator.GenerateAsync(new("""
            #for row in json("data.json").at("Материалы") [#row.at("Качество").at("displayName") #linebreak()]
            """, OutputFormat.Pdf, built.Context));
        using var pdf = UglyToad.PdfPig.PdfDocument.Open(bytes);
        var documentText = pdf.GetPage(1).Text;
        Assert.All(certificates, name => Assert.Contains(name, documentText));
        var link = Assert.Single(await m.Send(new ListMaterialLinksQuery(CatalogScope.Set, seed.SetId)),
            link => link.MaterialKey == rows[0].Key);
        using var removed = await editor.DeleteAsync($"/api/quality-docs/links/{link.Id}");
        Assert.Equal(HttpStatusCode.NoContent, removed.StatusCode);
        var after = await AuditAsync();
        Assert.Equal(auditedMaterial ? 1 : 0, after.MaterialsWithoutDoc);
        if (auditedMaterial)
            Assert.Contains(rows[0].Key, Assert.Single(after.Rows, row => row.Code == QualityLinkScanner.Code).Message);

        async Task<QualityAuditReport> AuditAsync()
        {
            using var auditScope = fixture.Services.CreateScope();
            var audit = auditScope.ServiceProvider.GetRequiredService<IQualitySetAuditRunner>();
            var report = await audit.RunAsync(seed.SetId, 10, TestAccess.All, null, default);
            Assert.Equal(0, report.Failed);
            return report;
        }
    }

}
