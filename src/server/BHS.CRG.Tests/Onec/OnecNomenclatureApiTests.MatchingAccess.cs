using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task Matching_snapshot_keeps_external_pages_and_hides_only_local_summaries()
    {
        const string externalName = "Внешнее имя из УНФ";
        const string localName = "Закрытое имя локальной карточки";
        var source = Guid.NewGuid();
        var firstKey = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var key = Guid.Parse("10000000-0000-0000-0000-000000000002");
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await SeedMatchCardAsync(db, localName);
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = firstKey },
            new OnecNode { RefKey = key, Description = externalName, Article = "УНФ-42" });
        await SelectMatchSourceAsync(db, source);
        var path = MatchPath(source, generation, key);
        var initial = await reader.GetFromJsonAsync<JsonElement>(path);
        Assert.False(initial.GetProperty("hasMatch").GetBoolean());
        using var assigned = await ChangeMatchAsync(client, path, card.Id, VersionOf(initial));
        assigned.EnsureSuccessStatusCode();
        var first = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot?limit=1");
        Assert.Equal(generation, first.GetProperty("generationId").GetGuid());
        Assert.False(first.GetProperty("items")[0].GetProperty("hasMatch").GetBoolean());
        var offset = first.GetProperty("nextOffset").GetInt32();
        var page = $"{Root}/snapshot?generationId={generation}&offset={offset}&limit=1";

        var hidden = await reader.GetFromJsonAsync<JsonElement>(page);
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("nextOffset").ValueKind);
        var row = Assert.Single(hidden.GetProperty("items").EnumerateArray());
        Assert.Equal(key, row.GetProperty("refKey").GetGuid());
        Assert.Equal(externalName, row.GetProperty("description").GetString());
        Assert.Equal("УНФ-42", row.GetProperty("article").GetString());
        Assert.True(row.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(JsonValueKind.Null, row.GetProperty("match").ValueKind);
        Assert.DoesNotContain(card.Id.ToString(), hidden.GetRawText(), StringComparison.OrdinalIgnoreCase);
        var visible = await client.GetFromJsonAsync<JsonElement>(page);
        var summary = visible.GetProperty("items")[0].GetProperty("match");
        Assert.Equal(card.Id, summary.GetProperty("localPositionId").GetGuid());
        Assert.Equal(localName, summary.GetProperty("name").GetString());
        Assert.Equal("eligible", summary.GetProperty("status").GetString());

        var detail = await reader.GetFromJsonAsync<JsonElement>(path);
        Assert.True(detail.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(JsonValueKind.Null, detail.GetProperty("target").ValueKind);
        Assert.Equal(VersionOf(await client.GetFromJsonAsync<JsonElement>(path)), VersionOf(detail));
    }

    [Fact]
    public async Task Matching_revocation_hides_catalog_even_with_a_previously_read_target_and_version()
    {
        var source = Guid.NewGuid();
        var key = Guid.NewGuid();
        using var host = Host(source, new MetadataSource());
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.UsersManage);
        using var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await SeedMatchCardAsync(db, "Закрытая цель");
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = key });
        await SelectMatchSourceAsync(db, source);

        string[] retained = [CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureMatch];
        using var created = await admin.PostAsJsonAsync("/api/roles", new
        {
            title = $"Проверка прав 1С {Guid.NewGuid():N}",
            permissions = retained.Append(CorePermissions.CatalogRead)
        });
        created.EnsureSuccessStatusCode();
        var role = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        var email = $"onec_access_{Guid.NewGuid():N}@test.local";
        const string password = "Passw0rd!Onec";
        using var account = await admin.PostAsJsonAsync("/api/users", new
        {
            email, displayName = "Оператор 1С", password, roles = new[] { role }
        });
        account.EnsureSuccessStatusCode();
        using var login = await client.PostAsJsonAsync("/api/auth/login", new { email, password });
        login.EnsureSuccessStatusCode();
        var session = await login.Content.ReadFromJsonAsync<JsonElement>();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            session.GetProperty("accessToken").GetString());

        var search = Root + "/match-targets";
        var path = MatchPath(source, generation, key);
        var candidates = await client.GetFromJsonAsync<JsonElement>(search);
        Assert.Contains(candidates.GetProperty("items").EnumerateArray(), item => item.GetProperty("id").GetGuid() == card.Id);
        var initial = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        using var assigned = await ChangeMatchAsync(client, path, card.Id, initial);
        assigned.EnsureSuccessStatusCode();
        var before = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(card.Id, TargetIdOf(before));
        var seen = VersionOf(before);

        using var revoke = await admin.PutAsJsonAsync($"/api/roles/{role}/permissions", new { permissions = retained });
        revoke.EnsureSuccessStatusCode();
        using var rejectedToken = await client.GetAsync(path);
        Assert.Equal(HttpStatusCode.Unauthorized, rejectedToken.StatusCode);

        using var refresh = await client.PostAsJsonAsync("/api/auth/refresh",
            new { refreshToken = session.GetProperty("refreshToken").GetString() });
        refresh.EnsureSuccessStatusCode();
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer",
            (await refresh.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("accessToken").GetString());
        using var rejectedSearch = await client.GetAsync(search);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedSearch.StatusCode);
        using var rejectedPut = await ChangeMatchAsync(client, path, card.Id, seen);
        Assert.Equal(HttpStatusCode.Forbidden, rejectedPut.StatusCode);

        var hidden = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.True(hidden.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(JsonValueKind.Null, hidden.GetProperty("target").ValueKind);
        Assert.Equal(seen, VersionOf(hidden));
        using var removed = await ChangeMatchAsync(client, path, null, VersionOf(hidden));
        removed.EnsureSuccessStatusCode();
        var empty = await removed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(empty.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(JsonValueKind.Null, empty.GetProperty("target").ValueKind);
        Assert.Equal(UserIdOf(client), empty.GetProperty("changedBy").GetGuid());
        Assert.NotEqual(seen, VersionOf(empty));
    }

    [Theory]
    [InlineData("")]
    [InlineData("\"")]
    [InlineData("W/\"")]
    public async Task Matching_Get_version_is_the_existing_decimal_token_for_Put_and_Delete(string headerPrefix)
    {
        // Фиксированный вектор выпущенного onec-03 для четырёх GUID и отсутствующей ревизии связи.
        const string publishedToken = "101682667790092759309473341002445495851259220147284340746396221934921119254273";
        var source = Guid.Parse("11111111-1111-1111-1111-111111111111");
        var generation = Guid.Parse("22222222-2222-2222-2222-222222222222");
        var key = Guid.Parse("33333333-3333-3333-3333-333333333333");
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var card = await SeedMatchCardAsync(db, "Карточка для версии");
        await PublishMatchesAsync(db, source, generation, new OnecNode { RefKey = key });
        await SelectMatchSourceAsync(db, source);
        var setting = await db.OnecSettings.SingleAsync();
        setting.Version = Guid.Parse("44444444-4444-4444-4444-444444444444");
        await db.SaveChangesAsync();

        string Header(string version) => headerPrefix.Length == 0 ? version : $"{headerPrefix}{version}\"";
        var path = MatchPath(source, generation, key);
        var detail = await client.GetFromJsonAsync<JsonElement>(path);
        Assert.Equal(JsonValueKind.String, detail.GetProperty("version").ValueKind);
        var first = VersionOf(detail);
        Assert.Equal(publishedToken, first);
        Assert.True(first.All(char.IsAsciiDigit));

        foreach (var invalid in new[] { null, "*", "١٢٣" })
        {
            using var invalidPut = await ChangeMatchAsync(client, path, card.Id, invalid);
            using var invalidDelete = await ChangeMatchAsync(client, path, null, invalid);
            Assert.Equal(HttpStatusCode.BadRequest, invalidPut.StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, invalidDelete.StatusCode);
            Assert.Equal("if-match-required", (await invalidPut.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
            Assert.Equal("if-match-required", (await invalidDelete.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString());
        }

        using var assigned = await ChangeMatchAsync(client, path, card.Id, Header(first));
        assigned.EnsureSuccessStatusCode();
        var current = VersionOf(await client.GetFromJsonAsync<JsonElement>(path));
        Assert.NotEqual(first, current);
        Assert.True(current.All(char.IsAsciiDigit));
        using var removed = await ChangeMatchAsync(client, path, null, Header(current));
        removed.EnsureSuccessStatusCode();
        var empty = await removed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.False(empty.GetProperty("hasMatch").GetBoolean());
        Assert.NotEqual(current, VersionOf(empty));
    }
}
