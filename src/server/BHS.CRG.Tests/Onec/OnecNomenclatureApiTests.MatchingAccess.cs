using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Identity;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging.Abstractions;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    [Fact]
    public async Task Matching_requires_the_catalog_and_paginates_only_nomenclature_and_its_dependencies()
    {
        const string externalName = "Внешнее имя из УНФ";
        const string localName = "Закрытое имя локальной карточки";
        var source = Guid.NewGuid();
        var firstKey = Guid.Parse("10000000-0000-0000-0000-000000000001");
        var key = Guid.Parse("10000000-0000-0000-0000-000000000002");
        using var host = Host(source, new MetadataSource());
        using var client = await MatchOperatorAsync(host);
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecRead, CorePermissions.CatalogRead);
        using var workOnly = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecRead, CorePermissions.WorkTypesEdit);
        using var legacyOnly = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead);
        using var oldOperator = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead,
            CorePermissions.OnecNomenclatureRefresh, CorePermissions.CatalogRead, CorePermissions.CatalogEdit,
            CorePermissions.ConstructionsEdit, CorePermissions.WorkTypesEdit, CorePermissions.UnitsEdit);
        using var historian = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecRead,
            CorePermissions.CatalogRead, CorePermissions.OnecHistoryRead);
        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        await SynchronizeOldPermissionCatalogAsync(scope.ServiceProvider, db);
        var card = await SeedMatchCardAsync(db, localName);
        var unit = Guid.NewGuid();
        var generation = await PublishMatchesAsync(db, source, new OnecNode { RefKey = firstKey, UnitKey = unit },
            new OnecNode { RefKey = key, Description = externalName, Article = "УНФ-42" },
            new OnecNode { RefKey = unit, Kind = OnecEntityKind.Unit, Description = "м" },
            new OnecNode { RefKey = Guid.NewGuid(), Kind = OnecEntityKind.Unit, Description = "Самостоятельная единица" });
        await SelectMatchSourceAsync(db, source);
        db.OnecAttempts.Add(new OnecAttempt
        {
            Id = Guid.NewGuid(), SourceId = source, SettingsVersion = Guid.NewGuid(),
            Status = OnecAttemptStatus.Succeeded, NomenclatureCount = 2, UnitCount = 257,
            CreatedAt = DateTimeOffset.UtcNow, FinishedAt = DateTimeOffset.UtcNow
        });
        await db.SaveChangesAsync();
        var path = MatchPath(source, generation, key);
        foreach (var restricted in new[] { workOnly, legacyOnly })
        {
            foreach (var address in new[] { path, Root + "/status", Root + "/attempts", Root + "/snapshot",
                Root + "/match-targets", $"{Root}/matches/{source}/missing?generationId={generation}" })
                Assert.Equal(HttpStatusCode.Forbidden, (await restricted.GetAsync(address)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await restricted.PostAsync(Root + "/refresh", null)).StatusCode);
        }
        Assert.Equal(HttpStatusCode.Forbidden, (await oldOperator.GetAsync(Root + "/attempts")).StatusCode);
        var oldStatus = await oldOperator.GetFromJsonAsync<JsonElement>(Root + "/status");
        Assert.Equal(JsonValueKind.Null, oldStatus.GetProperty("lastSuccess").ValueKind);
        Assert.Equal(JsonValueKind.Null, oldStatus.GetProperty("lastAttempt").GetProperty("unitCount").ValueKind);
        var attempts = await historian.GetFromJsonAsync<JsonElement>(Root + "/attempts");
        var historic = Assert.Single(attempts.GetProperty("items").EnumerateArray());
        Assert.Equal(2, historic.GetProperty("nomenclatureCount").GetInt32());
        Assert.Equal(JsonValueKind.Null, historic.GetProperty("unitCount").ValueKind);
        // Запуск прошёл ворота и остановился на выключенном источнике.
        Assert.Equal(HttpStatusCode.Conflict, (await oldOperator.PostAsync(Root + "/refresh", null)).StatusCode);
        var unitsPage = await oldOperator.GetFromJsonAsync<JsonElement>(Root + "/snapshot?kind=Unit&limit=1");
        Assert.Equal(unit, Assert.Single(unitsPage.GetProperty("items").EnumerateArray()).GetProperty("refKey").GetGuid());
        Assert.Equal(JsonValueKind.Null, unitsPage.GetProperty("nextOffset").ValueKind);

        var initial = await reader.GetFromJsonAsync<JsonElement>(path);
        Assert.False(initial.GetProperty("hasMatch").GetBoolean());
        using var assigned = await ChangeMatchAsync(client, path, card.Id, VersionOf(initial));
        assigned.EnsureSuccessStatusCode();
        var first = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot?limit=1");
        Assert.Equal(generation, first.GetProperty("generationId").GetGuid());
        Assert.False(first.GetProperty("items")[0].GetProperty("hasMatch").GetBoolean());
        var offset = first.GetProperty("nextOffset").GetInt32();
        var page = $"{Root}/snapshot?generationId={generation}&offset={offset}&limit=1";

        var visible = await reader.GetFromJsonAsync<JsonElement>(page);
        var row = Assert.Single(visible.GetProperty("items").EnumerateArray());
        Assert.Equal(key, row.GetProperty("refKey").GetGuid());
        Assert.Equal(externalName, row.GetProperty("description").GetString());
        Assert.Equal("УНФ-42", row.GetProperty("article").GetString());
        Assert.True(row.GetProperty("hasMatch").GetBoolean());
        var summary = row.GetProperty("match");
        Assert.Equal(card.Id, summary.GetProperty("localPositionId").GetGuid());
        Assert.Equal(localName, summary.GetProperty("name").GetString());
        Assert.Equal("eligible", summary.GetProperty("status").GetString());

        var detail = await reader.GetFromJsonAsync<JsonElement>(path);
        Assert.True(detail.GetProperty("hasMatch").GetBoolean());
        Assert.Equal(card.Id, TargetIdOf(detail));
    }

    private static async Task SynchronizeOldPermissionCatalogAsync(IServiceProvider services, AppDbContext db)
    {
        var current = services.GetRequiredService<PermissionCatalog>();
        // Схема БД не меняется. Старое состояние отличается отсутствием новых деклараций.
        var added = current.Codes.Where(code =>
            code.StartsWith("core.onec.", StringComparison.Ordinal) ||
            (code.StartsWith("core.onec-", StringComparison.Ordinal) &&
             !code.StartsWith("core.onec-nomenclature.", StringComparison.Ordinal)) ||
            code == CorePermissions.UnitsEdit).ToArray();
        await db.Permissions.Where(permission => added.Contains(permission.Code)).ExecuteDeleteAsync();
        await PermissionSynchronizer.SyncAsync(db, current, NullLogger.Instance);
        await RoleSynchronizer.SyncAsync(
            services.GetRequiredService<RoleManager<IdentityRole<Guid>>>(), current, NullLogger.Instance);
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

        string[] integration = [CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureMatch];
        string[] editing = [CorePermissions.CatalogEdit, CorePermissions.CatalogRead];
        using var created = await admin.PostAsJsonAsync("/api/roles", new
        {
            title = $"Проверка прав 1С {Guid.NewGuid():N}",
            permissions = integration
        });
        created.EnsureSuccessStatusCode();
        var role = (await created.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        using var catalog = await admin.PostAsJsonAsync("/api/roles", new
        {
            title = $"Проверка прав каталога {Guid.NewGuid():N}",
            permissions = editing
        });
        catalog.EnsureSuccessStatusCode();
        var catalogRole = (await catalog.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("name").GetString();
        var email = $"onec_access_{Guid.NewGuid():N}@test.local";
        const string password = "Passw0rd!Onec";
        using var account = await admin.PostAsJsonAsync("/api/users", new
        {
            email, displayName = "Оператор 1С", password, roles = new[] { role, catalogRole }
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

        using var revoke = await admin.PutAsJsonAsync($"/api/roles/{catalogRole}/permissions",
            new { permissions = new[] { CorePermissions.CatalogEdit } });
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

        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(path)).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await client.GetAsync(Root + "/snapshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await ChangeMatchAsync(client, path, null, seen)).StatusCode);
        var saved = await db.OnecMatches.AsNoTracking().SingleAsync();
        Assert.Equal(card.Id, saved.LocalPositionId);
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
