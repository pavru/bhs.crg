using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Common;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.Extensions.DependencyInjection;
using Npgsql;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed partial class SystemCatalogDefinitionTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string EmptySchema = """{"fields":[]}""";
    private const string LegacyExclusion = """{"fields":[],"excludedFields":["КлючВ1С"]}""";
    private const string CatalogSchema = """
        {"tags":["role.nomenclature"],"fields":[
          {"key":"КлючВ1С","title":"Ключ в 1С","type":"string","origin":"module","locked":true},
          {"key":"Артикул","type":"string","origin":"module"},
          {"key":"Заметка","type":"string"}
        ]}
        """;

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    private async Task<DocumentType> SeedTypeAsync(string code, string schema, Guid? parentId = null,
        SchemaEditLevel level = SchemaEditLevel.Open)
    {
        using var scope = fixture.Services.CreateScope();
        var types = scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>();
        var type = DocumentType.Create(code, code, DocumentTypeKind.Composite, parentId,
            JsonDocument.Parse(schema), TypeOwner.Core, TypeVisibility.Shared, editLevel: level);
        await types.AddAsync(type);
        await types.SaveChangesAsync();
        return type;
    }

    private Task<DocumentType> SeedCatalogAsync() =>
        SeedTypeAsync(CoreRecordTypes.NomenclatureCode, CatalogSchema, level: SchemaEditLevel.Extendable);

    private async Task<DocumentType> SeedEmployeeAsync()
    {
        await SeedTypeAsync(CoreRecordTypes.PersonCode, """{"fields":[]}""");
        using var scope = fixture.Services.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IMediator>().Send(
            new ProjectModuleTypeCommand(CoreRecordTypes.Employee)))!;
    }

    [Fact]
    public async Task DefinitionMetadataAndSchemaWritesAgreeAcrossAncestors()
    {
        var root = await SeedCatalogAsync();
        var parent = await SeedTypeAsync("CatalogParent", EmptySchema, root.Id);
        var child = await SeedTypeAsync("CatalogChild", LegacyExclusion, parent.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var url = $"/api/document-types/{child.Id}";
        var rootUrl = $"/api/document-types/{root.Id}";
        var rootView = await editor.GetFromJsonAsync<JsonElement>(rootUrl);
        Assert.True(rootView.GetProperty("isSystemManaged").GetBoolean());
        Assert.Equal(FunctionalTag.RoleNomenclature, Assert.Single(Keys(rootView, "protectedTypeTags")));
        var all = await editor.GetFromJsonAsync<JsonElement[]>("/api/document-types?kind=Composite");
        var childView = Assert.Single(all!, type => type.GetProperty("id").GetGuid() == child.Id);
        Assert.Equal(new[] { "Артикул", CoreRecordTypes.OnecKey },
            Keys(childView, "protectedInheritedFieldKeys").Order(StringComparer.Ordinal).ToArray());

        // Старое исключение можно снять, одновременно скрыв обычное поле.
        using var restored = await editor.PutAsJsonAsync(url + "/schema", new { schema = """{"fields":[],"excludedFields":["Заметка"]}""" });
        restored.EnsureSuccessStatusCode();
        var saved = await restored.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(Keys(childView, "protectedInheritedFieldKeys"), Keys(saved, "protectedInheritedFieldKeys"));
        Assert.Equal("Заметка", Assert.Single(Keys(saved.GetProperty("schema"), "excludedFields")));
        using var hidden = await editor.PutAsJsonAsync(url + "/schema", new { schema = """{"fields":[],"excludedFields":["Артикул"]}""" });
        Assert.Equal(HttpStatusCode.Conflict, hidden.StatusCode);
        using var shadow = await editor.PutAsJsonAsync(url + "/schema", new { schema = """{"fields":[{"key":"Артикул","type":"string"}]}""" });
        Assert.Equal(HttpStatusCode.Conflict, shadow.StatusCode);

        using var removeRole = await editor.PutAsJsonAsync(rootUrl + "/schema",
            new { schema = CatalogSchema.Replace("\"role.nomenclature\"", "", StringComparison.Ordinal) });
        Assert.Equal(HttpStatusCode.Conflict, removeRole.StatusCode);
        var roleError = await removeRole.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("Роль системного справочника", roleError.GetProperty("error").GetString());
        using var removeKey = await editor.PutAsJsonAsync(rootUrl + "/schema", new { schema = """{"tags":["role.nomenclature"],"fields":[]}""" });
        Assert.Equal(HttpStatusCode.Conflict, removeKey.StatusCode);
        foreach (var protectedKey in new[] { CoreRecordTypes.OnecKey, "Артикул" })
        {
            using var migrate = await editor.PostAsJsonAsync(url + "/migrate-field-key", new { oldKey = protectedKey, newKey = "МойКлюч" });
            Assert.Equal(HttpStatusCode.Conflict, migrate.StatusCode);
        }
        var extended = JsonSerializer.Serialize(new
        {
            tags = new[] { FunctionalTag.RoleNomenclature },
            fields = root.Schema.RootElement.GetProperty("fields").EnumerateArray()
                .Append(JsonSerializer.SerializeToElement(new { key = "Примечание", type = "string" })),
        });
        using var extension = await editor.PutAsJsonAsync(rootUrl + "/schema", new { schema = extended });
        extension.EnsureSuccessStatusCode();
        var persisted = await editor.GetFromJsonAsync<JsonElement>(rootUrl);
        Assert.Contains(persisted.GetProperty("schema").GetProperty("fields").EnumerateArray(),
            field => field.GetProperty("key").GetString() == "Примечание");
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LegacyExclusionsCanBeRestoredOnBothLevels(bool parentFirst)
    {
        var root = await SeedCatalogAsync();
        var parent = await SeedTypeAsync("CatalogParent", LegacyExclusion, root.Id);
        var child = await SeedTypeAsync("CatalogChild", LegacyExclusion, parent.Id);
        var other = await SeedTypeAsync("OtherSubtype", EmptySchema, parent.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);

        // Отсутствие поля из-за прежней схемы родителя не разрешает добавить ещё одно исключение.
        using var newExclusion = await editor.PutAsJsonAsync($"/api/document-types/{other.Id}/schema", new { schema = LegacyExclusion });
        Assert.Equal(HttpStatusCode.Conflict, newExclusion.StatusCode);

        foreach (var type in parentFirst ? new[] { parent, child } : [child, parent])
        {
            var route = $"/api/document-types/{type.Id}";
            using var response = await editor.PutAsJsonAsync(route + "/schema", new { schema = EmptySchema });
            response.EnsureSuccessStatusCode();
            var saved = await editor.GetFromJsonAsync<JsonElement>(route);
            Assert.False(saved.GetProperty("schema").TryGetProperty("excludedFields", out _));
        }
        using var scope = fixture.Services.CreateScope();
        var all = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var byId = all.ToDictionary(type => type.Id);
        Assert.True(DocumentTypeSchemaReader.Field(parent.Id, CoreRecordTypes.OnecKey, byId)?.Locked);
        Assert.True(DocumentTypeSchemaReader.Field(child.Id, CoreRecordTypes.OnecKey, byId)?.Locked);
    }

    [Fact]
    public async Task LegacyLocalArticleCanBeKeptOrRemovedButItsTypeCannotChange()
    {
        var root = await SeedCatalogAsync();
        var parent = await SeedTypeAsync("LegacyArticle", """
            {"fields":[{"key":"Артикул","type":"string","title":"Старый артикул"}],"excludedFields":["КлючВ1С"]}
            """, root.Id);
        var child = await SeedTypeAsync("ArticleSubtype", EmptySchema, parent.Id);
        var record = await SeedRecordAsync(child, """{"Артикул":"A-7"}""");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var route = $"/api/document-types/{parent.Id}/schema";

        using var change = await editor.PutAsJsonAsync(route, new { schema = """
            {"fields":[{"key":"Артикул","type":"number","title":"Старый артикул"}],"excludedFields":["КлючВ1С"]}
            """ });
        Assert.Equal(HttpStatusCode.Conflict, change.StatusCode);
        var error = await change.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("Артикул", error.GetProperty("error").GetString());
        var audit = (await editor.GetFromJsonAsync<DocumentTypeAuditReport>($"/api/document-types/{child.Id}/audit"))!;
        Assert.DoesNotContain(audit.Findings, finding => finding.InstanceId == record.Id && finding.Path == "Артикул");

        // Снимаем другое старое исключение без правки артикула. Порядок свойств в JSON может отличаться.
        using var keep = await editor.PutAsJsonAsync(route, new { schema = """
            {"fields":[{"type":"string","title":"Старый артикул","key":"Артикул"}]}
            """ });
        keep.EnsureSuccessStatusCode();
        using var restore = await editor.PutAsJsonAsync(route, new { schema = EmptySchema });
        restore.EnsureSuccessStatusCode();

        using var scope = fixture.Services.CreateScope();
        var types = await scope.ServiceProvider.GetRequiredService<IRepository<DocumentType>>().GetAllAsync();
        var byId = types.ToDictionary(type => type.Id);
        Assert.Empty(DocumentTypeSchemaReader.OwnFields(byId[parent.Id].Schema));
        Assert.Equal("string", DocumentTypeSchemaReader.Field(child.Id, "Артикул", byId)?.Type);
        Assert.True(DocumentTypeSchemaReader.Field(child.Id, CoreRecordTypes.OnecKey, byId)?.Locked);
    }

    [Fact]
    public async Task EditorCanRestoreOnecKeyWithExactProtectedLocalArticleJson()
    {
        const string local = """{"key":"Комментарий","type":"string","title":"Комментарий","required":false}""";
        var root = await SeedCatalogAsync();
        var child = await SeedTypeAsync("LegacyNumericArticle", $$"""
            {"fields":[{{local}},{"key":"Артикул","type":"number","title":"Старый артикул","defaultValue":9007199254740993}],
            "excludedFields":["КлючВ1С"]}
            """, root.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var route = $"/api/document-types/{child.Id}";
        var view = await editor.GetFromJsonAsync<JsonElement>(route);
        var types = await editor.GetFromJsonAsync<JsonElement>("/api/document-types");
        var listed = Assert.Single(types.EnumerateArray(), type => type.GetProperty("id").GetGuid() == child.Id);
        var declarations = view.GetProperty("protectedLocalFieldJson");
        Assert.False(declarations.TryGetProperty("0", out _));
        var article = declarations.GetProperty("1").GetString()!;
        Assert.Equal(article, listed.GetProperty("protectedLocalFieldJson").GetProperty("1").GetString());
        Assert.Contains("9007199254740993", article);

        var changed = article.Replace("\"number\"", "\"string\"", StringComparison.Ordinal);
        using var changedType = await editor.PutAsJsonAsync(route + "/schema", new { schema = $$"""{"fields":[{{local}},{{changed}}]}""" });
        Assert.Equal(HttpStatusCode.Conflict, changedType.StatusCode);

        var rounded = article.Replace("9007199254740993", "9007199254740992", StringComparison.Ordinal);
        using var roundedValue = await editor.PutAsJsonAsync(route + "/schema", new { schema = $$"""{"fields":[{{local}},{{rounded}}]}""" });
        Assert.Equal(HttpStatusCode.Conflict, roundedValue.StatusCode);

        using var keep = await editor.PutAsJsonAsync(route + "/schema", new { schema = $$"""{"fields":[{{local}},{{article}}]}""" });
        Assert.Equal(HttpStatusCode.OK, keep.StatusCode);
        var saved = await keep.Content.ReadFromJsonAsync<JsonElement>();
        var schema = saved.GetProperty("schema");
        Assert.False(schema.TryGetProperty("excludedFields", out _));
        Assert.Equal(9007199254740993L, schema.GetProperty("fields")[1].GetProperty("defaultValue").GetInt64());
    }

    [Theory]
    [InlineData("role.nomenclature")]
    [InlineData("role.nomenclature:1")]
    public async Task EmployeeCanReleaseAnIncorrectlyAssignedNomenclatureRole(string tag)
    {
        var employee = await SeedEmployeeAsync();
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var route = $"/api/document-types/{employee.Id}";
        var original = employee.Schema.RootElement.GetRawText();
        var mistaken = JsonNode.Parse(original)!.AsObject();
        mistaken["tags"] = new JsonArray(tag);
        using var assigned = await editor.PutAsJsonAsync(route + "/schema", new { schema = mistaken.ToJsonString() });
        assigned.EnsureSuccessStatusCode();
        var view = await editor.GetFromJsonAsync<JsonElement>(route);
        Assert.Empty(Keys(view, "protectedTypeTags"));
        Assert.Contains(tag, Keys(view.GetProperty("schema"), "tags"));

        using var released = await editor.PutAsJsonAsync(route + "/schema", new { schema = original });
        released.EnsureSuccessStatusCode();
        var catalog = await SeedTypeAsync(CoreRecordTypes.NomenclatureCode,
            CatalogSchema.Replace("\"role.nomenclature\"", "", StringComparison.Ordinal), level: SchemaEditLevel.Extendable);
        using var reassigned = await editor.PutAsJsonAsync($"/api/document-types/{catalog.Id}/schema", new { schema = CatalogSchema });
        reassigned.EnsureSuccessStatusCode();
        var catalogView = await reassigned.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(FunctionalTag.RoleNomenclature, Assert.Single(Keys(catalogView, "protectedTypeTags")));
    }

    [Fact]
    public async Task OpenEmployeeSubtypeCanExcludeAndRestoreTheLockedAccountField()
    {
        var employee = await SeedEmployeeAsync();
        var child = await SeedTypeAsync("EmployeeSubtype", """{"fields":[]}""", employee.Id);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var url = $"/api/document-types/{child.Id}";
        var view = await editor.GetFromJsonAsync<JsonElement>(url);
        Assert.Empty(Keys(view, "protectedInheritedFieldKeys"));
        foreach (var excluded in new[] { new[] { "УчётнаяЗапись" }, Array.Empty<string>() })
        {
            var schema = JsonSerializer.Serialize(new { fields = Array.Empty<object>(), excludedFields = excluded });
            using var response = await editor.PutAsJsonAsync(url + "/schema", new { schema });
            response.EnsureSuccessStatusCode();
            var saved = await editor.GetFromJsonAsync<JsonElement>(url);
            Assert.Equal(excluded, Keys(saved.GetProperty("schema"), "excludedFields"));
        }
    }

    [Theory]
    [InlineData("remove", false, false)]
    [InlineData("rename", false, false)]
    [InlineData("coerce", false, false)]
    [InlineData("remove", true, false)]
    [InlineData("rename", true, false)]
    [InlineData("coerce", true, false)]
    [InlineData("remove", true, true)]
    [InlineData("rename", true, true)]
    [InlineData("coerce", true, true)]
    public async Task AuditProtectsOnecKeyWhileApplyingOtherFixes(string action, bool subtype, bool legacyExcluded)
    {
        var root = await SeedCatalogAsync();
        var type = subtype ? await SeedTypeAsync("AuditSubtype", legacyExcluded ? LegacyExclusion : EmptySchema, root.Id) : root;
        var record = await SeedRecordAsync(type, """{"КлючВ1С":42,"Устарело":"можно убрать"}""");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var report = (await editor.GetFromJsonAsync<DocumentTypeAuditReport>($"/api/document-types/{type.Id}/audit"))!;
        Assert.Contains(report.Findings, finding => finding.InstanceId == record.Id && finding.Path == CoreRecordTypes.OnecKey
            && finding.Code == (legacyExcluded ? SchemaDataAuditor.OrphanKey : SchemaDataAuditor.ValueType));
        var result = await ApplyAuditAsync(editor, type, new(record.Id, action, CoreRecordTypes.OnecKey, "ПрежнийКлюч"),
            new(record.Id, "remove", "Устарело"));
        Assert.Equal(1, result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.Contains(legacyExcluded && action == "coerce" ? "не найдено" : "заперто", result.Outcomes[0].Reason);
        var saved = await ReadRecordAsync(record.Id);
        Assert.Equal(42, saved.GetProperty(CoreRecordTypes.OnecKey).GetInt32());
        Assert.False(saved.TryGetProperty("Устарело", out _));
        Assert.False(saved.TryGetProperty("ПрежнийКлюч", out _));
    }

    [Theory]
    [InlineData(31, "remove")]
    [InlineData(31, "rename")]
    [InlineData(32, "remove")]
    [InlineData(32, "rename")]
    public async Task AuditProtectsExcludedOnecKeyAcrossTheSchemaDepthLimit(int depth, string action)
    {
        var type = await SeedCatalogAsync();
        for (var level = 1; level <= depth; level++)
            type = await SeedTypeAsync($"CatalogSubtype{level}", level == depth ? LegacyExclusion : EmptySchema, type.Id);
        var record = await SeedRecordAsync(type, """{"КлючВ1С":"external-key","Устарело":1}""");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var route = $"/api/document-types/{type.Id}";
        var view = await editor.GetFromJsonAsync<JsonElement>(route);
        Assert.Contains(CoreRecordTypes.OnecKey, Keys(view, "protectedInheritedFieldKeys"));
        var report = (await editor.GetFromJsonAsync<DocumentTypeAuditReport>(route + "/audit"))!;
        Assert.Contains(report.Findings, finding => finding.InstanceId == record.Id && finding.Path == CoreRecordTypes.OnecKey
            && finding.Code == SchemaDataAuditor.OrphanKey);

        var result = await ApplyAuditAsync(editor, type, new(record.Id, action, CoreRecordTypes.OnecKey, "ПрежнийКлюч"),
            new(record.Id, "remove", "Устарело"));
        Assert.Equal(1, result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.Contains("заперто", result.Outcomes[0].Reason);
        var saved = await ReadRecordAsync(record.Id);
        Assert.Equal("external-key", saved.GetProperty(CoreRecordTypes.OnecKey).GetString());
        Assert.False(saved.TryGetProperty("ПрежнийКлюч", out _));
        Assert.False(saved.TryGetProperty("Устарело", out _));
    }

    [Fact]
    public async Task AuditUsesParentSavedWhileWaitingForTheRecord()
    {
        var root = await SeedCatalogAsync();
        var parent = await SeedTypeAsync("MovableParent", EmptySchema);
        var type = await SeedTypeAsync("MovedSubtype", EmptySchema, parent.Id);
        var record = await SeedRecordAsync(type, """{"КлючВ1С":"external-key","Устарело":1}""");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        using var otherEditor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var locker = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await locker.OpenAsync(deadline.Token);
        await using var tx = await locker.BeginTransactionAsync(deadline.Token);
        await using var lockRecord = new NpgsqlCommand(
            """SELECT "Id" FROM domain_objects WHERE "Id" = @id FOR NO KEY UPDATE""", locker, tx);
        lockRecord.Parameters.AddWithValue("id", record.Id);
        Assert.Equal(record.Id, await lockRecord.ExecuteScalarAsync(deadline.Token));
        var audit = ApplyAuditAsync(editor, type, new(record.Id, "remove", CoreRecordTypes.OnecKey),
            new(record.Id, "remove", "Устарело"));

        await using var observer = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await observer.OpenAsync(deadline.Token);
        await using var isWaiting = new NpgsqlCommand(
            "SELECT EXISTS (SELECT 1 FROM pg_stat_activity WHERE @blocker = ANY(pg_blocking_pids(pid)) AND query LIKE '%FOR NO KEY UPDATE%')",
            observer);
        isWaiting.Parameters.AddWithValue("blocker", locker.ProcessID);
        while (!((bool)(await isWaiting.ExecuteScalarAsync(deadline.Token))!))
            await Task.Delay(TimeSpan.FromMilliseconds(25), deadline.Token);

        using var reparent = await otherEditor.PutAsJsonAsync($"/api/document-types/{parent.Id}",
            new { parent.Name, parent.Code, parentId = root.Id }, deadline.Token);
        reparent.EnsureSuccessStatusCode();
        await tx.CommitAsync(deadline.Token);

        var result = await audit.WaitAsync(deadline.Token);
        Assert.Equal(1, result.Applied);
        Assert.Equal(1, result.Skipped);
        Assert.Contains("заперто", result.Outcomes[0].Reason);
        var saved = await ReadRecordAsync(record.Id);
        Assert.Equal("external-key", saved.GetProperty(CoreRecordTypes.OnecKey).GetString());
        Assert.False(saved.TryGetProperty("Устарело", out _));
    }

    [Fact]
    public async Task AuditCanRetryAfterAConcurrentDefinitionWrite()
    {
        var type = await SeedCatalogAsync();
        var record = await SeedRecordAsync(type, """{"КлючВ1С":"external-key","Устарело":1}""");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var fixes = new AuditFix[] { new(record.Id, "remove", CoreRecordTypes.OnecKey), new(record.Id, "remove", "Устарело") };
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(20));
        await using var writer = new NpgsqlConnection(IntegrationTestFixture.TestConnectionString);
        await writer.OpenAsync(deadline.Token);
        await using var tx = await writer.BeginTransactionAsync(deadline.Token);
        await using var writing = new NpgsqlCommand("LOCK TABLE document_types IN ROW EXCLUSIVE MODE", writer, tx);
        await writing.ExecuteNonQueryAsync(deadline.Token);

        using var response = await editor.PostAsJsonAsync($"/api/document-types/{type.Id}/audit/apply",
            new { fixes }, deadline.Token);
        Assert.Equal(HttpStatusCode.Conflict, response.StatusCode);
        Assert.True((await ReadRecordAsync(record.Id)).TryGetProperty("Устарело", out _));
        await tx.CommitAsync(deadline.Token);

        var result = await ApplyAuditAsync(editor, type, fixes);
        Assert.Equal(1, result.Applied);
        var saved = await ReadRecordAsync(record.Id);
        Assert.Equal("external-key", saved.GetProperty(CoreRecordTypes.OnecKey).GetString());
        Assert.False(saved.TryGetProperty("Устарело", out _));
    }

    [Theory]
    [InlineData("coerce", "42")]
    [InlineData("remove", null)]
    public async Task AuditCanRepairOldLockedEmployeeField(string action, string? expected)
    {
        var type = await SeedEmployeeAsync();
        var employee = await SeedRecordAsync(type, """{"ТабельныйНомер":"0421","УчётнаяЗапись":42}""");
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        var report = (await editor.GetFromJsonAsync<DocumentTypeAuditReport>($"/api/document-types/{type.Id}/audit"))!;
        var finding = Assert.Single(report.Findings, item => item.InstanceId == employee.Id && item.Path == "УчётнаяЗапись");
        Assert.Equal("value-type", finding.Code);
        var result = await ApplyAuditAsync(editor, type, [new(employee.Id, action, finding.Path)]);
        Assert.Equal(1, result.Applied);
        Assert.Equal(0, result.Skipped);
        var saved = await ReadRecordAsync(employee.Id);
        Assert.Equal(expected, saved.TryGetProperty(finding.Path, out var value) ? value.GetString() : null);
    }

    private static string[] Keys(JsonElement view, string property) =>
        view.GetProperty(property).EnumerateArray().Select(key => key.GetString()!).ToArray();

    private async Task<DomainObject> SeedRecordAsync(DocumentType type, string data)
    {
        using var scope = fixture.Services.CreateScope();
        var records = scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>();
        var record = DomainObject.Create(type.Id, "Карточка старой копии", JsonDocument.Parse(data), CatalogScope.System, null);
        await records.AddAsync(record);
        await records.SaveChangesAsync();
        return record;
    }

    private async Task<JsonElement> ReadRecordAsync(Guid id)
    {
        using var scope = fixture.Services.CreateScope();
        var saved = (await scope.ServiceProvider.GetRequiredService<IRepository<DomainObject>>().GetByIdAsync(id))!;
        return saved.Data.RootElement.Clone();
    }

    private static async Task<ApplyAuditFixesResult> ApplyAuditAsync(HttpClient editor, DocumentType type, params AuditFix[] fixes)
    {
        using var response = await editor.PostAsJsonAsync($"/api/document-types/{type.Id}/audit/apply", new { fixes });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<ApplyAuditFixesResult>())!;
    }
}
