using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using System.Text.Json.Nodes;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Tests.Support;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class ManagedDocumentDefinitionTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private static string GroupUrl => $"/api/document-types/{ClassificationTrees.GroupTypeId}";

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task ReadAndWriteViewsExposeTheSamePolicyAndReadPermissionDoesNotGrantActions()
    {
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var read = await reader.GetFromJsonAsync<JsonElement>(GroupUrl);
        Assert.True(read.GetProperty("isSystemManaged").GetBoolean());
        Assert.Equal("Closed", read.GetProperty("editLevel").GetString());
        Assert.Equal("core", read.GetProperty("module").GetString());
        Assert.All(read.GetProperty("definitionActions").EnumerateObject(), action => Assert.False(action.Value.GetBoolean()));

        var list = await editor.GetFromJsonAsync<JsonElement[]>("/api/document-types?kind=Composite");
        var listed = Assert.Single(list!, type => type.GetProperty("id").GetGuid() == ClassificationTrees.GroupTypeId);
        var detail = await editor.GetFromJsonAsync<JsonElement>(GroupUrl);
        var actions = detail.GetProperty("definitionActions");
        Assert.Equal(listed.GetProperty("definitionActions").GetRawText(), actions.GetRawText());
        Assert.False(actions.GetProperty("editSchema").GetBoolean());
        Assert.False(actions.GetProperty("editMetadata").GetBoolean());
        Assert.False(actions.GetProperty("delete").GetBoolean());
        Assert.True(actions.GetProperty("editFieldTitles").GetBoolean());
        Assert.True(actions.GetProperty("editPrint").GetBoolean());

        using var refusal = await reader.PutAsJsonAsync(GroupUrl + "/schema", new { schema = detail.GetProperty("schema").GetRawText() });
        Assert.Equal(HttpStatusCode.Forbidden, refusal.StatusCode);
    }

    [Fact]
    public async Task DeclaredGroupRejectsMetadataButPreservesCustomCaptionAndTypstAcrossProjection()
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        using var rename = await editor.PutAsJsonAsync(GroupUrl, new { name = "Подмена", code = "Подмена" });
        using var owner = await editor.PutAsJsonAsync(GroupUrl + "/module", new { module = "core" });
        using var group = await editor.PutAsJsonAsync(GroupUrl + "/group", new { group = "Другая группа отображения" });
        using var abstractness = await editor.PutAsJsonAsync(GroupUrl + "/abstract", new { isAbstract = true });
        using var proxy = await editor.PutAsJsonAsync(GroupUrl + "/allows-proxy", new { allowsProxy = true });
        using var delete = await editor.DeleteAsync(GroupUrl);
        Assert.All(new[] { rename, owner, group, abstractness, proxy, delete },
            response => Assert.Equal(HttpStatusCode.Conflict, response.StatusCode));

        var type = await editor.GetFromJsonAsync<JsonElement>(GroupUrl);
        var schema = JsonNode.Parse(type.GetProperty("schema").GetRawText())!.AsObject();
        var field = schema["fields"]!.AsArray().Single(item => item!["key"]!.GetValue<string>() == ClassificationTrees.TreeKey)!;
        var declared = field["moduleTitle"]!.GetValue<string>();
        field["title"] = "Классификатор";
        schema["typstRenders"] = JsonNode.Parse("""[{"name":"Вариант","fnName":"group","block":"#let group = it => it"}]""");
        using var saved = await editor.PutAsJsonAsync(GroupUrl + "/schema", new { schema = schema.ToJsonString() });
        saved.EnsureSuccessStatusCode();
        var written = await saved.Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(written.GetProperty("isSystemManaged").GetBoolean());
        Assert.True(written.GetProperty("definitionActions").GetProperty("editFieldTitles").GetBoolean());

        field["moduleTitle"] = "Подмена происхождения подписи";
        using var tampered = await editor.PutAsJsonAsync(GroupUrl + "/schema", new { schema = schema.ToJsonString() });
        Assert.Equal(HttpStatusCode.Conflict, tampered.StatusCode);

        field["moduleTitle"] = declared;
        field["title"] = new JsonArray("Классификатор");
        using var invalidTitle = await editor.PutAsJsonAsync(GroupUrl + "/schema", new { schema = schema.ToJsonString() });
        Assert.Equal(HttpStatusCode.Conflict, invalidTitle.StatusCode);

        await ClassificationSeed.ProjectAsync(fixture);
        var reread = (await editor.GetFromJsonAsync<JsonElement>(GroupUrl)).GetProperty("schema");
        var projected = reread.GetProperty("fields").EnumerateArray().Single(f => f.GetProperty("key").GetString() == ClassificationTrees.TreeKey);
        Assert.Equal("Классификатор", projected.GetProperty("title").GetString());
        Assert.Equal(declared, projected.GetProperty("moduleTitle").GetString());
        Assert.Equal("group", Assert.Single(reread.GetProperty("typstRenders").EnumerateArray()).GetProperty("fnName").GetString());
    }

    [Fact]
    public async Task UserDefinitionOwnedByCoreKeepsEditingAndDeletion()
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var code = $"User{Guid.NewGuid():N}";
        using var create = await editor.PostAsJsonAsync("/api/document-types", new
        {
            name = code, code, module = "core", kind = "Document", schema = """{"fields":[]}""",
        });
        create.EnsureSuccessStatusCode();
        var type = await create.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(type.GetProperty("isSystemManaged").GetBoolean());
        Assert.True(type.GetProperty("definitionActions").GetProperty("editMetadata").GetBoolean());
        var url = $"/api/document-types/{type.GetProperty("id").GetGuid()}";
        using var updated = await editor.PutAsJsonAsync(url + "/group", new { group = "Своя группа" });
        updated.EnsureSuccessStatusCode();
        using var deleted = await editor.DeleteAsync(url);
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Theory]
    [InlineData("{}")]
    [InlineData("[42]")]
    [InlineData("""[{"name":"Вариант","fnName":42,"block":"{ it }"}]""")]
    [InlineData("""[{"name":"Вариант","fnName":"group","block":{}}]""")]
    [InlineData("""[{"name":true,"fnName":"group","block":"{ it }"}]""")]
    public async Task DeclaredGroupRejectsMalformedTypstBeforeSavingSchema(string rendersJson)
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var original = (await editor.GetFromJsonAsync<JsonElement>(GroupUrl)).GetProperty("schema");
        var schema = JsonNode.Parse(original.GetRawText())!.AsObject();
        schema["typstRenders"] = JsonNode.Parse(rendersJson);

        using var refused = await editor.PutAsJsonAsync(GroupUrl + "/schema", new { schema = schema.ToJsonString() });

        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Contains("Typst", (await refused.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("error").GetString());
        var saved = (await editor.GetFromJsonAsync<JsonElement>(GroupUrl)).GetProperty("schema");
        Assert.True(JsonElement.DeepEquals(original, saved));
    }
}
