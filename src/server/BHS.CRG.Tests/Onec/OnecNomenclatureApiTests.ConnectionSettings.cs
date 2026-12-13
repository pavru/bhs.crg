using System.Net;
using System.Net.Http.Json;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Activity;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.DataProtection;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureApiTests
{
    private const string SettingsPath = Root + "/settings";

    [Fact]
    public async Task Managed_checks_validate_collections_and_never_reuse_the_password_on_changed_credentials()
    {
        await using var remote = await OnecSettingsPublication.StartAsync();
        await using var another = await OnecSettingsPublication.StartAsync();
        remote.Empty = true;
        using var admin = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.SystemManage);
        using var operatorClient = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.OnecNomenclatureRead);
        var initial = await ReadSettingsAsync(admin);
        var version = Version(initial);
        var form = Draft("save", remote.Root);
        Assert.Equal(HttpStatusCode.Forbidden, (await CheckAsync(operatorClient, version, form)).StatusCode);
        foreach (var operation in new[] { "save", "migrate", "enable", "disable", "replace", "return" })
        {
            var request = Draft(operation, remote.Root);
            Assert.Equal(HttpStatusCode.Forbidden, (await PutAsync(operatorClient, version, request)).StatusCode);
            Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(SettingsPath, request)).StatusCode);
            Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(admin, Guid.NewGuid(), request)).StatusCode);
        }
        Assert.Equal(0, remote.Requests);

        Assert.Equal(HttpStatusCode.OK, (await CheckAsync(admin, version, form)).StatusCode);
        Assert.Equal(6, remote.Requests);
        Assert.Equal(initial.GetRawText(), (await ReadSettingsAsync(admin)).GetRawText());

        remote.MissingItemType = true;
        var incompatible = await CheckAsync(admin, version, form);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, incompatible.StatusCode);
        var diagnostics = await incompatible.Content.ReadFromJsonAsync<JsonElement>();
        var directions = diagnostics.GetProperty("directions");
        Assert.Equal("incompatible-metadata", directions.GetProperty("stock").GetString());
        Assert.Equal("incompatible-metadata", directions.GetProperty("work-types").GetString());
        Assert.False(directions.TryGetProperty("projects", out _));
        Assert.Equal(initial.GetRawText(), (await ReadSettingsAsync(admin)).GetRawText());
        remote.MissingItemType = false;

        using var dbScope = fixture.Services.CreateScope();
        var db = dbScope.ServiceProvider.GetRequiredService<AppDbContext>();
        Assert.False(await db.OnecSources.AnyAsync());
        Assert.False(await db.OnecAttempts.AnyAsync());
        Assert.False(await db.OnecGenerations.AnyAsync());

        var saved = await SaveAsync(admin, version, form);
        Assert.True(saved.GetProperty("hasPassword").GetBoolean());
        Assert.True(saved.GetProperty("passwordAvailable").GetBoolean());
        Assert.DoesNotContain(OnecSettingsPublication.Password, saved.GetRawText());
        var stored = await db.OnecSettings.AsNoTracking().SingleAsync();
        Assert.NotNull(stored.ProtectedPassword);
        Assert.DoesNotContain(OnecSettingsPublication.Password, stored.ProtectedPassword!);
        Assert.DoesNotContain(stored.ProtectedPassword!, (await ReadSettingsAsync(admin)).GetRawText());
        var journal = dbScope.ServiceProvider.GetRequiredService<IActivityLog>();
        var audit = await journal.LastAsync(ActivityActions.OnecConnectionChanged);
        Assert.NotNull(audit);
        Assert.Equal(UserIdOf(admin), audit.ActorId);
        Assert.Equal(stored.SourceId?.ToString("D"), audit.TargetId);
        Assert.Equal("Реквизиты сохранены", audit.After);

        Assert.Equal(HttpStatusCode.OK, (await CheckAsync(admin, Version(saved), Draft("save", remote.Root, ""))).StatusCode);
        var requests = remote.Requests;
        Assert.Equal("password-required", await CodeAsync(CheckAsync(admin, Version(saved), Draft("save", another.Root, ""))));
        Assert.Equal("password-required", await CodeAsync(CheckAsync(admin, Version(saved),
            Draft("save", remote.Root, "", "changed-login"))));
        Assert.Equal("password-required", await CodeAsync(CheckAsync(admin, Version(saved), Draft("replace", remote.Root, ""))));
        Assert.Equal(requests, remote.Requests);
        Assert.Equal(0, another.Requests);

        remote.DenyCollection = true;
        Assert.Equal("source-access-denied", await CodeAsync(CheckAsync(admin, Version(saved), form)));
        Assert.Equal("source-access-denied", await CodeAsync(PutAsync(admin, Version(saved), form)));
        Assert.Equal(Version(saved), Version(await ReadSettingsAsync(admin)));
        Assert.Equal(stored.ProtectedPassword, await db.OnecSettings.Select(s => s.ProtectedPassword).SingleAsync());

        remote.DenyCollection = false;
        using var changedKey = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new OnecPasswordProtector(new EphemeralDataProtectionProvider()))));
        using var otherAdmin = await GrantedSignIn.WithPermissionsAsync(changedKey, CorePermissions.SystemManage);
        Assert.False((await ReadSettingsAsync(otherAdmin)).GetProperty("passwordAvailable").GetBoolean());
        requests = remote.Requests;
        Assert.Equal("password-required", await CodeAsync(CheckAsync(otherAdmin, Version(saved), Draft("save", remote.Root, ""))));
        Assert.Equal(requests, remote.Requests);
        Assert.True((await SaveAsync(otherAdmin, Version(saved), form)).GetProperty("passwordAvailable").GetBoolean());
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task Transfer_keeps_identity_and_enabled_state_even_with_legacy_configuration_on_restart(bool enabled)
    {
        await using var remote = await OnecSettingsPublication.StartAsync();
        var configured = Guid.NewGuid();
        using var host = LegacyHost(configured, remote.Root);
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.SystemManage);
        var initial = await ReadSettingsAsync(admin);
        Assert.True(initial.GetProperty("legacyAvailable").GetBoolean());
        if (enabled)
            initial = await SaveAsync(admin, Version(initial), new { enabled, sourceId = configured, profile = Profile });
        var operation = new { operation = "migrate", confirmed = true };

        remote.DenyCollection = true;
        Assert.Equal("source-access-denied", await CodeAsync(PutAsync(admin, Version(initial), operation)));
        Assert.Equal(initial.GetRawText(), (await ReadSettingsAsync(admin)).GetRawText());
        remote.DenyCollection = false;
        var after = await SaveAsync(admin, Version(initial), operation);
        Assert.Equal(configured, after.GetProperty("sourceId").GetGuid());
        Assert.Equal(enabled, after.GetProperty("enabled").GetBoolean());
        Assert.True(after.GetProperty("managed").GetBoolean());
        Assert.False(after.GetProperty("legacyAvailable").GetBoolean());

        await using var otherRemote = await OnecSettingsPublication.StartAsync();
        using var restarted = LegacyHost(Guid.NewGuid(), otherRemote.Root);
        using var newAdmin = await GrantedSignIn.WithPermissionsAsync(restarted, CorePermissions.SystemManage);
        var read = await ReadSettingsAsync(newAdmin);
        Assert.Equal(configured, read.GetProperty("sourceId").GetGuid());
        Assert.Equal(enabled, read.GetProperty("enabled").GetBoolean());
        Assert.False(read.GetProperty("legacyAvailable").GetBoolean());
        var checkedResult = await CheckAsync(newAdmin, Version(read), Draft("save", remote.Root, ""));
        Assert.True(checkedResult.IsSuccessStatusCode);
        Assert.Equal(0, otherRemote.Requests);
    }

    [Fact]
    public async Task Transfer_refuses_a_mismatched_identity_without_contacting_the_configured_publication()
    {
        await using var remote = await OnecSettingsPublication.StartAsync();
        using var original = LegacyHost(Guid.NewGuid(), remote.Root);
        using var oldAdmin = await GrantedSignIn.WithPermissionsAsync(original, CorePermissions.SystemManage);
        var initial = await ReadSettingsAsync(oldAdmin);
        var saved = await SaveAsync(oldAdmin, Version(initial), new { enabled = true, sourceId = original.Services
            .GetRequiredService<OnecODataOptions>().SourceId, profile = Profile });
        using var changed = LegacyHost(Guid.NewGuid(), remote.Root);
        using var admin = await GrantedSignIn.WithPermissionsAsync(changed, CorePermissions.SystemManage);
        Assert.True((await ReadSettingsAsync(admin)).GetProperty("legacyConflict").GetBoolean());
        var count = remote.Requests;
        Assert.Equal("legacy-source-conflict",
            await CodeAsync(PutAsync(admin, Version(saved), new { operation = "migrate", confirmed = true })));
        Assert.Equal(Version(saved), Version(await ReadSettingsAsync(admin)));
        Assert.Equal(count, remote.Requests);
    }

    [Fact]
    public async Task Managed_transport_refuses_redirects_and_untrusted_certificates()
    {
        await using var origin = await OnecSettingsPublication.StartAsync();
        await using var destination = await OnecSettingsPublication.StartAsync();
        await using var untrusted = await OnecSettingsPublication.StartAsync(tls: true);
        origin.RedirectTo = destination.Root + "$metadata";
        using var admin = await GrantedSignIn.WithPermissionsAsync(fixture, CorePermissions.SystemManage);
        var version = Version(await ReadSettingsAsync(admin));

        Assert.Equal("unexpected-source-response", await CodeAsync(CheckAsync(admin, version, Draft("save", origin.Root))));
        Assert.Equal(1, origin.Requests);
        Assert.Equal(0, destination.Requests);
        Assert.Equal("invalid-route", await CodeAsync(CheckAsync(admin, version, Draft("save", origin.Root, allowHttp: false))));
        Assert.Equal("source-unavailable", await CodeAsync(CheckAsync(admin, version, Draft("save", untrusted.Root, allowHttp: false))));
        Assert.Equal(0, untrusted.Requests);
    }

    private WebApplicationFactory<Program> LegacyHost(Guid source, string root)
        => fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
            services.AddSingleton(new OnecODataOptions
            {
                SourceId = source, BaseUrl = root, AllowedAddresses = ["127.0.0.1"], AllowLocalHttp = true,
                Username = OnecSettingsPublication.Login, Password = OnecSettingsPublication.Password,
            })));

    private static object Draft(string operation, string root, string password = OnecSettingsPublication.Password,
        string username = OnecSettingsPublication.Login, bool allowHttp = true, Guid? sourceId = null)
        => new { operation, baseUrl = root, username, password, allowLocalHttp = allowHttp, confirmed = true, sourceId };

    private static Task<JsonElement> ReadSettingsAsync(HttpClient client) => client.GetFromJsonAsync<JsonElement>(SettingsPath);
    private static Guid Version(JsonElement json) => json.GetProperty("version").GetGuid();

    private static async Task<HttpResponseMessage> CheckAsync(HttpClient client, Guid version, object draft)
    {
        using var request = new HttpRequestMessage(HttpMethod.Post, SettingsPath + "/check") { Content = JsonContent.Create(draft) };
        request.Headers.IfMatch.ParseAdd($"\"{version:D}\"");
        return await client.SendAsync(request);
    }

    private static async Task<JsonElement> SaveAsync(HttpClient client, Guid version, object draft)
    {
        using var response = await PutAsync(client, version, draft);
        Assert.True(response.IsSuccessStatusCode, await response.Content.ReadAsStringAsync());
        return await response.Content.ReadFromJsonAsync<JsonElement>();
    }

    private static async Task<string?> CodeAsync(Task<HttpResponseMessage> pending)
    {
        using var response = await pending;
        return (await response.Content.ReadFromJsonAsync<JsonElement>()).GetProperty("code").GetString();
    }
}
