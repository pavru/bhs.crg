using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Api.Modules;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.DataSets;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

public sealed partial class UnitCatalogWriteTests
{
    private const string OldKey = "КраткоеИмя";
    private const string NewKey = "Обозначение";
    private const string OnecSchema = """
        {"fields":[{"key":"КлючВ1С","type":"string","origin":"module","locked":true}]}
        """;
    private const string OldMapping = """{"КраткоеИмя":"A"}""";
    private const string NewMapping = """{"Обозначение":"A"}""";

    [Theory]
    [InlineData("root")]
    [InlineData("projected")]
    [InlineData("subtype")]
    [InlineData("ancestor")]
    public async Task SchemaEditorRequiresSubjectPermissionBeforeSavingAndMigrating(string level)
    {
        await fixture.ResetDatabaseAsync();
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ancestor = Type("OrdinaryAncestor", schema: Schema(OldKey, containsOnec: false));
        var projected = level == "projected";
        if (projected) await scope.ServiceProvider.ProjectModuleTypesAsync();
        var root = projected ? await db.DocumentTypes.SingleAsync(type => type.Code == CoreRecordTypes.UnitCode)
            : Type(CoreRecordTypes.UnitCode, level == "ancestor" ? ancestor.Id : null,
                level == "root" ? Schema(OldKey, containsOnec: true) : OnecSchema, SchemaEditLevel.Extendable);
        Assert.Equal(SchemaEditLevel.Extendable, root.EditLevel);
        var basis = projected ? root.Schema.RootElement.GetRawText() : null;
        if (projected) root.UpdateSchema(JsonDocument.Parse(Schema(OldKey, containsOnec: true, basis: basis)));
        var child = Type("UnitSubtype", root.Id, level == "subtype" ? Schema(OldKey, containsOnec: false) : EmptySchema);
        var target = level == "subtype" ? child : level == "ancestor" ? ancestor : root;
        var card = Card(child.Id, """{"КраткоеИмя":"м","КлючВ1С":"unit"}""");
        var outside = Type("IndependentType", schema: Schema(OldKey, containsOnec: false));
        var outsideCard = Card(outside.Id, """{"КраткоеИмя":"произвольное"}""");
        var file = DataSetFile.Create("Сокращения", DataSetFormat.Csv, "test/units.csv", CatalogScope.System, null);
        var source = file.AddSource("Сокращения", "Сокращения", "{}", 0);
        var binding = DataSetBinding.For(card.Id, source.Id, null, OldMapping);
        var template = DataSetBindingTemplate.Create(child.Id, "Импорт единиц", null, OldMapping);
        if (!projected) db.Add(root);
        db.AddRange(ancestor, child, card, outside, outsideCard, file, binding, template);
        await db.SaveChangesAsync();

        using var edit = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var allowed = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, CorePermissions.UnitsEdit);
        using var subjectOnly = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.UnitsEdit);
        var route = $"{Types}/{target.Id}";
        var hasOnec = target.Id == root.Id;
        const string additionalField = "Подсказка";
        var draft = Schema(NewKey, hasOnec, additionalKey: additionalField, basis: basis);
        var rename = new[] { new FieldKeyRename(OldKey, NewKey) };
        var migration = new { oldKey = OldKey, newKey = NewKey };

        (await edit.PutAsJsonAsync(route + "/schema", new
        {
            schema = Schema(OldKey, hasOnec, title: "Новая подпись", additionalKey: additionalField, basis: basis),
        })).EnsureSuccessStatusCode();
        var before = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == target.Id);
        var keepOldKey = Schema(OldKey, hasOnec, additionalKey: NewKey, basis: basis);
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PutAsJsonAsync(route + "/schema",
            new { schema = keepOldKey, fieldKeyRenames = rename })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PutAsJsonAsync(route + "/schema",
            new { schema = draft, fieldKeyRenames = rename })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PutAsJsonAsync(route + "/schema", new { schema = draft })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PostAsJsonAsync(route + "/migrate-field-key", migration)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await subjectOnly.PostAsJsonAsync(route + "/migrate-field-key", migration)).StatusCode);
        var unchanged = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == target.Id);
        Assert.True(JsonElement.DeepEquals(before.Schema.RootElement, unchanged.Schema.RootElement));
        await AssertPayloadAsync(OldKey, "м", OldMapping);

        // Первая команда сохраняет схему, подтверждение в редакторе отправляет отдельную команду.
        (await allowed.PutAsJsonAsync(route + "/schema", new { schema = draft, fieldKeyRenames = rename })).EnsureSuccessStatusCode();
        using var expectedSchema = JsonDocument.Parse(draft);
        var savedType = await db.DocumentTypes.AsNoTracking().SingleAsync(type => type.Id == target.Id);
        Assert.True(JsonElement.DeepEquals(expectedSchema.RootElement, savedType.Schema.RootElement));
        using var moved = await allowed.PostAsJsonAsync(route + "/migrate-field-key", migration);
        moved.EnsureSuccessStatusCode();
        var counts = await moved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((1, 1, 1), (counts.GetProperty("migrated").GetInt32(), counts.GetProperty("bindings").GetInt32(),
            counts.GetProperty("templates").GetInt32()));
        using var retry = await allowed.PostAsJsonAsync(route + "/migrate-field-key", migration);
        retry.EnsureSuccessStatusCode();
        var repeated = await retry.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal((0, 0, 0), (repeated.GetProperty("migrated").GetInt32(), repeated.GetProperty("bindings").GetInt32(),
            repeated.GetProperty("templates").GetInt32()));
        await AssertPayloadAsync(NewKey, "м", NewMapping);

        var onec = new { oldKey = CoreRecordTypes.OnecKey, newKey = NewKey };
        Assert.Equal(HttpStatusCode.Conflict,
            (await allowed.PostAsJsonAsync($"{Types}/{child.Id}/migrate-field-key", onec)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await allowed.PutAsJsonAsync($"{Types}/{root.Id}/schema", new { schema = EmptySchema })).StatusCode);
        await AssertPayloadAsync(NewKey, "м", NewMapping);

        (await edit.PutAsJsonAsync($"{Types}/{outside.Id}/schema",
            new { schema = Schema(NewKey, containsOnec: false), fieldKeyRenames = rename })).EnsureSuccessStatusCode();
        (await edit.PostAsJsonAsync($"{Types}/{outside.Id}/migrate-field-key", migration)).EnsureSuccessStatusCode();
        var other = await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == outsideCard.Id);
        Assert.Equal("произвольное", other.Data.RootElement.GetProperty(NewKey).GetString());

        async Task AssertPayloadAsync(string key, string value, string mapping)
        {
            var saved = await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == card.Id);
            Assert.Equal(value, saved.Data.RootElement.GetProperty(key).GetString());
            Assert.False(saved.Data.RootElement.TryGetProperty(key == OldKey ? NewKey : OldKey, out _));
            Assert.Equal("unit", saved.Data.RootElement.GetProperty(CoreRecordTypes.OnecKey).GetString());
            using var expected = JsonDocument.Parse(mapping);
            using var actualBinding = JsonDocument.Parse(await db.DataSetBindings.Where(row => row.Id == binding.Id)
                .Select(row => row.Mapping).SingleAsync());
            using var actualTemplate = JsonDocument.Parse(await db.DataSetBindingTemplates.Where(row => row.Id == template.Id)
                .Select(row => row.ColumnMappings).SingleAsync());
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actualBinding.RootElement));
            Assert.True(JsonElement.DeepEquals(expected.RootElement, actualTemplate.RootElement));
        }
    }

    [Theory]
    [InlineData(31, HttpStatusCode.Forbidden)]
    [InlineData(32, HttpStatusCode.OK)]
    public async Task AncestorRenameUsesTheSameBoundaryAsMigration(int depth, HttpStatusCode expected)
    {
        await fixture.ResetDatabaseAsync();
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var ancestor = Type("OrdinaryAncestor", schema: Schema(OldKey, containsOnec: false));
        var parent = ancestor;
        db.Add(ancestor);
        for (var level = 1; level < depth; level++)
        {
            parent = Type($"OrdinaryLevel{level}", parent.Id);
            db.Add(parent);
        }
        var unit = Type(CoreRecordTypes.UnitCode, parent.Id, """
            {"fields":[{"key":"КлючВ1С","type":"string","origin":"module","locked":true}],
             "excludedFields":["КраткоеИмя","Обозначение"]}
            """, SchemaEditLevel.Extendable);
        var ordinary = Card(ancestor.Id, """{"КраткоеИмя":"обычная запись"}""");
        var unitCard = Card(unit.Id, """{"КлючВ1С":"unit","КраткоеИмя":"прежнее значение"}""");
        db.AddRange(unit, ordinary, unitCard);
        await db.SaveChangesAsync();

        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var route = $"{Types}/{ancestor.Id}";
        using var saved = await editor.PutAsJsonAsync(route + "/schema", new
        {
            schema = Schema(NewKey, containsOnec: false),
            fieldKeyRenames = new[] { new FieldKeyRename(OldKey, NewKey) },
        });
        Assert.Equal(expected, saved.StatusCode);
        using var migration = await editor.PostAsJsonAsync(route + "/migrate-field-key", new { oldKey = OldKey, newKey = NewKey });
        Assert.Equal(expected, migration.StatusCode);
        var moved = await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == ordinary.Id);
        Assert.Equal("обычная запись", moved.Data.RootElement.GetProperty(expected == HttpStatusCode.OK ? NewKey : OldKey).GetString());

        using var allowed = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, CorePermissions.UnitsEdit);
        using var protectedKey = await allowed.PostAsJsonAsync($"{Types}/{unit.Id}/migrate-field-key",
            new { oldKey = CoreRecordTypes.OnecKey, newKey = NewKey });
        Assert.Equal(HttpStatusCode.Conflict, protectedKey.StatusCode);
        var unchanged = await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == unitCard.Id);
        Assert.True(JsonElement.DeepEquals(unitCard.Data.RootElement, unchanged.Data.RootElement));
    }

    [Fact]
    public async Task MixedAuditBatchChecksLockedRecordTypesBeforeApplyingAnyFix()
    {
        await fixture.ResetDatabaseAsync();
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await scope.ServiceProvider.ProjectModuleTypesAsync();
        var root = await db.DocumentTypes.SingleAsync(type => type.Code == CoreRecordTypes.UnitCode);
        var child = Type("UnitSubtype", root.Id);
        var otherType = Type("OrdinaryAuditType");
        var unit = Card(child.Id, """{"КлючВ1С":"unit","СтарыйРеквизит":"лишнее"}""");
        var ordinary = Card(otherType.Id, """{"СтарыйРеквизит":"лишнее"}""");
        db.AddRange(child, otherType, unit, ordinary);
        await db.SaveChangesAsync();

        using var edit = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var allowed = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit, CorePermissions.UnitsEdit);
        var route = $"{Types}/{otherType.Id}/audit/apply";
        var fixes = new[]
        {
            new AuditFix(ordinary.Id, "remove", Extra),
            new AuditFix(unit.Id, "remove", Extra),
            new AuditFix(unit.Id, "remove", CoreRecordTypes.OnecKey),
        };
        Assert.Equal(HttpStatusCode.Forbidden, (await edit.PostAsJsonAsync(route, new { fixes })).StatusCode);
        Assert.True((await ReadAsync(unit.Id)).TryGetProperty(Extra, out _));
        Assert.True((await ReadAsync(ordinary.Id)).TryGetProperty(Extra, out _));

        using var applied = await allowed.PostAsJsonAsync(route, new { fixes });
        applied.EnsureSuccessStatusCode();
        var result = (await applied.Content.ReadFromJsonAsync<ApplyAuditFixesResult>())!;
        Assert.Equal(2, result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.False((await ReadAsync(ordinary.Id)).TryGetProperty(Extra, out _));
        var saved = await ReadAsync(unit.Id);
        Assert.False(saved.TryGetProperty(Extra, out _));
        Assert.Equal("unit", saved.GetProperty(CoreRecordTypes.OnecKey).GetString());

        async Task<JsonElement> ReadAsync(Guid id) =>
            (await db.DomainObjects.AsNoTracking().SingleAsync(row => row.Id == id)).Data.RootElement;
    }

    private static string Schema(string key, bool containsOnec, string title = "Название", string? additionalKey = null,
        string? basis = null)
    {
        var schema = System.Text.Json.Nodes.JsonNode.Parse(basis ?? (containsOnec ? OnecSchema : EmptySchema))!;
        var fields = schema["fields"]!.AsArray();
        fields.Add(JsonSerializer.SerializeToNode(new { key, type = "string", title }));
        if (additionalKey is not null)
            fields.Add(JsonSerializer.SerializeToNode(new { key = additionalKey, type = "string" }));
        return schema.ToJsonString();
    }
}
