using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Application.Common;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Onec;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public partial class BackupServiceTests
{
    [Theory]
    [InlineData(BackupScope.Full, """{"text":"Дерево"}""")]
    [InlineData(BackupScope.Configuration, "42")]
    public async Task BackupManifest_TypedClassification_RejectsMalformedCaptionBeforeCommit(BackupScope backupScope, string titleJson)
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var manifest = (await ExportTestManifestAsync(backupScope)).Deserialize<BackupManifest>()!;
        var group = Assert.Single(manifest.DocumentTypes, type => type.Id == ClassificationTrees.GroupTypeId);
        var schema = JsonNode.Parse(group.Schema.GetRawText())!.AsObject();
        var field = schema["fields"]!.AsArray()
            .Single(item => item!["key"]!.GetValue<string>() == ClassificationTrees.TreeKey)!;
        field["title"] = JsonNode.Parse(titleJson);
        var corrupt = manifest with { DocumentTypes = [.. manifest.DocumentTypes.Select(type =>
            type.Id == group.Id ? type with { Schema = JsonSerializer.SerializeToElement(schema) } : type)] };

        var report = await ImportManifestZipAsync(corrupt);

        Assert.False(report.Success);
        Assert.Contains(report.Warnings, warning => warning.Contains("должно совпадать с объявлением ядра"));
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var stored = await db.DocumentTypes.SingleAsync(type => type.Id == group.Id);
        Assert.True(JsonElement.DeepEquals(group.Schema, stored.Schema.RootElement));
        await ClassificationSeed.ProjectAsync(fixture);
    }

    [Theory]
    [InlineData(BackupScope.Full, """[{"name":"Вариант","fnName":42,"block":"{ it }"}]""")]
    [InlineData(BackupScope.Configuration, """[{"name":"Вариант","fnName":"group","block":{}}]""")]
    public async Task BackupManifest_TypedClassification_RejectsMalformedTypstBeforeWritingFiles(BackupScope backupScope, string rendersJson)
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var manifest = (await ExportTestManifestAsync(backupScope)).Deserialize<BackupManifest>()!;
        var group = Assert.Single(manifest.DocumentTypes, type => type.Id == ClassificationTrees.GroupTypeId);
        var schema = JsonNode.Parse(group.Schema.GetRawText())!.AsObject();
        schema["typstRenders"] = JsonNode.Parse(rendersJson);
        var existingPath = $"assets/{Guid.NewGuid():N}.png";
        var newPath = $"assets/{Guid.NewGuid():N}.png";
        var now = DateTimeOffset.UtcNow;
        var corrupt = manifest with
        {
            DocumentTypes = [.. manifest.DocumentTypes.Select(type =>
                type.Id == group.Id ? type with { Schema = JsonSerializer.SerializeToElement(schema) } : type)],
            TemplateAssets = [.. new[] { existingPath, newPath }.Select(path =>
                new BackupTemplateAsset(Guid.NewGuid(), nameof(CatalogScope.System), null, "Image",
                    Path.GetFileName(path), Path.GetFileName(path), "image/png", path, null, now, now))],
        };

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var blob = scope.ServiceProvider.GetRequiredService<IBlobStorage>();
        var storage = fixture.Services.GetRequiredService<FakeBlobStorage>();
        byte[] existingBytes = [1, 2, 3];
        using var content = new MemoryStream(existingBytes);
        await blob.PutAsync(existingPath, content, "image/png");
        try
        {
            var report = await ImportManifestZipAsync(corrupt, (existingPath, [9]), (newPath, [8]));

            Assert.False(report.Success);
            Assert.Contains(report.Warnings, warning => warning.Contains("Вариант печати Typst") && warning.Contains("Группа"));
            Assert.Equal(existingBytes, await ReadAsync(blob, existingPath));
            Assert.Null(await storage.GetSizeAsync(newPath));
            Assert.False(await db.BlobRegistry.AnyAsync(row => row.Path == newPath));
            var stored = await db.DocumentTypes.SingleAsync(type => type.Id == group.Id);
            Assert.True(JsonElement.DeepEquals(group.Schema, stored.Schema.RootElement));
        }
        finally
        {
            await blob.DeleteAsync(existingPath);
            await storage.DeleteAsync(newPath);
        }
    }

    [Theory]
    [InlineData(BackupScope.Full)]
    [InlineData(BackupScope.Configuration)]
    public async Task BackupManifest_TypedClassification_RestoresUserCaptionAndTypstButRejectsDefinitionChanges(BackupScope backupScope)
    {
        await ClassificationSeed.ProjectAsync(fixture);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var typeUrl = $"/api/document-types/{ClassificationTrees.GroupTypeId}";
        var current = await editor.GetFromJsonAsync<JsonElement>(typeUrl);
        var schema = JsonNode.Parse(current.GetProperty("schema").GetRawText())!.AsObject();
        var field = TreeField(schema);
        field["title"] = "Классификатор";
        schema["typstRenders"] = JsonNode.Parse("""[{"name":"Вариант","fnName":"group","block":"#let group = it => it"}]""");
        using var saved = await editor.PutAsJsonAsync(typeUrl + "/schema", new { schema = schema.ToJsonString() });
        saved.EnsureSuccessStatusCode();

        var manifest = (await ExportTestManifestAsync(backupScope)).Deserialize<BackupManifest>()!;
        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
        var restored = await ImportManifestZipAsync(manifest);
        Assert.True(restored.Success, string.Join("\n", restored.Warnings));

        field["moduleTitle"] = "Подмена защищённой подписи";
        var tampered = manifest with { DocumentTypes = [.. manifest.DocumentTypes.Select(type =>
            type.Id == ClassificationTrees.GroupTypeId
                ? type with { Schema = JsonSerializer.SerializeToElement(schema) }
                : type)] };
        var refusal = await ImportManifestZipAsync(tampered);
        Assert.False(refusal.Success);
        Assert.Contains(refusal.Warnings, warning => warning.Contains("должно совпадать с объявлением ядра"));

        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var type = await db.DocumentTypes.SingleAsync(type => type.Id == ClassificationTrees.GroupTypeId);
        Assert.Equal("Классификатор", TreeField(JsonNode.Parse(type.Schema.RootElement.GetRawText())!)["title"]!.GetValue<string>());
        Assert.Equal("group", Assert.Single(type.Schema.RootElement.GetProperty("typstRenders").EnumerateArray())
            .GetProperty("fnName").GetString());

        static JsonNode TreeField(JsonNode definition) => definition["fields"]!.AsArray()
            .Single(item => item!["key"]!.GetValue<string>() == ClassificationTrees.TreeKey)!;
    }

    [Fact]
    public async Task BackupManifest_TypedClassification_MergesTreeCodesWithoutChangingLocalSpelling()
    {
        var parent = ClassificationGroupRows.Create("Equipment", "Оборудование", null);
        var child = ClassificationGroupRows.Create("Equipment", "Приборы", parent.Id);
        await SeedTreeAsync("Equipment", "Название в копии", parent, child);
        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;

        await fixture.ResetDatabaseAsync();
        var local = ClassificationGroupRows.Create("equipment", "Местная группа", null);
        await SeedTreeAsync("equipment", "Местное название", local);
        for (var attempt = 0; attempt < 2; attempt++)
        {
            var report = await ImportManifestZipAsync(full);
            Assert.True(report.Success, string.Join("\n", report.Warnings));
        }

        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        var rows = await ClassificationGroupRows.ActiveAsync(restored, "equipment", default);
        Assert.Equal(3, rows.Count);
        Assert.Contains(local.Id, rows.Keys);
        Assert.Equal(["Оборудование", "Приборы"], ClassificationGroupRows.Path(rows[child.Id], rows));
        Assert.Empty(await ClassificationGroupRows.ActiveAsync(restored, "Equipment", default));
        var enumeration = await restored.EnumTypes.SingleAsync(row => row.Id == ClassificationTrees.EnumId);
        Assert.Equal(new ClassificationTrees.Option("equipment", "Местное название"),
            Assert.Single(ClassificationTreeEnum.ReadValidatedOptions(enumeration), option => !ClassificationTrees.IsSystem(option.Code)));

        async Task SeedTreeAsync(string code, string label, params DomainObject[] groups)
        {
            await ClassificationSeed.ProjectAsync(fixture);
            using var scope = fixture.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var definition = await db.EnumTypes.SingleAsync(row => row.Id == ClassificationTrees.EnumId);
            definition.Update(definition.Name, definition.Code, definition.Description,
                ClassificationTrees.OptionsJson([.. ClassificationTrees.SystemOptions, new(code, label)]));
            db.DomainObjects.AddRange(groups);
            await db.SaveChangesAsync();
        }
    }

    [Fact]
    public async Task BackupManifest_TypedClassification_RoundTripPreservesAllTreesAndWorkingLinks()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        var seed = new WorkTypeSeed(fixture);
        var (unitType, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(unitType.Id, "м");
        var work = await seed.RecordAsync(workType.Id, "Монтаж", WorkTypeSeed.WorkTypeData("01", "Монтаж", unit));
        var nomenclature = ClassificationGroupRows.Create(ClassificationTrees.Nomenclature, "Кабели", null);
        var workGroup = ClassificationGroupRows.Create(ClassificationTrees.WorkType, "Монтаж", null);
        var custom = ClassificationGroupRows.Create("equipment", "Оборудование", null);
        var customChild = ClassificationGroupRows.Create("equipment", "Приборы", custom.Id);
        var construction = Construction.Create("Стройка", Guid.NewGuid());
        var item = WorkPlanItem.Create(work.Id, construction.Id, null, unit.Id);
        Guid positionId;
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var position = await OnecNomenclatureApiTests.SeedMatchCardAsync(db, "Кабель");
            positionId = position.Id;
            var enumeration = await db.EnumTypes.SingleAsync(row => row.Id == ClassificationTrees.EnumId);
            enumeration.Update(enumeration.Name, enumeration.Code, enumeration.Description,
                ClassificationTrees.OptionsJson([.. ClassificationTrees.SystemOptions, new("equipment", "Техника")]));

            db.DomainObjects.AddRange(nomenclature, workGroup, custom, customChild);
            db.NomenclatureGroupSets.Add(NomenclatureGroupSet.Create(position.Id));
            db.NomenclatureGroupMemberships.Add(NomenclatureGroupMembership.Create(position.Id, nomenclature.Id));
            db.WorkTypeGroupSets.Add(WorkTypeGroupSet.Create(work.Id));
            db.WorkTypeGroupMemberships.Add(WorkTypeGroupMembership.Create(work.Id, workGroup.Id));
            db.Constructions.Add(construction);
            db.WorkPlanItems.Add(item);
            var source = Guid.NewGuid();
            var generation = Guid.NewGuid();
            var node = Guid.NewGuid();
            db.OnecSources.Add(new OnecSource { Id = source, Profile = "unf", CurrentGenerationId = generation });
            db.OnecGenerations.Add(new OnecGeneration { Id = generation, SourceId = source, PublishedAt = DateTimeOffset.UtcNow });
            db.OnecNodes.Add(new OnecNode { GenerationId = generation, RefKey = node });
            db.OnecMatches.Add(new OnecMatch
            {
                SourceId = source, RefKey = node, LocalPositionId = position.Id, Revision = Guid.NewGuid(),
                ChangedBy = Guid.NewGuid(), ChangedAt = DateTimeOffset.UtcNow,
            });
            await db.SaveChangesAsync();
        }

        var full = (await ExportTestManifestAsync(BackupScope.Full)).Deserialize<BackupManifest>()!;
        await fixture.ResetDatabaseAsync();
        var report = await ImportManifestZipAsync(full);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        using var target = fixture.Services.CreateScope();
        var restored = target.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.Equal("Кабель", (await restored.DomainObjects.FindAsync(positionId))!.DisplayName);
        Assert.Equal("Монтаж", (await restored.DomainObjects.FindAsync(work.Id))!.DisplayName);
        Assert.Equal(positionId, await restored.OnecMatches.Select(match => match.LocalPositionId).SingleAsync());
        Assert.Equal(work.Id, (await restored.WorkPlanItems.FindAsync(item.Id))!.WorkTypeId);
        Assert.Equal(nomenclature.Id, (await restored.NomenclatureGroupMemberships.SingleAsync()).GroupId);
        Assert.Equal(workGroup.Id, (await restored.WorkTypeGroupMemberships.SingleAsync()).GroupId);
        var rows = await ClassificationGroupRows.ActiveAsync(restored, "equipment", default);
        Assert.Equal(["Оборудование", "Приборы"], ClassificationGroupRows.Path(rows[customChild.Id], rows));

        var oldGroup = Guid.NewGuid();
        var legacy = full with
        {
            DocumentTypes = [.. full.DocumentTypes.Where(type => type.Id != ClassificationTrees.GroupTypeId)],
            EnumTypes = [.. full.EnumTypes!.Where(type => type.Id != ClassificationTrees.EnumId)],
            CommonDataEntries = [.. full.CommonDataEntries.Where(entry => entry.CompositeTypeId != ClassificationTrees.GroupTypeId)],
            NomenclatureGroups = new([new(oldGroup, "Прежняя группа", null, false)], [new(positionId)], [new(positionId, oldGroup)]),
            WorkTypeGroups = new([], [], []),
        };
        var legacyReport = await ImportManifestZipAsync(legacy);
        Assert.True(legacyReport.Success, string.Join("\n", legacyReport.Warnings));
        Assert.Contains(legacyReport.Warnings, warning => warning.Contains("пропущены группы и назначения прежнего формата"));
        Assert.Equal(nomenclature.Id, (await restored.NomenclatureGroupMemberships.AsNoTracking().SingleAsync()).GroupId);
        Assert.Equal(2, await restored.InTree("equipment").CountAsync());

        var idCollision = full with { CommonDataEntries = [.. full.CommonDataEntries.Select(entry => entry.Id == custom.Id
            ? entry with { Id = positionId } : entry)] };
        Assert.False((await ImportManifestZipAsync(idCollision)).Success);

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, "core.nomenclature.edit");
        var address = $"/api/nomenclature/{positionId}/groups";
        var assignment = await editor.GetFromJsonAsync<JsonElement>(address);
        using var wrongTree = new HttpRequestMessage(HttpMethod.Put, address)
        {
            Content = JsonContent.Create(new { groupIds = new[] { workGroup.Id, custom.Id } }),
        };
        wrongTree.Headers.TryAddWithoutValidation("If-Match", assignment.GetProperty("version").GetString());
        using var refused = await editor.SendAsync(wrongTree);
        Assert.Equal(System.Net.HttpStatusCode.BadRequest, refused.StatusCode);

        await restored.NomenclatureGroupMemberships.ExecuteDeleteAsync();
        var archiving = full with
        {
            CommonDataEntries = [.. full.CommonDataEntries.Select(entry => entry.Id == nomenclature.Id
                ? entry with { ArchivedAt = DateTimeOffset.UtcNow } : entry)],
            NomenclatureGroups = full.NomenclatureGroups! with { Memberships = [] },
        };
        using var assign = new HttpRequestMessage(HttpMethod.Put, address)
        {
            Content = JsonContent.Create(new { groupIds = new[] { nomenclature.Id } }),
        };
        assign.Headers.TryAddWithoutValidation("If-Match", assignment.GetProperty("version").GetString());
        var import = ImportManifestZipAsync(archiving);
        var write = editor.SendAsync(assign);
        await Task.WhenAll(import, write);
        using var assignmentResponse = await write;
        Assert.NotEqual((await import).Success, assignmentResponse.IsSuccessStatusCode);
        var group = await restored.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == nomenclature.Id);
        Assert.NotEqual(group.IsArchived, await restored.NomenclatureGroupMemberships.AnyAsync());
    }
}
