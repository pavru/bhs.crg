using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Backup;
using BHS.CRG.Infrastructure.Backup;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Tests.Support;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task NomenclatureGroups_PublishedExternalFolderCanMoveWithoutTouchingLocalPairsOrMatch()
    {
        var source = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        Assert.False(host.Services.GetRequiredService<ModuleRegistry>().IsEnabled("costs"));
        using var client = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead,
            CorePermissions.OnecNomenclatureMatch, CorePermissions.CatalogRead, CorePermissions.CatalogEdit, "core.nomenclature.edit");
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var folder = Guid.NewGuid();
        var key = Guid.NewGuid();
        var generation = await PublishMatchesAsync(db, source,
            new OnecNode { RefKey = folder, Description = "Старая папка", IsFolder = true },
            new OnecNode { RefKey = key, ParentKey = folder, Description = "Внешняя скоба" });
        await SelectMatchSourceAsync(db, source);
        var card = await SeedMatchCardAsync(db, "Локальная скоба");
        var matchPath = MatchPath(source, generation, key);
        var original = await client.GetFromJsonAsync<JsonElement>(matchPath);
        using var matched = await ChangeMatchAsync(client, matchPath, card.Id, VersionOf(original));
        matched.EnsureSuccessStatusCode();

        var first = await CreateGroup("Электромонтаж");
        var second = await CreateGroup("Слаботочные системы");
        var address = $"/api/nomenclature/{card.Id}/groups";
        var both = await Assign("0", [first, second]);

        var parent = Guid.NewGuid();
        var freshGeneration = await PublishMatchesAsync(db, source,
            new OnecNode { RefKey = parent, Description = "Поставка", IsFolder = true },
            new OnecNode { RefKey = folder, ParentKey = parent, Description = "Новая папка", IsFolder = true },
            new OnecNode { RefKey = key, ParentKey = folder, Description = "Внешняя скоба" });
        var snapshot = await client.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        var renamed = Assert.Single(snapshot.GetProperty("items").EnumerateArray(),
            item => item.GetProperty("refKey").GetGuid() == folder);
        Assert.Equal("Новая папка", renamed.GetProperty("description").GetString());
        Assert.Equal(parent, renamed.GetProperty("parentKey").GetGuid());
        var after = await client.GetFromJsonAsync<JsonElement>(address);
        Assert.Equal(new[] { first, second }.Order(), GroupIds(after).Order());
        Assert.Equal(VersionOf(both), VersionOf(after));

        var kept = await Assign(VersionOf(after), [second]);
        Assert.Equal([second], GroupIds(kept));
        Assert.Equal(card.Id, TargetIdOf(await client.GetFromJsonAsync<JsonElement>(MatchPath(source, freshGeneration, key))));

        var (archive, _) = await scope.ServiceProvider.GetRequiredService<BackupService>().ExportAsync(BackupScope.Full);
        await using var saved = archive;
        await fixture.ResetDatabaseAsync();
        using var target = host.Services.CreateScope();
        var report = await target.ServiceProvider.GetRequiredService<BackupService>().ImportAsync(saved);
        Assert.True(report.Success, string.Join("\n", report.Warnings));
        Assert.Contains(report.ProjectSections!, section => section.Label == "Локальные группы номенклатуры" && section.Created == 2);
        Assert.Contains(report.ProjectSections!, section => section.Label == "Назначения групп номенклатуры" && section.Created == 1);
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.CatalogRead, CorePermissions.OnecNomenclatureRead);
        var restored = await reader.GetFromJsonAsync<JsonElement>(address);
        Assert.Equal([second], GroupIds(restored));
        Assert.Equal(card.Id, TargetIdOf(await reader.GetFromJsonAsync<JsonElement>(MatchPath(source, freshGeneration, key))));
        Assert.Equal(freshGeneration, (await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot"))
            .GetProperty("generationId").GetGuid());

        async Task<Guid> CreateGroup(string name)
        {
            using var response = await client.PostAsJsonAsync("/api/nomenclature/groups", new { name });
            response.EnsureSuccessStatusCode();
            return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("id").GetGuid();
        }

        async Task<JsonElement> Assign(string version, Guid[] groupIds)
        {
            using var request = new HttpRequestMessage(HttpMethod.Put, address) { Content = JsonContent.Create(new { groupIds }) };
            request.Headers.TryAddWithoutValidation("If-Match", version);
            using var response = await client.SendAsync(request);
            response.EnsureSuccessStatusCode();
            return await response.Content.ReadFromJsonAsync<JsonElement>();
        }

        static Guid[] GroupIds(JsonElement result) => [.. result.GetProperty("groupIds").EnumerateArray().Select(id => id.GetGuid())];
    }
}
