using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Common;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Onec;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public sealed class NomenclatureGroupEndpointsTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Base = "/api/nomenclature";
    private const string Groups = Base + "/groups";
    public async Task InitializeAsync()
    {
        await fixture.ResetDatabaseAsync();
        await ClassificationSeed.ProjectAsync(fixture);
    }
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task CatalogReadAloneCanReadTreeAndContextButCannotEdit()
    {
        var id = await SeedCardAsync();
        using var anonymous = fixture.CreateClient();
        using var denied = await anonymous.GetAsync(Groups);
        Assert.Equal(HttpStatusCode.Unauthorized, denied.StatusCode);
        var address = $"{Base}/{id}/groups";
        using var anonymousWrite = await WriteAsync(anonymous, HttpMethod.Put, address, "0", new { groupIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Unauthorized, anonymousWrite.StatusCode);
        using var reader = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.CatalogRead);
        using var context = await reader.GetAsync(Groups + "/context");
        Assert.Equal(HttpStatusCode.OK, context.StatusCode);
        Assert.Contains("ready", await context.Content.ReadAsStringAsync());
        Assert.Empty((await reader.GetFromJsonAsync<Group[]>(Groups))!);
        using var write = await reader.PostAsJsonAsync(Groups, new { name = "Крепёж" });
        Assert.Equal(HttpStatusCode.Forbidden, write.StatusCode);
        using var readerWrite = await WriteAsync(reader, HttpMethod.Put, address, "0", new { groupIds = Array.Empty<Guid>() });
        Assert.Equal(HttpStatusCode.Forbidden, readerWrite.StatusCode);
        using var noCatalog = await GrantedSignIn.WithPermissionsAsync(fixture, "core.nomenclature.edit");
        using var noRead = await noCatalog.GetAsync(Groups);
        Assert.Equal(HttpStatusCode.Forbidden, noRead.StatusCode);
    }

    [Fact]
    public async Task BothCreationRoutesLeaveTheNewPositionUngroupedAndKeepIndependentVersions()
    {
        Guid typeId;
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var root = await OnecNomenclatureApiTests.SeedMatchCardAsync(db, "Корневая карточка");
            var subtype = DocumentType.Create("Кабель", "LocalGroupingCable", DocumentTypeKind.Composite,
                root.CompositeTypeId, JsonDocument.Parse("""
                    {"fields":[{"key":"Name","type":"string","title":"Название","required":true,"tags":["identity:1"]}]}
                    """), TypeOwner.Core, TypeVisibility.Shared);
            db.DocumentTypes.Add(subtype);
            await db.SaveChangesAsync();
            typeId = subtype.Id;
        }

        using var client = await EditorAsync(CorePermissions.CatalogEdit);
        var group = await CreateAsync(client, "Кабели");
        using var common = await client.PostAsJsonAsync("/api/common-data", new
        {
            compositeTypeId = typeId, scope = "System", displayName = "Кабель из каталога", data = """{"Name":"Кабель из каталога"}""",
        });
        common.EnsureSuccessStatusCode();
        using var intake = await client.PostAsJsonAsync(Base,
            new { typeId, values = new Dictionary<string, string> { ["Name"] = "Кабель из короткой формы" } });
        Assert.True(intake.IsSuccessStatusCode, await intake.Content.ReadAsStringAsync());

        var row = await common.Content.ReadFromJsonAsync<JsonElement>();
        var id = row.GetProperty("id").GetGuid();
        var intakeId = (await intake.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        foreach (var created in new[] { id, intakeId })
        {
            var assignment = (await client.GetFromJsonAsync<Assignments>($"{Base}/{created}/groups"))!;
            Assert.Empty(assignment.GroupIds);
            Assert.Equal("0", assignment.Version);
        }

        var assigned = await AssignAsync(client, id, "0", [group.Id]);
        using var edited = await WriteAsync(client, HttpMethod.Put, $"/api/common-data/{id}", row.GetProperty("version").GetString()!,
            new { displayName = "Кабель с новой маркировкой", data = """{"Name":"Кабель с новой маркировкой"}""" });
        edited.EnsureSuccessStatusCode();
        var kept = (await client.GetFromJsonAsync<Assignments>($"{Base}/{id}/groups"))!;
        Assert.Equal(assigned.Version, kept.Version);
        Assert.Equal([group.Id], kept.GroupIds);
    }

    [Fact]
    public async Task BranchesRetainIndependentPairsAndProtectPositionFromDeletion()
    {
        var id = await SeedCardAsync();
        var unassigned = await SeedCardAsync();
        using var client = await EditorAsync(CorePermissions.CatalogEdit, CorePermissions.CatalogPurge);
        var root = await CreateAsync(client, "Электромонтаж");
        var one = await CreateAsync(client, "Крепёж", root.Id);
        var another = await CreateAsync(client, "Слаботочные системы");
        var two = await CreateAsync(client, "Крепёж", another.Id);
        Assert.Equal(["Электромонтаж", "Крепёж"], one.Path);
        Assert.Equal(["Слаботочные системы", "Крепёж"], two.Path);
        using var duplicate = await client.PostAsJsonAsync(Groups, new { name = " крепёж ", parentId = root.Id });
        Assert.Equal(HttpStatusCode.Conflict, duplicate.StatusCode);

        var assigned = await AssignAsync(client, id, "0", [root.Id, one.Id, two.Id]);
        Assert.Equal([id], (await client.GetFromJsonAsync<Guid[]>(Groups + $"/memberships?purpose=display&groupId={root.Id}"))!);
        Assert.Equal([unassigned], (await client.GetFromJsonAsync<Guid[]>(Groups + "/memberships?purpose=display&ungrouped=true"))!);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            db.DomainObjects.Remove((await db.DomainObjects.FindAsync(id))!);
            var refused = await Assert.ThrowsAsync<ConflictException>(() => db.SaveChangesAsync());
            Assert.Equal(NomenclatureGroupMembership.DeletionConflict, refused.Message);
        }
        using var blocked = await client.DeleteAsync($"/api/common-data/{id}");
        Assert.Equal(HttpStatusCode.Conflict, blocked.StatusCode);
        using var purge = await client.PostAsJsonAsync($"/api/common-data/{id}/purge", new { references = 1 });
        Assert.Equal(HttpStatusCode.Conflict, purge.StatusCode);
        Assert.Contains("локальные группы", await purge.Content.ReadAsStringAsync());
        using var preview = await client.PostAsJsonAsync("/api/common-data/purge-batch/preview", new { ids = new[] { id } });
        preview.EnsureSuccessStatusCode();
        var excluded = Assert.Single((await preview.Content.ReadFromJsonAsync<JsonElement>())
            .GetProperty("excluded").EnumerateArray());
        Assert.Contains("локальные группы", excluded.GetProperty("reason").GetString());
        using var batch = await client.PostAsJsonAsync("/api/common-data/purge-batch",
            new { records = new[] { new { id, references = 1 } }, references = 1 });
        Assert.Equal(HttpStatusCode.Conflict, batch.StatusCode);
        var kept = await AssignAsync(client, id, assigned.Version, [two.Id]);
        Assert.Equal([two.Id], kept.GroupIds);
        using var archive = await WriteAsync(client, HttpMethod.Post, $"{Groups}/{two.Id}/archive", two.Version);
        Assert.Equal(HttpStatusCode.Conflict, archive.StatusCode);
        Assert.Contains(id.ToString(), await archive.Content.ReadAsStringAsync());
        var empty = await AssignAsync(client, id, kept.Version, []);
        Assert.NotEqual("0", empty.Version);
        using var archived = await WriteAsync(client, HttpMethod.Post, $"{Groups}/{two.Id}/archive", two.Version);
        archived.EnsureSuccessStatusCode();
        using var deleted = await client.DeleteAsync($"/api/common-data/{id}");
        Assert.Equal(HttpStatusCode.NoContent, deleted.StatusCode);
    }

    [Fact]
    public async Task VersionRejectsConcurrentFirstAssignmentsAndMutualMoves()
    {
        var id = await SeedCardAsync();
        using var client = await EditorAsync();
        var one = await CreateAsync(client, "А");
        var two = await CreateAsync(client, "Б");
        var address = $"{Base}/{id}/groups";
        using var missing = await client.PutAsJsonAsync(address, new { groupIds = new[] { one.Id } });
        Assert.Equal(HttpStatusCode.BadRequest, missing.StatusCode);
        using var missingGroup = await client.PutAsJsonAsync($"{Groups}/{one.Id}", new { name = "А" });
        Assert.Equal(HttpStatusCode.BadRequest, missingGroup.StatusCode);
        using var missingArchive = await client.PostAsync($"{Groups}/{two.Id}/archive", null);
        Assert.Equal(HttpStatusCode.BadRequest, missingArchive.StatusCode);
        var writes = await Task.WhenAll(
            WriteAsync(client, HttpMethod.Put, address, "0", new { groupIds = new[] { one.Id } }),
            WriteAsync(client, HttpMethod.Put, address, "0", new { groupIds = new[] { two.Id } }));
        Assert.Single(writes, item => item.StatusCode == HttpStatusCode.OK);
        Assert.Single(writes, item => item.StatusCode == HttpStatusCode.Conflict);

        var moves = await Task.WhenAll(
            WriteAsync(client, HttpMethod.Put, $"{Groups}/{one.Id}", one.Version, new { name = "А", parentId = two.Id }),
            WriteAsync(client, HttpMethod.Put, $"{Groups}/{two.Id}", two.Version, new { name = "Б", parentId = one.Id }));
        Assert.Single(moves, item => item.StatusCode == HttpStatusCode.OK);
        Assert.Single(moves, item => item.StatusCode == HttpStatusCode.Conflict);
        var changed = moves[0].IsSuccessStatusCode ? one : two;
        using var stale = await WriteAsync(client, HttpMethod.Post, $"{Groups}/{changed.Id}/archive", changed.Version);
        Assert.Equal(HttpStatusCode.Conflict, stale.StatusCode);
    }

    [Fact]
    public async Task ArchivedPositionCanRemoveButCannotReplacePairs()
    {
        var id = await SeedCardAsync();
        using var client = await EditorAsync(CorePermissions.CatalogEdit);
        var one = await CreateAsync(client, "А");
        var two = await CreateAsync(client, "Б");
        var first = await AssignAsync(client, id, "0", [one.Id]);
        using var archived = await client.PostAsync($"/api/common-data/{id}/archive", null);
        archived.EnsureSuccessStatusCode();
        var address = $"{Base}/{id}/groups";
        var copy = await client.GetFromJsonAsync<Assignments>(address);
        Assert.Equal("archived", copy!.Ineligibility);
        using var refused = await WriteAsync(client, HttpMethod.Put, address, first.Version, new { groupIds = new[] { two.Id } });
        Assert.Equal(HttpStatusCode.Conflict, refused.StatusCode);
        Assert.Equal([one.Id], (await client.GetFromJsonAsync<Assignments>(address))!.GroupIds);
        using var restored = await client.PostAsync($"/api/common-data/{id}/unarchive", null);
        restored.EnsureSuccessStatusCode();
        var live = (await client.GetFromJsonAsync<Assignments>(address))!;
        Assert.Null(live.Ineligibility);
        Assert.Equal(first.Version, live.Version);
        Assert.Equal([one.Id], live.GroupIds);
        using var archivedAgain = await client.PostAsync($"/api/common-data/{id}/archive", null);
        archivedAgain.EnsureSuccessStatusCode();
        Assert.Empty((await AssignAsync(client, id, first.Version, [])).GroupIds);
    }

    [Fact]
    public async Task SubtypeCanLeaveDirectoryAndRetainRemovableAssignments()
    {
        Guid id, subtypeId, rootId, localId;
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var sample = await OnecNomenclatureApiTests.SeedMatchCardAsync(db, "Карточка справочника");
            rootId = sample.CompositeTypeId;
            var subtype = DocumentType.Create("Скобы", "ClampsTest", DocumentTypeKind.Composite,
                rootId, JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
            subtypeId = subtype.Id;
            var item = DomainObject.Create(subtype.Id, "Скоба", JsonDocument.Parse("{}"), CatalogScope.System, null);
            id = item.Id;
            var local = DomainObject.Create(subtype.Id, "Локальная скоба", JsonDocument.Parse("{}"),
                CatalogScope.Construction, Guid.NewGuid());
            localId = local.Id;
            db.DocumentTypes.Add(subtype);
            db.DomainObjects.AddRange(item, local);
            await db.SaveChangesAsync();
        }
        using var client = await EditorAsync();
        var group = await CreateAsync(client, "Крепёж");
        using var outsideScope = await client.GetAsync($"{Base}/{localId}/groups");
        Assert.Equal(HttpStatusCode.NotFound, outsideScope.StatusCode);
        using var rejectScoped = await WriteAsync(client, HttpMethod.Put,
            $"{Base}/{localId}/groups", "0", new { groupIds = new[] { group.Id } });
        Assert.Equal(HttpStatusCode.NotFound, rejectScoped.StatusCode);
        var assigned = await AssignAsync(client, id, "0", [group.Id]);
        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var subtype = await db.DocumentTypes.FindAsync(subtypeId);
            subtype!.SetParent(null);
            await db.SaveChangesAsync();
        }
        var address = $"{Base}/{id}/groups";
        var seen = await client.GetFromJsonAsync<Assignments>(address);
        Assert.Equal("outside-family", seen!.Ineligibility);
        Assert.Equal([group.Id], seen.GroupIds);
        Assert.Empty((await client.GetFromJsonAsync<Guid[]>(Groups + $"/memberships?purpose=display&groupId={group.Id}"))!);

        using (var scope = fixture.Services.CreateScope())
        {
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var root = await db.DocumentTypes.FindAsync(rootId);
            root!.UpdateSchema(JsonDocument.Parse("""{"fields":[]}"""));
            await db.SaveChangesAsync();
        }
        Assert.Equal("role-unavailable", (await client.GetFromJsonAsync<Assignments>(address))!.Ineligibility);
        Assert.Empty((await AssignAsync(client, id, assigned.Version, [])).GroupIds);
    }

    [Fact]
    public async Task GroupArchiveAndAssignmentCannotLeaveAReferenceToArchivedGroup()
    {
        var id = await SeedCardAsync();
        using var client = await EditorAsync();
        var group = await CreateAsync(client, "Крепёж");
        var results = await Task.WhenAll(
            WriteAsync(client, HttpMethod.Post, $"{Groups}/{group.Id}/archive", group.Version),
            WriteAsync(client, HttpMethod.Put, $"{Base}/{id}/groups", "0", new { groupIds = new[] { group.Id } }));
        Assert.Single(results, item => item.StatusCode == HttpStatusCode.OK);
        var current = await client.GetFromJsonAsync<Assignments>($"{Base}/{id}/groups");
        var available = (await client.GetFromJsonAsync<Group[]>(Groups))!;
        if (results[0].IsSuccessStatusCode)
        {
            Assert.Empty(current!.GroupIds);
            Assert.Empty(available);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, results[0].StatusCode);
            Assert.Equal([group.Id], current!.GroupIds);
            Assert.Equal(group.Id, Assert.Single(available).Id);
        }
    }

    [Fact]
    public async Task ConcurrentDeleteAndAssignmentCannotRemoveAnAssignedPosition()
    {
        var id = await SeedCardAsync();
        using var client = await EditorAsync(CorePermissions.CatalogEdit);
        var group = await CreateAsync(client, "Крепёж");
        var address = $"{Base}/{id}/groups";
        var results = await Task.WhenAll(client.DeleteAsync($"/api/common-data/{id}"),
            WriteAsync(client, HttpMethod.Put, address, "0", new { groupIds = new[] { group.Id } }));
        Assert.Single(results, item => item.IsSuccessStatusCode);
        if (results[0].IsSuccessStatusCode)
        {
            using var vanished = await client.GetAsync(address);
            Assert.Equal(HttpStatusCode.NotFound, vanished.StatusCode);
        }
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, results[0].StatusCode);
            Assert.Equal([group.Id], (await client.GetFromJsonAsync<Assignments>(address))!.GroupIds);
        }
    }

    [Fact]
    public async Task PositionArchiveAndAssignmentRespectTheLockedCardState()
    {
        var id = await SeedCardAsync();
        using var client = await EditorAsync(CorePermissions.CatalogEdit);
        var group = await CreateAsync(client, "Крепёж");
        var address = $"{Base}/{id}/groups";
        var results = await Task.WhenAll(client.PostAsync($"/api/common-data/{id}/archive", null),
            WriteAsync(client, HttpMethod.Put, address, "0", new { groupIds = new[] { group.Id } }));
        results[0].EnsureSuccessStatusCode();
        var stored = await client.GetFromJsonAsync<Assignments>(address);
        Assert.Equal("archived", stored!.Ineligibility);
        if (results[1].IsSuccessStatusCode) Assert.Equal([group.Id], stored.GroupIds);
        else
        {
            Assert.Equal(HttpStatusCode.Conflict, results[1].StatusCode);
            Assert.Empty(stored.GroupIds);
        }
    }

    private async Task<Guid> SeedCardAsync()
    {
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        return (await OnecNomenclatureApiTests.SeedMatchCardAsync(db, $"Позиция {Guid.NewGuid():N}")).Id;
    }

    private Task<HttpClient> EditorAsync(params string[] extra) =>
        GrantedSignIn.WithPermissionsAsync(fixture, [CorePermissions.CatalogRead, "core.nomenclature.edit", .. extra]);

    private static async Task<Group> CreateAsync(HttpClient client, string name, Guid? parentId = null)
    {
        using var response = await client.PostAsJsonAsync(Groups, new { name, parentId });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Group>())!;
    }

    private static async Task<Assignments> AssignAsync(HttpClient client, Guid id, string version, Guid[] groupIds)
    {
        using var response = await WriteAsync(client, HttpMethod.Put, $"{Base}/{id}/groups", version, new { groupIds });
        response.EnsureSuccessStatusCode();
        return (await response.Content.ReadFromJsonAsync<Assignments>())!;
    }

    private static async Task<HttpResponseMessage> WriteAsync(HttpClient client, HttpMethod method, string address,
        string version, object? body = null)
    {
        using var request = new HttpRequestMessage(method, address);
        request.Headers.TryAddWithoutValidation("If-Match", version);
        if (body is not null) request.Content = JsonContent.Create(body);
        return await client.SendAsync(request);
    }

    private sealed record Group(Guid Id, string Version, string[] Path);
    private sealed record Assignments(string Version, Guid[] GroupIds, string? Ineligibility);
}
