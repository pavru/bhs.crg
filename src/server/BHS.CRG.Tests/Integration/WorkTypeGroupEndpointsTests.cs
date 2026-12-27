using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Tests.Support;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public class WorkTypeGroupEndpointsTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Types = "/api/work-types";
    private const string Groups = Types + "/groups";
    private readonly WorkTypeSeed seed = new(fixture);

    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
    }
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task BranchIncludesDescendantsOnceAndAssignmentsAreIndependent()
    {
        var (work, unassigned) = await SeedTypesAsync();
        using var client = await EditorAsync();
        var root = await CreateAsync(client, "Монтаж");
        var first = await CreateAsync(client, "Кабели", root.Id);
        var other = await CreateAsync(client, "Демонтаж");
        var second = await CreateAsync(client, "Кабели", other.Id);
        Assert.Equal(["Монтаж", "Кабели"], first.Path);
        Assert.Equal(["Демонтаж", "Кабели"], second.Path);
        using var duplicate = await client.PostAsJsonAsync(Groups, new { name = " кабели ", parentId = root.Id });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var assigned = await AssignAsync(client, work.Id, "0", [root.Id, first.Id, second.Id]);
        Assert.Equal([work.Id], await ChoiceIdsAsync(client, $"&groupId={root.Id}"));
        Assert.Equal([work.Id], await ChoiceIdsAsync(client, $"&groupId={other.Id}"));
        Assert.Equal([unassigned.Id], await ChoiceIdsAsync(client, "&ungrouped=true"));
        Assert.Equal(new[] { work.Id, unassigned.Id }.Order(), (await ChoiceIdsAsync(client, "")).Order());
        var card = await client.GetFromJsonAsync<Entry>($"{Types}/{work.Id}");
        Assert.Equal(work.Version, card!.Version);

        var kept = await AssignAsync(client, work.Id, assigned.Version, [first.Id, second.Id]);
        Assert.Equal(2, kept.GroupIds.Length);
        Assert.Equal([work.Id], await ChoiceIdsAsync(client, $"&groupId={root.Id}"));
        var remaining = await AssignAsync(client, work.Id, kept.Version, [second.Id]);
        Assert.Equal([second.Id], remaining.GroupIds);
        Assert.Empty(await ChoiceIdsAsync(client, $"&groupId={root.Id}"));
        Assert.Equal([work.Id], await ChoiceIdsAsync(client, $"&groupId={other.Id}"));

        await seed.ArchiveAsync(work.Id);
        Assert.Empty(await ChoiceIdsAsync(client, $"&groupId={other.Id}"));
        var display = await client.GetFromJsonAsync<Entry[]>($"{Types}?purpose=display&groupId={other.Id}");
        Assert.Equal(work.Id, Assert.Single(display!).Id);
        using var blocked = await WriteAsync(client, HttpMethod.Post, $"{Groups}/{second.Id}/archive", second.Version);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains(work.Id.ToString(), await blocked.Content.ReadAsStringAsync());
    }

    [Fact]
    public async Task MembershipListReturnsOnlyWorkTypesInRequestedCatalogLevel()
    {
        var (work, _) = await SeedTypesAsync();
        var legacy = await seed.TypeAsync(CoreRecordTypes.WorkTypeCode.ToLowerInvariant(), "Прежний классификатор");
        var construction = await seed.SendAsync(new CreateConstructionCommand("Стройка", Guid.NewGuid()));
        using var editor = await EditorAsync();
        using var created = await editor.PostAsJsonAsync(Types, new
        {
            displayName = "Локальный вид работы", data = work.Data.RootElement.GetRawText(),
            scope = "Construction", scopeId = construction.Id, compositeTypeId = legacy.Id,
        });
        Assert.Equal(HttpStatusCode.OK, created.StatusCode);
        var local = (await created.Content.ReadFromJsonAsync<Entry>())!;
        var group = await CreateAsync(editor, "Электромонтаж");
        var systemLegacy = await seed.RecordAsync(legacy.Id, "Прежняя системная запись");
        await AssignAsync(editor, work.Id, "0", [group.Id]);
        await AssignAsync(editor, local.Id, "0", [group.Id]);
        var saved = await AssignAsync(editor, systemLegacy.Id, "0", [group.Id]);

        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead);
        var system = await reader.GetFromJsonAsync<Membership[]>($"{Groups}/memberships?scope=System");
        Assert.Equal(new[] { work.Id, systemLegacy.Id }.Order(), system!.Select(item => item.WorkTypeId).Order());
        Assert.All(system!, item => Assert.Equal(group.Id, item.GroupId));
        var scoped = await reader.GetFromJsonAsync<Membership[]>($"{Groups}/memberships?scope=Construction&scopeId={construction.Id}");
        Assert.Equal(new Membership(local.Id, group.Id), Assert.Single(scoped!));
        var path = $"{Types}?purpose=display&scope=Construction&scopeId={construction.Id}";
        Assert.Equal(local.Id, Assert.Single((await reader.GetFromJsonAsync<Entry[]>($"{path}&groupId={group.Id}"))!).Id);
        Assert.Empty((await reader.GetFromJsonAsync<Entry[]>($"{path}&ungrouped=true"))!);
        Assert.Equal([work.Id], await ChoiceIdsAsync(reader, $"&groupId={group.Id}"));
        Assert.Empty((await AssignAsync(editor, systemLegacy.Id, saved.Version, [])).GroupIds);
        system = await reader.GetFromJsonAsync<Membership[]>($"{Groups}/memberships?scope=System");
        Assert.Equal(new Membership(work.Id, group.Id), Assert.Single(system!));
        using var stranger = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogEdit);
        using var forbidden = await stranger.GetAsync($"{Groups}/memberships?scope=System");
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
    }

    [Fact]
    public async Task ConcurrentMovesCannotProduceCycleAndArchiveRequiresEmptyGroup()
    {
        using var client = await EditorAsync();
        var a = await CreateAsync(client, "А");
        var b = await CreateAsync(client, "Б");
        var results = await Task.WhenAll(
            WriteAsync(client, HttpMethod.Put, $"{Groups}/{a.Id}", a.Version, new { name = "А", parentId = b.Id }),
            WriteAsync(client, HttpMethod.Put, $"{Groups}/{b.Id}", b.Version, new { name = "Б", parentId = a.Id }));
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.OK);
        Assert.Single(results, x => x.StatusCode == HttpStatusCode.Conflict);
        var groups = await client.GetFromJsonAsync<Group[]>(Groups);
        var parent = Assert.Single(groups!, x => x.ParentId is null);
        var child = Assert.Single(groups!, x => x.ParentId == parent.Id);
        Assert.Equal([parent.Name, child.Name], child.Path);

        using var blocked = await WriteAsync(client, HttpMethod.Post, $"{Groups}/{parent.Id}/archive", parent.Version);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Contains(child.Id.ToString(), await blocked.Content.ReadAsStringAsync());
        using var archived = await WriteAsync(client, HttpMethod.Post, $"{Groups}/{child.Id}/archive", child.Version);
        Assert.Equal(HttpStatusCode.OK, archived.StatusCode);
        groups = await client.GetFromJsonAsync<Group[]>(Groups);
        Assert.Equal(parent.Id, Assert.Single(groups!).Id);
    }

    [Fact]
    public async Task RightsAndVersionsApplyToGroupsAndAssignments()
    {
        var (work, _) = await SeedTypesAsync();
        using var editor = await EditorAsync();
        var group = await CreateAsync(editor, "Электрика");
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        using var stranger = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogEdit);
        var assignment = $"{Types}/{work.Id}/groups";
        var change = $"{Groups}/{group.Id}";
        var body = new { groupIds = new[] { group.Id } };
        var rename = new { name = "Монтаж" };

        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(Groups)).StatusCode);
        Assert.Equal(HttpStatusCode.OK, (await reader.GetAsync(assignment)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync(Groups)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await stranger.GetAsync($"{Types}?purpose=choice&ungrouped=true")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(Groups, rename)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await WriteAsync(reader, HttpMethod.Put, assignment, "0", body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PutAsJsonAsync(assignment, body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PutAsJsonAsync(change, rename)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.PostAsync($"{change}/archive", null)).StatusCode);
        using var updated = await WriteAsync(editor, HttpMethod.Put, change, group.Version, rename);
        Assert.Equal(HttpStatusCode.OK, updated.StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await WriteAsync(editor, HttpMethod.Post, $"{change}/archive", group.Version)).StatusCode);

        var saved = await AssignAsync(editor, work.Id, "0", [group.Id]);
        var cleared = await AssignAsync(editor, work.Id, saved.Version, []);
        Assert.NotEqual("0", cleared.Version);
        Assert.Equal(HttpStatusCode.Conflict, (await WriteAsync(editor, HttpMethod.Put, assignment, saved.Version, body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await WriteAsync(editor, HttpMethod.Put, assignment, "0", body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await editor.GetAsync($"{Types}?purpose=choice&groupId={group.Id}&ungrouped=true")).StatusCode);
    }

    [Fact]
    public async Task SavedAssignmentsCanBeRemovedAfterCardBecomesAnEmployee()
    {
        var (regular, _) = await SeedTypesAsync();
        var person = await seed.TypeAsync(CoreRecordTypes.PersonCode, "Персона", parentId: regular.CompositeTypeId);
        var formerType = await seed.TypeAsync("Работник", "Работник", parentId: person.Id);
        var former = await seed.RecordAsync(formerType.Id, "Бывший вид");
        using var editor = await EditorAsync();
        var first = await CreateAsync(editor, "Снять назначение");
        var second = await CreateAsync(editor, "Архивировать с прежней связью");
        var third = await CreateAsync(editor, "Оставить назначение");
        var initial = await AssignAsync(editor, former.Id, "0", [first.Id, second.Id, third.Id]);
        var regularSet = await AssignAsync(editor, regular.Id, "0", [second.Id]);

        using var configurator = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.TypesEdit);
        using var rename = await configurator.PutAsJsonAsync($"/api/document-types/{formerType.Id}",
            new { code = CoreRecordTypes.EmployeeCode, name = "Сотрудник", parentId = person.Id });
        rename.EnsureSuccessStatusCode();
        using var record = await editor.GetAsync($"{Types}/{former.Id}");
        Assert.Equal(HttpStatusCode.NotFound, record.StatusCode);

        var path = $"{Types}/{former.Id}/groups";
        var saved = (await editor.GetFromJsonAsync<Assignments>(path))!;
        Assert.Equal(initial.Version, saved.Version);
        Assert.Equal(initial.GroupIds, saved.GroupIds);
        using var wrongRight = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.EmployeesEdit);
        using var forbidden = await WriteAsync(wrongRight, HttpMethod.Put, path, saved.Version, new { groupIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, forbidden.StatusCode);
        using var stale = await WriteAsync(editor, HttpMethod.Put, path, "0", new { groupIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
        var extra = await CreateAsync(editor, "Новая группа для действующих видов");
        using var add = await WriteAsync(editor, HttpMethod.Put, path, saved.Version, new { groupIds = new[] { extra.Id } });
        Assert.Equal(HttpStatusCode.BadRequest, add.StatusCode);

        var kept = await AssignAsync(editor, former.Id, saved.Version, [second.Id, third.Id]);
        Assert.NotEqual(saved.Version, kept.Version);
        using var archivedFirst = await WriteAsync(editor, HttpMethod.Post, $"{Groups}/{first.Id}/archive", first.Version);
        Assert.Equal(HttpStatusCode.OK, archivedFirst.StatusCode);

        using var blocked = await WriteAsync(editor, HttpMethod.Post, $"{Groups}/{second.Id}/archive", second.Version);
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        Assert.Equal(kept.GroupIds, (await editor.GetFromJsonAsync<Assignments>(path))!.GroupIds);
        await AssignAsync(editor, regular.Id, regularSet.Version, []);

        // Изменение набора не меняет версию группы. Прежнее подтверждение архива не может удалить связь.
        var current = await AssignAsync(editor, former.Id, kept.Version, [second.Id]);
        using var stillBlocked = await WriteAsync(editor, HttpMethod.Post, $"{Groups}/{second.Id}/archive", second.Version);
        Assert.Equal(HttpStatusCode.Conflict, stillBlocked.StatusCode);
        var details = await stillBlocked.Content.ReadFromJsonAsync<JsonElement>();
        var formerMember = Assert.Single(details.GetProperty("workTypes").EnumerateArray());
        Assert.Equal(former.Id, formerMember.GetProperty("id").GetGuid());
        Assert.True(formerMember.GetProperty("formerMember").GetBoolean());
        var unchanged = (await editor.GetFromJsonAsync<Assignments>(path))!;
        Assert.Equal(current.Version, unchanged.Version);
        Assert.Equal(current.GroupIds, unchanged.GroupIds);
        using var staleRemove = await WriteAsync(editor, HttpMethod.Put, path, kept.Version, new { groupIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Conflict, staleRemove.StatusCode);

        var cleared = await AssignAsync(editor, former.Id, current.Version, []);
        using var archivedSecond = await WriteAsync(editor, HttpMethod.Post, $"{Groups}/{second.Id}/archive", second.Version);
        Assert.Equal(HttpStatusCode.OK, archivedSecond.StatusCode);
        var remaining = (await editor.GetFromJsonAsync<Assignments>(path))!;
        Assert.Empty(remaining.GroupIds);
        Assert.Equal(cleared.Version, remaining.Version);
    }

    private Task<HttpClient> EditorAsync() =>
        GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead, CorePermissions.WorkTypesEdit);

    private async Task<(DomainObject Work, DomainObject Unassigned)> SeedTypesAsync()
    {
        var (unitType, workType) = await seed.ClassifierAsync();
        var unit = await seed.RecordAsync(unitType.Id, "м");
        return (await seed.RecordAsync(workType.Id, "Прокладка", WorkTypeSeed.WorkTypeData("01", "Прокладка", unit)),
            await seed.RecordAsync(workType.Id, "Протяжка", WorkTypeSeed.WorkTypeData("02", "Протяжка", unit)));
    }

    private static async Task<Group> CreateAsync(HttpClient client, string name, Guid? parentId = null)
    {
        using var response = await client.PostAsJsonAsync(Groups, new { name, parentId });
        Assert.Equal(HttpStatusCode.Created, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Group>())!;
    }

    private static async Task<Assignments> AssignAsync(HttpClient client, Guid id, string version, Guid[] groupIds)
    {
        using var response = await WriteAsync(client, HttpMethod.Put, $"{Types}/{id}/groups", version, new { groupIds });
        Assert.Equal(HttpStatusCode.OK, response.StatusCode);
        return (await response.Content.ReadFromJsonAsync<Assignments>())!;
    }

    private static async Task<Guid[]> ChoiceIdsAsync(HttpClient client, string filter) =>
        (await client.GetFromJsonAsync<Entry[]>($"{Types}?purpose=choice{filter}"))!.Select(x => x.Id).ToArray();

    private static async Task<HttpResponseMessage> WriteAsync(HttpClient client, HttpMethod method, string url,
        string version, object? body = null)
    {
        using var request = new HttpRequestMessage(method, url);
        request.Headers.TryAddWithoutValidation("If-Match", version);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private sealed record Group(Guid Id, string Name, Guid? ParentId, string Version, string[] Path);
    private sealed record Membership(Guid WorkTypeId, Guid GroupId);
    private sealed record Assignments(string Version, Guid[] GroupIds);
    private sealed record Entry(Guid Id, string Version);
}
