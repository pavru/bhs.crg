using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Documents;
using BHS.CRG.Application.Schema;
using BHS.CRG.Domain.Catalog;
using BHS.CRG.Domain.Documents;
using BHS.CRG.Domain.Objects;
using BHS.CRG.Domain.Schema;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Mediator;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task Matching_checks_gates_and_serializes_the_first_assignment_on_two_hosts()
    {
        var source = Guid.NewGuid();
        var remote = new MetadataSource();
        var otherRemote = new MetadataSource();
        using var host = Host(source, remote);
        using var other = Host(source, otherRemote);
        using var anonymous = host.CreateClient();
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead, CorePermissions.CatalogRead);
        using var first = await MatchOperatorAsync(host);
        using var second = await MatchOperatorAsync(other);
        using var withoutCatalog = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureMatch);
        using var withoutEdit = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.OnecRead, CorePermissions.OnecMatch, CorePermissions.CatalogRead);
        using var withoutOnec = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogRead);
        Assert.False(host.Services.GetRequiredService<BHS.CRG.Modules.ModuleRegistry>().IsEnabled("costs"));
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var key = Guid.NewGuid();
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = key, Description = "Синтетика" });
        await SelectMatchSourceAsync(db, source);
        var firstCard = await SeedMatchCardAsync(db, "Синтетика");
        var secondCard = await SeedMatchCardAsync(db, "Синтетика 2");
        var path = MatchPath(source, generation, key);

        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Root + "/match-targets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutCatalog.GetAsync(Root + "/match-targets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutOnec.GetAsync(Root + "/match-targets")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutOnec.GetAsync(Root + "/snapshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutOnec.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await withoutOnec.GetAsync(
            $"{Root}/matches/{source}/missing?generationId={generation}")).StatusCode);
        var candidates = await first.GetFromJsonAsync<JsonElement>(Root + "/match-targets");
        Assert.Contains(candidates.GetProperty("items").EnumerateArray(), card => card.GetProperty("id").GetGuid() == firstCard.Id);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(reader, path, firstCard.Id, "1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(reader, path, null, "1")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await first.PostAsync(Root + "/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await first.GetAsync("/api/nomenclature/intake")).StatusCode);
        var snapshot = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        Assert.Equal(JsonValueKind.Null, snapshot.GetProperty("items")[0].GetProperty("match").ValueKind);

        var initial = await reader.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.Null, initial.GetProperty("target").ValueKind);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeMatchAsync(first, path, firstCard.Id, null)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await ChangeMatchAsync(first, path, firstCard.Id, "*")).StatusCode);
        var originalVersion = VersionOf(initial);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(withoutEdit, path, firstCard.Id, originalVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(withoutEdit, path, null, originalVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(withoutCatalog, path, firstCard.Id, originalVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(withoutCatalog, path, Guid.NewGuid(), originalVersion)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(withoutCatalog, path, Guid.Empty, null)).StatusCode);
        Assert.False(await db.OnecMatches.AnyAsync());
        var beforeWrite = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        var writes = await Task.WhenAll(ChangeMatchAsync(first, path, firstCard.Id, originalVersion),
            ChangeMatchAsync(second, path, secondCard.Id, originalVersion));
        var won = writes[0].StatusCode == HttpStatusCode.OK ? 0 : 1;
        Assert.Single(writes, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(writes, response => response.StatusCode == HttpStatusCode.Conflict);
        var current = await writes[won].Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(UserIdOf(won == 0 ? first : second), current.GetProperty("changedBy").GetGuid());
        Assert.True(current.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(won == 0 ? firstCard.Id : secondCard.Id, TargetIdOf(current));
        Assert.InRange(current.GetProperty("changedAt").GetDateTimeOffset(), beforeWrite, DateTimeOffset.UtcNow);
        Assert.Equal(1, await db.OnecMatches.CountAsync());

        var replaced = await ChangeMatchAsync(first, path, won == 0 ? secondCard.Id : firstCard.Id, VersionOf(current));
        replaced.EnsureSuccessStatusCode();
        var replacement = await replaced.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(withoutCatalog, path,
            won == 0 ? firstCard.Id : secondCard.Id, VersionOf(replacement))).StatusCode);
        var removed = await ChangeMatchAsync(second, path, null, VersionOf(replacement));
        removed.EnsureSuccessStatusCode();
        var empty = await removed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("target").ValueKind);
        Assert.Equal(UserIdOf(second), empty.GetProperty("changedBy").GetGuid());
        Assert.NotEqual(originalVersion, VersionOf(empty));
        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(first, path, firstCard.Id, originalVersion)).StatusCode);
        Assert.Equal(0, remote.Requests + otherRemote.Requests);
        Assert.False(await db.OnecSettings.Select(row => row.Enabled).SingleAsync());
        Assert.Equal("Синтетика", await db.OnecNodes.Select(row => row.Description).SingleAsync());
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("markedForDeletion")]
    [InlineData("folder")]
    [InlineData("archived")]
    [InlineData("unavailable")]
    public async Task Matching_removes_an_existing_link_even_when_a_side_is_ineligible(string problem)
    {
        var source = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead, CorePermissions.CatalogRead);
        using var remover = await MatchOperatorAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var key = Guid.NewGuid();
        var card = await SeedMatchCardAsync(db, "Тестовая карточка");
        var node = new OnecNode { RefKey = key };
        var generation = await PublishMatchesAsync(db, source, node);
        await SelectMatchSourceAsync(db, source);
        var path = MatchPath(source, generation, key);
        var initial = await client.GetFromJsonAsync<JsonElement>(path);
        using var assigned = await ChangeMatchAsync(client, path, card.Id, VersionOf(initial));
        assigned.EnsureSuccessStatusCode();
        var priorGeneration = VersionOf(await assigned.Content.ReadFromJsonAsync<JsonElement>());
        var priorPath = path;

        if (problem is "archived")
            await scope.ServiceProvider.GetRequiredService<IMediator>().Send(new SetRecordArchiveCommand(card.Id, true));
        else if (problem is "unavailable")
            await db.DomainObjects.Where(row => row.Id == card.Id)
                .ExecuteUpdateAsync(set => set.SetProperty(row => row.ScopeLevel, CatalogScope.Construction));
        else
        {
            OnecNode[] nodes = problem == "missing" ? [] :
                [new OnecNode { RefKey = key, IsFolder = problem == "folder", DeletionMark = problem == "markedForDeletion" }];
            generation = await PublishMatchesAsync(db, source, nodes);
            path = MatchPath(source, generation, key);
        }

        var current = await client.GetFromJsonAsync<JsonElement>(path);
        var target = current.GetProperty("target");
        Assert.Equal(card.Id, target.GetProperty("localPositionId").GetGuid());
        var localProblem = problem is "archived" or "unavailable";
        Assert.Equal(problem, (localProblem ? target.GetProperty("status") : current.GetProperty("externalStatus")).GetString());
        var missingPath = $"{Root}/matches/{source}/missing?generationId={generation}";
        var version = VersionOf(current);
        if (problem == "missing")
        {
            using var oldContext = await ChangeMatchAsync(remover, priorPath, null, priorGeneration);
            Assert.Equal(HttpStatusCode.Conflict, oldContext.StatusCode);
            Assert.Equal("generation-changed", (await oldContext.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            using var oldVersion = await ChangeMatchAsync(remover, path, null, priorGeneration);
            Assert.Equal(HttpStatusCode.Conflict, oldVersion.StatusCode);
            Assert.Equal("match-changed", (await oldVersion.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());

            var missing = await remover.GetFromJsonAsync<JsonElement>(missingPath);
            var entry = Assert.Single(missing.GetProperty("items").EnumerateArray());
            Assert.True(entry.GetProperty("hasMatch").GetBoolean());
            Assert.Equal(card.Id, TargetIdOf(entry));
            Assert.Equal(version, VersionOf(entry));
            version = VersionOf(entry);
        }
        else
        {
            var snapshot = await reader.GetFromJsonAsync<JsonElement>($"{Root}/snapshot?generationId={generation}");
            var row = Assert.Single(snapshot.GetProperty("items").EnumerateArray());
            Assert.True(row.GetProperty("hasMatch").GetBoolean());
            Assert.Equal(card.Id, row.GetProperty("match").GetProperty("localPositionId").GetGuid());
        }

        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(client, path, card.Id, version)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(reader, path, null, version)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(remover, path, null, "1")).StatusCode);
        var beforeRemoval = DateTimeOffset.UtcNow.AddMilliseconds(-1);
        using var removed = await ChangeMatchAsync(remover, path, null, version);
        removed.EnsureSuccessStatusCode();
        var empty = await removed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(empty.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("target").ValueKind);
        Assert.Equal(UserIdOf(remover), empty.GetProperty("changedBy").GetGuid());
        Assert.InRange(empty.GetProperty("changedAt").GetDateTimeOffset(), beforeRemoval, DateTimeOffset.UtcNow);
        Assert.NotEqual(version, VersionOf(empty));
        Assert.Null(await db.OnecMatches.Select(row => row.LocalPositionId).SingleAsync());
        if (problem == "missing")
        {
            var remaining = await remover.GetFromJsonAsync<JsonElement>(missingPath);
            Assert.Empty(remaining.GetProperty("items").EnumerateArray());
            Assert.Equal(HttpStatusCode.NotFound, (await remover.GetAsync(path)).StatusCode);
        }
    }

    [Fact]
    public async Task Matching_choices_exclude_archived_and_non_system_targets()
    {
        var source = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var key = Guid.NewGuid();
        var live = await SeedMatchCardAsync(db, "Действующая");
        var subtype = DocumentType.Create("Подтип", "OnecTestSubtype", DocumentTypeKind.Composite, live.CompositeTypeId,
            JsonDocument.Parse("""{"fields":[]}"""), TypeOwner.Core, TypeVisibility.Shared);
        db.DocumentTypes.Add(subtype);
        var descendant = DomainObject.Create(subtype.Id, "Запись подтипа", JsonDocument.Parse("{}"), CatalogScope.System,
            null, ["синтетический алиас"]);
        db.DomainObjects.Add(descendant);
        await db.SaveChangesAsync();
        var archived = await SeedMatchCardAsync(db, "В архиве");
        var other = await SeedMatchCardAsync(db, "На стройке");
        var mediator = scope.ServiceProvider.GetRequiredService<IMediator>();
        await mediator.Send(new SetRecordArchiveCommand(archived.Id, true));
        await db.DomainObjects.Where(row => row.Id == other.Id)
            .ExecuteUpdateAsync(set => set.SetProperty(row => row.ScopeLevel, CatalogScope.Construction));
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = key });
        await SelectMatchSourceAsync(db, source);
        var result = await client.GetFromJsonAsync<JsonElement>(Root + "/match-targets?q=синтетический");
        Assert.Equal(new[] { live.Id, descendant.Id }.Order(), result.GetProperty("items").EnumerateArray()
            .Select(row => row.GetProperty("id").GetGuid()).Order());

        var path = MatchPath(source, generation, key);
        var version = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        foreach (var target in new[] { archived.Id, other.Id, Guid.NewGuid() })
            Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(client, path, target, version)).StatusCode);

        (await ChangeMatchAsync(client, path, descendant.Id, version)).EnsureSuccessStatusCode();
        version = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        var directory = await db.DocumentTypes.SingleAsync(row => row.Id == live.CompositeTypeId);
        directory.UpdateSchema(JsonDocument.Parse("""{"fields":[]}"""));
        await db.SaveChangesAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(Root + "/match-targets")).StatusCode);
        var rejected = await ChangeMatchAsync(client, path, live.Id, version);
        Assert.Equal("target-role-unavailable", (await rejected.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
    }

    [Theory]
    [InlineData("number", "12345", "12345")]
    [InlineData("string", "\"00123\"", "00123")]
    public async Task Matching_choices_return_tagged_articles_as_strings(string fieldType, string storedArticle, string expected)
    {
        using var host = Host(Guid.NewGuid(), new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var name = $"Карточка артикула {Guid.NewGuid():N}";
        var card = await SeedMatchCardAsync(db, name);
        var directory = await db.DocumentTypes.SingleAsync(row => row.Id == card.CompositeTypeId);
        directory.UpdateSchema(JsonDocument.Parse($$"""
            {"tags":["role.nomenclature"],"fields":[
              {"key":"Артикул","type":"{{fieldType}}","title":"Артикул","tags":["nomenclature.article"]}
            ]}
            """));
        card.SetData(JsonDocument.Parse($$"""{"Артикул":{{storedArticle}}}"""));
        await db.SaveChangesAsync();

        var result = await client.GetFromJsonAsync<JsonElement>(Root + "/match-targets?q=" + Uri.EscapeDataString(name));

        var target = Assert.Single(result.GetProperty("items").EnumerateArray());
        Assert.Equal(card.Id, target.GetProperty("id").GetGuid());
        Assert.Equal(expected, target.GetProperty("article").GetString());
    }

    [Fact]
    public async Task Matching_keeps_links_independent_across_sources_and_snapshot_generations()
    {
        var source = Guid.NewGuid();
        var other = Guid.NewGuid();
        var firstKey = Guid.NewGuid();
        var secondKey = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogEdit, CorePermissions.CatalogPurge);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var first = await SeedMatchCardAsync(db, "Первая");
        var second = await SeedMatchCardAsync(db, "Вторая");
        var original = await PublishMatchesAsync(db, source, new OnecNode { RefKey = firstKey, Description = "Старое имя" },
            new OnecNode { RefKey = secondKey });
        await SelectMatchSourceAsync(db, source);
        foreach (var key in new[] { firstKey, secondKey })
        {
            var path = MatchPath(source, original, key);
            var initial = await client.GetFromJsonAsync<JsonElement>(path);
            (await ChangeMatchAsync(client, path, first.Id, VersionOf(initial))).EnsureSuccessStatusCode();
        }
        var originalPath = MatchPath(source, original, firstKey);
        var stale = VersionOf(await client.GetFromJsonAsync<JsonElement>(originalPath));

        var renamed = await PublishMatchesAsync(db, source,
            new OnecNode { RefKey = firstKey, Description = "Новое имя", ParentKey = Guid.NewGuid() });
        var renamedPath = MatchPath(source, renamed, firstKey);
        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(client, originalPath, null, stale)).StatusCode);
        Assert.Equal(first.Id, TargetIdOf(await client.GetFromJsonAsync<JsonElement>(renamedPath)));
        var snapshot = await client.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        Assert.Equal("Новое имя", snapshot.GetProperty("items")[0].GetProperty("description").GetString());
        Assert.Equal(first.Id, snapshot.GetProperty("items")[0].GetProperty("match").GetProperty("localPositionId").GetGuid());

        var empty = await PublishMatchesAsync(db, source);
        var firstPage = await client.GetFromJsonAsync<JsonElement>($"{Root}/matches/{source}/missing?generationId={empty}&limit=1");
        var offset = firstPage.GetProperty("nextOffset").GetInt32();
        var secondPage = await client.GetFromJsonAsync<JsonElement>($"{Root}/matches/{source}/missing?generationId={empty}&limit=1&offset={offset}");
        Assert.NotEqual(firstPage.GetProperty("items")[0].GetProperty("refKey").GetGuid(),
            secondPage.GetProperty("items")[0].GetProperty("refKey").GetGuid());
        var returned = await PublishMatchesAsync(db, source, new OnecNode { RefKey = firstKey });
        var returnedPath = MatchPath(source, returned, firstKey);
        var beforeSwitch = VersionOf(await client.GetFromJsonAsync<JsonElement>(returnedPath));
        var independent = await PublishMatchesAsync(db, other, new OnecNode { RefKey = firstKey });
        await SelectMatchSourceAsync(db, other);
        Assert.Equal(HttpStatusCode.Conflict, (await client.GetAsync(returnedPath)).StatusCode);
        var otherPath = MatchPath(other, independent, firstKey);
        var otherInitial = await client.GetFromJsonAsync<JsonElement>(otherPath);
        Assert.Equal(JsonValueKind.Null, otherInitial.GetProperty("target").ValueKind);
        (await ChangeMatchAsync(client, otherPath, second.Id, VersionOf(otherInitial))).EnsureSuccessStatusCode();

        var deletePath = $"/api/common-data/{first.Id}";
        Assert.Equal(HttpStatusCode.Conflict, (await editor.DeleteAsync(deletePath)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict,
            (await editor.PostAsJsonAsync(deletePath + "/purge", new { references = 0 })).StatusCode);
        using var batchRefusal = await editor.PostAsJsonAsync("/api/common-data/purge-batch",
            new { records = new[] { new { id = first.Id, references = 0 } }, references = 0 });
        Assert.Equal(HttpStatusCode.Conflict, batchRefusal.StatusCode);
        var batch = await batchRefusal.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Contains("сопоставления номенклатуры 1С",
            batch.GetProperty("preview").GetProperty("excluded")[0].GetProperty("reason").GetString());
        await SelectMatchSourceAsync(db, source);
        var restored = await client.GetFromJsonAsync<JsonElement>(returnedPath);
        Assert.Equal(first.Id, TargetIdOf(restored));
        Assert.Equal(HttpStatusCode.Conflict, (await ChangeMatchAsync(client, returnedPath, null, beforeSwitch)).StatusCode);
        (await ChangeMatchAsync(client, returnedPath, null, VersionOf(restored))).EnsureSuccessStatusCode();
        var missingPath = MatchPath(source, returned, secondKey);
        (await ChangeMatchAsync(client, missingPath, null,
            VersionOf(await client.GetFromJsonAsync<JsonElement>(missingPath)))).EnsureSuccessStatusCode();
        Assert.Equal(HttpStatusCode.NoContent, (await editor.DeleteAsync(deletePath)).StatusCode);
    }

    internal static async Task<DomainObject> SeedMatchCardAsync(AppDbContext db, string name, bool archived = false)
    {
        var types = await db.DocumentTypes.ToListAsync();
        var root = RoleResolution.Role(FunctionalTag.RoleNomenclature, types).Root;
        if (root is null)
        {
            root = DocumentType.Create("Справочник 1С", "OnecTestDirectory", DocumentTypeKind.Composite, null,
                JsonDocument.Parse("""{"tags":["role.nomenclature"],"fields":[]}"""),
                TypeOwner.Core, TypeVisibility.Shared);
            db.DocumentTypes.Add(root);
        }
        var now = DateTimeOffset.UtcNow;
        var card = DomainObject.Restore(Guid.NewGuid(), root.Id, name, JsonDocument.Parse("{}"),
            CatalogScope.System, null, now, now, ["синтетический алиас"], archived ? now : null);
        db.DomainObjects.Add(card);
        await db.SaveChangesAsync();
        return card;
    }

    internal static Task<Guid> PublishMatchesAsync(AppDbContext db, Guid sourceId, params OnecNode[] nodes) =>
        PublishMatchesAsync(db, sourceId, Guid.NewGuid(), nodes);

    private static async Task<Guid> PublishMatchesAsync(AppDbContext db, Guid sourceId, Guid id, params OnecNode[] nodes)
    {
        var source = await db.OnecSources.FindAsync(sourceId);
        if (source is null)
        {
            source = new OnecSource { Id = sourceId, Profile = Profile };
            db.OnecSources.Add(source);
        }
        source.CurrentGenerationId = id;
        db.OnecGenerations.Add(new OnecGeneration
            { Id = id, SourceId = sourceId, PublishedAt = DateTimeOffset.UtcNow, Kind = OnecSnapshotKind.Nomenclature });
        foreach (var node in nodes)
        {
            node.GenerationId = id;
            if (node.Kind == OnecEntityKind.Nomenclature)
            {
                node.ItemType = node.IsFolder ? null : "Запас";
                node.VisibleIn = OnecSnapshotScope.Stock;
            }
            if (node.Kind == OnecEntityKind.Unit && nodes.Any(position => position.UnitKey == node.RefKey))
                node.VisibleIn = OnecSnapshotScope.Stock;
            db.OnecNodes.Add(node);
        }
        await db.SaveChangesAsync();
        return id;
    }

    internal static async Task SelectMatchSourceAsync(AppDbContext db, Guid source)
    {
        var setting = await db.OnecSettings.SingleAsync();
        setting.SourceId = source;
        setting.Profile = Profile;
        setting.Version = Guid.NewGuid();
        await db.SaveChangesAsync();
    }

    private static Task<HttpClient> MatchOperatorAsync(Microsoft.AspNetCore.Mvc.Testing.WebApplicationFactory<Program> host) =>
        GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead,
            CorePermissions.OnecNomenclatureMatch, CorePermissions.CatalogRead, CorePermissions.CatalogEdit);

    internal static string MatchPath(Guid source, Guid generation, Guid key) =>
        $"{Root}/matches/{source}/positions/{key}?generationId={generation}";

    internal static string VersionOf(JsonElement detail) => detail.GetProperty("version").GetString()!;
    private static Guid TargetIdOf(JsonElement detail) => detail.GetProperty("target").GetProperty("localPositionId").GetGuid();

    internal static async Task<HttpResponseMessage> ChangeMatchAsync(HttpClient client, string path, Guid? id, string? version)
    {
        using var request = new HttpRequestMessage(id is null ? HttpMethod.Delete : HttpMethod.Put, path);
        if (id is not null) request.Content = JsonContent.Create(new { localPositionId = id });
        if (version is not null) request.Headers.TryAddWithoutValidation("If-Match", version);
        return await client.SendAsync(request);
    }
}
