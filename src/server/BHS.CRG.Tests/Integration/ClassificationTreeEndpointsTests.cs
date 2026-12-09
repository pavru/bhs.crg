using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

internal static class ClassificationSeed
{
    internal static async Task ProjectAsync(IntegrationTestFixture fixture)
    {
        using var scope = fixture.Services.CreateScope();
        await ClassificationTreeEnum.ProjectAsync(scope.ServiceProvider.GetRequiredService<AppDbContext>(), default);
        await scope.ServiceProvider.GetRequiredService<IMediator>()
            .Send(new ProjectModuleTypeCommand(CoreRecordTypes.ClassificationGroup));
    }
}

[Collection("Integration")]
public sealed class ClassificationTreeEndpointsTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Values = "/api/enum-types/classification-tree/values";
    private const string Groups = "/api/classification-trees/groups";

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
    }

    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task EnumerationUsesVersionAndProtectsSystemOptions()
    {
        using var anonymous = fixture.CreateClient();
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead);
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var original = (await reader.GetFromJsonAsync<Definition[]>("/api/enum-types"))!.Single();
        Assert.Equal(ClassificationTrees.SystemOptions, original.Values);

        var body = new { code = "equipment", label = "Оборудование" };
        using var unsigned = await SendAsync(anonymous, HttpMethod.Post, Values, original.Version, body);
        Assert.Equal(HttpStatusCode.Unauthorized, unsigned.StatusCode);
        using var denied = await SendAsync(reader, HttpMethod.Post, Values, original.Version, body);
        Assert.Equal(HttpStatusCode.Forbidden, denied.StatusCode);
        using var missing = await SendAsync(editor, HttpMethod.Post, Values, null, body);
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);

        using var saved = await SendAsync(editor, HttpMethod.Post, Values, original.Version, body);
        var after = await ReadAsync<Definition>(saved);
        Assert.NotEqual(original.Version, after.Version);
        using var stale = await SendAsync(editor, HttpMethod.Post, Values, original.Version, new { code = "other", label = "Другое" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var protectedValue = await SendAsync(editor, HttpMethod.Put, Values, after.Version,
            new { code = "nomenclature", label = "Подмена" });
        Assert.Equal(HttpStatusCode.BadRequest, protectedValue.StatusCode);

        var parallel = await Task.WhenAll(
            SendAsync(editor, HttpMethod.Post, Values, after.Version, new { code = "parallel-a", label = "Первое" }),
            SendAsync(editor, HttpMethod.Post, Values, after.Version, new { code = "parallel-b", label = "Второе" }));
        try
        {
            after = await ReadAsync<Definition>(Assert.Single(parallel, response => response.IsSuccessStatusCode));
            Assert.Single(parallel, response => response.StatusCode == HttpStatusCode.Conflict);
        }
        finally
        {
            foreach (var response in parallel) response.Dispose();
        }

        using var renamed = await SendAsync(editor, HttpMethod.Put, Values, after.Version, new { body.code, label = "Приборы" });
        var renamedOption = await ReadAsync<Definition>(renamed);
        Assert.Contains(new ClassificationTrees.Option("equipment", "Приборы"), renamedOption.Values);

        await ClassificationSeed.ProjectAsync(fixture);
        var projected = (await editor.GetFromJsonAsync<Definition[]>("/api/enum-types"))!.Single();
        Assert.Equal(renamedOption.Version, projected.Version);
        using var deleted = await SendAsync(editor, HttpMethod.Delete, Values + "?code=equipment", projected.Version);
        Assert.DoesNotContain((await ReadAsync<Definition>(deleted)).Values, option => option.Code == "equipment");
    }

    [Fact]
    public async Task CustomTreesIsolateParentsAndArchiveProtectsTheCode()
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead);
        var definition = (await editor.GetFromJsonAsync<Definition[]>("/api/enum-types"))!.Single();
        foreach (var code in new[] { "equipment", "warehouse" })
        {
            using var added = await SendAsync(editor, HttpMethod.Post, Values, definition.Version, new { code, label = code });
            definition = await ReadAsync<Definition>(added);
        }

        Assert.Empty((await reader.GetFromJsonAsync<Group[]>(Groups + "?tree=equipment"))!);
        using var noEdit = await reader.PostAsJsonAsync(Groups + "?tree=equipment", new { name = "Раздел" });
        Assert.Equal(HttpStatusCode.Forbidden, noEdit.StatusCode);
        using var rootResult = await editor.PostAsJsonAsync(Groups + "?tree=equipment", new { name = "Приборы" });
        var root = await ReadAsync<Group>(rootResult);
        using var wrongTree = await editor.PostAsJsonAsync(Groups + "?tree=warehouse", new { name = "Подгруппа", parentId = root.Id });
        Assert.Equal(HttpStatusCode.Conflict, wrongTree.StatusCode);
        using var system = await reader.GetAsync(Groups + "?tree=work-type");
        Assert.Equal(HttpStatusCode.NotFound, system.StatusCode);
        using var childResult = await editor.PostAsJsonAsync(Groups + "?tree=equipment", new { name = "Измерители", parentId = root.Id });
        var child = await ReadAsync<Group>(childResult);
        Assert.Equal(["Приборы", "Измерители"], child.Path);
        var childPath = $"{Groups}/{child.Id}";
        using var missing = await SendAsync(editor, HttpMethod.Put, childPath + "?tree=equipment", null, new { name = "Раздел" });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var stale = await SendAsync(editor, HttpMethod.Put, childPath + "?tree=equipment", "0", new { name = "Раздел" });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        using var movedReply = await SendAsync(editor, HttpMethod.Put, childPath + "?tree=equipment", child.Version,
            new { name = "Измерители" });
        var moved = await ReadAsync<Group>(movedReply);
        Assert.Equal(["Измерители"], moved.Path);
        using var returnedReply = await SendAsync(editor, HttpMethod.Put, childPath + "?tree=equipment", moved.Version,
            new { name = "Измерители", parentId = root.Id });
        var returned = await ReadAsync<Group>(returnedReply);
        Assert.Equal(child.Path, returned.Path);
        using var archived = await SendAsync(editor, HttpMethod.Post, childPath + "/archive?tree=equipment", returned.Version);
        Assert.NotEqual(returned.Version, (await ReadAsync<Group>(archived)).Version);
        using var rootArchived = await SendAsync(editor, HttpMethod.Post, $"{Groups}/{root.Id}/archive?tree=equipment", root.Version);
        rootArchived.EnsureSuccessStatusCode();
        Assert.Empty((await reader.GetFromJsonAsync<Group[]>(Groups + "?tree=equipment"))!);
        var listed = Assert.Single((await editor.GetFromJsonAsync<JsonElement[]>("/api/enum-types"))!);
        Assert.Equal("equipment", Assert.Single(listed.GetProperty("usedValueCodes").EnumerateArray()).GetString());
        using var deleteOccupied = await SendAsync(editor, HttpMethod.Delete, Values + "?code=equipment", definition.Version);
        Assert.Equal(HttpStatusCode.Conflict, deleteOccupied.StatusCode);
    }

    [Fact]
    public async Task ValueRemovalAndGroupCreationCannotBothSucceed()
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.TypesEdit,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        var definition = (await editor.GetFromJsonAsync<Definition[]>("/api/enum-types"))!.Single();
        using var added = await SendAsync(editor, HttpMethod.Post, Values, definition.Version,
            new { code = "warehouse", label = "Склад" });
        var after = await ReadAsync<Definition>(added);
        var responses = await Task.WhenAll(
            SendAsync(editor, HttpMethod.Delete, Values + "?code=warehouse", after.Version),
            editor.PostAsJsonAsync(Groups + "?tree=warehouse", new { name = "Склад № 1" }));
        try
        {
            Assert.Single(responses, response => response.IsSuccessStatusCode);
            Assert.Contains(responses, response => response.StatusCode is HttpStatusCode.Conflict or HttpStatusCode.NotFound);
        }
        finally
        {
            foreach (var response in responses) response.Dispose();
        }
    }

    [Fact]
    public async Task CommonDataCannotCreateOrChangeClassificationRows()
    {
        using var editor = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, CorePermissions.CatalogEdit,
            CorePermissions.TypesRead, CorePermissions.TypesEdit);
        var definition = (await editor.GetFromJsonAsync<Definition[]>("/api/enum-types"))!.Single();
        using var added = await SendAsync(editor, HttpMethod.Post, Values, definition.Version, new { code = "custom", label = "Своё" });
        added.EnsureSuccessStatusCode();
        using var groupResponse = await editor.PostAsJsonAsync(Groups + "?tree=custom", new { name = "Корень" });
        var group = await ReadAsync<Group>(groupResponse);
        const string common = "/api/common-data";
        using var create = await editor.PostAsJsonAsync(common, new
        {
            compositeTypeId = ClassificationTrees.GroupTypeId, scope = "System", displayName = "Обход", data = "{}",
        });
        Assert.Equal(HttpStatusCode.Conflict, create.StatusCode);
        using var update = await SendAsync(editor, HttpMethod.Put, $"{common}/{group.Id}", group.Version,
            new { displayName = "Обход", data = "{}" });
        Assert.Equal(HttpStatusCode.Conflict, update.StatusCode);
        using var remove = await SendAsync(editor, HttpMethod.Delete, $"{common}/{group.Id}", group.Version);
        Assert.Equal(HttpStatusCode.Conflict, remove.StatusCode);
        using var archive = await editor.PostAsync($"{common}/{group.Id}/archive", null);
        Assert.Equal(HttpStatusCode.Conflict, archive.StatusCode);
        using var unarchive = await editor.PostAsync($"{common}/{group.Id}/unarchive", null);
        Assert.Equal(HttpStatusCode.Conflict, unarchive.StatusCode);
        var unchanged = Assert.Single((await editor.GetFromJsonAsync<Group[]>(Groups + "?tree=custom"))!);
        Assert.Equal(group.Version, unchanged.Version);
    }

    [Fact]
    public async Task ProjectedSchemaUsesRealEnumAndSelfReference()
    {
        await ClassificationSeed.ProjectAsync(fixture);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var type = (await db.DocumentTypes.FindAsync(ClassificationTrees.GroupTypeId))!;
        var definition = (await db.EnumTypes.FindAsync(ClassificationTrees.EnumId))!;
        var byId = new Dictionary<Guid, DocumentType> { [type.Id] = type };
        var fields = DocumentTypeSchemaReader.EffectiveFields(type.Id, byId, new Dictionary<Guid, EnumType>
        {
            [definition.Id] = definition,
        });
        Assert.Equal(SchemaEditLevel.Closed, type.EditLevel);
        Assert.True(SchemaTags.SchemaHasTypeTag(type.Schema, FunctionalTag.TypeClassificationGroup));
        var tree = Assert.Single(fields, field => field.Key == ClassificationTrees.TreeKey);
        Assert.True(tree.Required);
        Assert.Equal(definition.Id, tree.TypeId);
        Assert.Equal(ClassificationTrees.SystemOptions.Select(option => option.Code), tree.Options!.Select(option => option.Code));
        var parent = Assert.Single(fields, field => field.Key == ClassificationTrees.ParentKey);
        Assert.Equal(type.Id, parent.TypeId);
        Assert.True(parent.ReferenceOnly);
        Assert.False(parent.Required);

        using var root = ClassificationTrees.GroupData(ClassificationTrees.Nomenclature, null);
        using var child = ClassificationTrees.GroupData(ClassificationTrees.Nomenclature, Guid.NewGuid());
        Assert.Empty(RecordWriteGuard.Refusals(root.RootElement, root.RootElement, type.Id, byId, new Dictionary<Guid, PrimitiveType>()));
        Assert.Empty(RecordWriteGuard.Refusals(child.RootElement, child.RootElement, type.Id, byId, new Dictionary<Guid, PrimitiveType>()));
        using var embedded = JsonDocument.Parse("""{"Дерево":"nomenclature","Родитель":{"Дерево":"nomenclature"}}""");
        Assert.Contains(SchemaDataAuditor.Audit(embedded.RootElement, type.Id, byId, new Dictionary<Guid, PrimitiveType>()),
            problem => problem.Path == ClassificationTrees.ParentKey);
    }

    [Fact]
    public async Task EffectiveMembershipFollowsRoleAndPreservesOrdinaryGroupsField()
    {
        var seed = new WorkTypeSeed(fixture);
        var (_, work) = await seed.ClassifierAsync();
        var workChild = await seed.TypeAsync("ClassificationWorkChild", "Вид работы заказчика", parentId: work.Id);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var first = Position("ClassificationPosition1", "Первая позиция", tagged: true);
        var second = Position("ClassificationPosition2", "Вторая позиция", tagged: false);
        db.DocumentTypes.AddRange(first, second);
        await db.SaveChangesAsync();

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesRead, CorePermissions.CatalogRead);
        Assert.Equal(ClassificationTrees.WorkType, (await Fields(workChild.Id))[0].Tree);
        Assert.Equal(ClassificationTrees.Nomenclature, (await Fields(first.Id))[0].Tree);
        Assert.Empty(await Fields(second.Id));
        first.UpdateSchema(PositionSchema(false));
        second.UpdateSchema(PositionSchema(true));
        await db.SaveChangesAsync();
        Assert.Empty(await Fields(first.Id));
        Assert.Equal(ClassificationTrees.Nomenclature, (await Fields(second.Id))[0].Tree);
        Assert.Equal("Группы", Assert.Single(DocumentTypeSchemaReader.OwnFields(first.Schema)).Key);
        second.UpdateSchema(PositionSchema(false));
        await db.SaveChangesAsync();
        Assert.Empty(await Fields(second.Id));

        async Task<ClassificationMembershipField[]> Fields(Guid id)
        {
            var detail = await reader.GetFromJsonAsync<JsonElement>($"/api/document-types/{id}");
            return detail.GetProperty("systemFields").Deserialize<ClassificationMembershipField[]>(
                new JsonSerializerOptions(JsonSerializerDefaults.Web))!;
        }

        static DocumentType Position(string code, string name, bool tagged) => DocumentType.Create(name, code,
            DocumentTypeKind.Composite, null, PositionSchema(tagged), TypeOwner.Core, TypeVisibility.Shared);

        static JsonDocument PositionSchema(bool tagged) => JsonSerializer.SerializeToDocument(new
        {
            tags = tagged ? new[] { FunctionalTag.RoleNomenclature } : [],
            fields = new[] { new { key = "Группы", type = "string" } },
        });
    }

    private static async Task<T> ReadAsync<T>(HttpResponseMessage message)
    {
        Assert.True(message.IsSuccessStatusCode, await message.Content.ReadAsStringAsync());
        return (await message.Content.ReadFromJsonAsync<T>())!;
    }

    private static async Task<HttpResponseMessage> SendAsync(HttpClient client, HttpMethod method, string path,
        string? seen, object? body = null)
    {
        using var request = new HttpRequestMessage(method, path);
        if (body is not null) request.Content = JsonContent.Create(body);
        if (seen is not null) request.Headers.TryAddWithoutValidation("If-Match", seen);
        return await client.SendAsync(request);
    }

    private sealed record Definition(string Version, ClassificationTrees.Option[] Values);
    private sealed record Group(Guid Id, string Version, string[] Path);
}
