using System.IdentityModel.Tokens.Jwt;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Domain.Jobs;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Tests.Common;
using BHS.CRG.Tests.Integration;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Mvc.Testing;
using Microsoft.AspNetCore.Identity;
using Microsoft.AspNetCore.TestHost;
using Microsoft.EntityFrameworkCore;
using Microsoft.Extensions.Configuration;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Onec;

[Collection("Integration")]
public sealed partial class OnecNomenclatureApiTests(IntegrationTestFixture fixture) : IAsyncLifetime
{
    private const string Root = "/api/onec/nomenclature";
    private const string Profile = OnecSourceResolver.UnfProfile;

    public Task InitializeAsync() => fixture.ResetDatabaseAsync();
    public Task DisposeAsync() => Task.CompletedTask;

    [Fact]
    public async Task Admin_activation_validates_remote_and_concurrent_saves_recheck_the_version()
    {
        var sourceId = Guid.NewGuid();
        var remote = new MetadataSource();
        using var host = Host(sourceId, remote);
        using var anonymous = host.CreateClient();
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead, CorePermissions.CatalogRead);
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.SystemManage);

        var body = new { enabled = true, sourceId, profile = Profile };
        var settings = await admin.GetFromJsonAsync<JsonElement>(Root + "/settings");
        var version = settings.GetProperty("version").GetGuid();
        Assert.False(settings.GetProperty("enabled").GetBoolean());
        Assert.Equal(HttpStatusCode.Unauthorized, (await anonymous.GetAsync(Root + "/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.GetAsync(Root + "/settings")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsJsonAsync(Root + "/settings/check", new { sourceId, profile = Profile })).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync(Root + "/settings", body)).StatusCode);

        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PutAsJsonAsync(Root + "/settings", body)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await PutAsync(admin, Guid.NewGuid(), body)).StatusCode);
        Assert.Equal(HttpStatusCode.BadRequest, (await admin.PostAsJsonAsync(Root + "/settings/check",
            new { sourceId, profile = Profile, url = "https://unrelated.invalid/" })).StatusCode);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, (await admin.PostAsJsonAsync(Root + "/settings/check",
            new { sourceId = Guid.NewGuid(), profile = Profile })).StatusCode);
        Assert.Equal(0, remote.Requests);

        remote.HoldTwo = true;
        var competing = await Task.WhenAll(PutAsync(admin, version, body), PutAsync(admin, version, body));
        Assert.Single(competing, response => response.StatusCode == HttpStatusCode.OK);
        Assert.Single(competing, response => response.StatusCode == HttpStatusCode.Conflict);
        var saved = await competing.Single(response => response.StatusCode == HttpStatusCode.OK)
            .Content.ReadFromJsonAsync<JsonElement>();
        Assert.True(saved.GetProperty("enabled").GetBoolean());
        Assert.Equal(2, remote.Requests);

        remote.Broken = true;
        var newVersion = saved.GetProperty("version").GetGuid();
        using var failed = await PutAsync(admin, newVersion, body);
        Assert.Equal(HttpStatusCode.UnprocessableEntity, failed.StatusCode);
        var failure = await failed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("incompatible-metadata", failure.GetProperty("code").GetString());
        var unchanged = await admin.GetFromJsonAsync<JsonElement>(Root + "/settings");
        Assert.Equal(newVersion, unchanged.GetProperty("version").GetGuid());
        Assert.True(unchanged.GetProperty("enabled").GetBoolean());
    }

    [Fact]
    public async Task Snapshot_paging_is_pinned_and_settings_switch_to_an_independent_source()
    {
        var firstSource = Guid.NewGuid();
        var secondSource = Guid.NewGuid();
        var firstGeneration = Guid.NewGuid();
        var secondGeneration = Guid.NewGuid();
        var emptyGeneration = Guid.NewGuid();
        var key = Guid.NewGuid();
        var now = DateTimeOffset.UtcNow;
        using var host = Host(secondSource, new MetadataSource());
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.SystemManage);
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.OnecNomenclatureRead, CorePermissions.CatalogRead);
        using var writer = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureRefresh,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        Assert.False(host.Services.GetRequiredService<BHS.CRG.Modules.ModuleRegistry>().IsEnabled("costs"));
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Root + "/status")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Root + "/attempts")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await admin.GetAsync(Root + "/snapshot")).StatusCode);
        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PostAsync(Root + "/refresh", null)).StatusCode);
        Assert.Equal(HttpStatusCode.Conflict, (await writer.PostAsync(Root + "/refresh", null)).StatusCode);
        var absent = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        Assert.Equal(JsonValueKind.Null, absent.GetProperty("generationId").ValueKind);

        using var scope = host.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var first = new OnecSource { Id = firstSource, Profile = Profile, CurrentGenerationId = firstGeneration };
        db.OnecSources.AddRange(first,
            new OnecSource { Id = secondSource, Profile = Profile, CurrentGenerationId = secondGeneration });
        db.OnecGenerations.AddRange(
            new OnecGeneration { Id = firstGeneration, SourceId = firstSource, PublishedAt = now },
            new OnecGeneration { Id = emptyGeneration, SourceId = firstSource, PublishedAt = now },
            new OnecGeneration { Id = secondGeneration, SourceId = secondSource, PublishedAt = now });
        db.OnecNodes.AddRange(
            new OnecNode { GenerationId = firstGeneration, RefKey = key, Description = "Source one" },
            new OnecNode { GenerationId = firstGeneration, RefKey = Guid.NewGuid(), Description = "Next item" },
            new OnecNode { GenerationId = secondGeneration, RefKey = key, Description = "Source two" });
        var slot = await db.OnecSettings.SingleAsync();
        slot.SourceId = firstSource;
        slot.Profile = Profile;
        await db.SaveChangesAsync();

        var page = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot?limit=1");
        Assert.Equal(firstGeneration, page.GetProperty("generationId").GetGuid());
        Assert.Equal(1, page.GetProperty("nextOffset").GetInt32());
        Assert.Equal(HttpStatusCode.BadRequest, (await reader.GetAsync(Root + "/snapshot?offset=1")).StatusCode);
        first.CurrentGenerationId = emptyGeneration;
        await db.SaveChangesAsync();
        var pinned = await reader.GetFromJsonAsync<JsonElement>(
            $"{Root}/snapshot?generationId={firstGeneration}&limit=1&offset=1");
        Assert.Equal(firstGeneration, pinned.GetProperty("generationId").GetGuid());
        Assert.Single(pinned.GetProperty("items").EnumerateArray());
        var empty = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        Assert.Equal(emptyGeneration, empty.GetProperty("generationId").GetGuid());
        Assert.Equal(JsonValueKind.String, empty.GetProperty("lastSucceededAt").ValueKind);
        Assert.Empty(empty.GetProperty("items").EnumerateArray());
        await db.OnecGenerations.Where(row => row.Id == firstGeneration).ExecuteDeleteAsync();
        Assert.Equal(HttpStatusCode.Conflict, (await reader.GetAsync($"{Root}/snapshot?generationId={firstGeneration}&offset=1")).StatusCode);

        using var switched = await PutAsync(admin, slot.Version, new { enabled = true, sourceId = secondSource, profile = Profile });
        Assert.Equal(HttpStatusCode.OK, switched.StatusCode);
        var current = await reader.GetFromJsonAsync<JsonElement>(Root + "/snapshot");
        Assert.Equal(secondSource, current.GetProperty("sourceId").GetGuid());
        var only = Assert.Single(current.GetProperty("items").EnumerateArray());
        Assert.Equal(key, only.GetProperty("refKey").GetGuid());
        Assert.Equal("Source two", only.GetProperty("description").GetString());
        Assert.Equal(HttpStatusCode.Conflict, (await reader.GetAsync($"{Root}/snapshot?generationId={emptyGeneration}")).StatusCode);
    }

    [Fact]
    public async Task Second_api_shares_live_attempt_and_revoked_permission_hides_the_personal_job()
    {
        var sourceId = Guid.NewGuid();
        using var remote = new MetadataSource { HoldRead = true };
        using var host = Host(sourceId, remote);
        using var admin = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.SystemManage);
        using var operatorOne = await GrantedSignIn.WithPermissionsAsync(host,
            CorePermissions.OnecNomenclatureRead, CorePermissions.OnecNomenclatureRefresh,
            CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
        var settings = await admin.GetFromJsonAsync<JsonElement>(Root + "/settings");
        using var put = await PutAsync(admin, settings.GetProperty("version").GetGuid(),
            new { enabled = true, sourceId, profile = Profile });
        Assert.Equal(HttpStatusCode.OK, put.StatusCode);

        using var first = await operatorOne.PostAsync(Root + "/refresh", null);
        try
        {
            Assert.Equal(HttpStatusCode.Accepted, first.StatusCode);
            await remote.ReadStarted.Task.WaitAsync(TimeSpan.FromSeconds(15));
            using var secondRemote = new MetadataSource();
            using var secondApi = Host(sourceId, secondRemote);
            using var operatorTwo = await GrantedSignIn.WithPermissionsAsync(secondApi,
                CorePermissions.OnecRead, CorePermissions.OnecRefresh,
                CorePermissions.CatalogRead, CorePermissions.CatalogEdit);
            using var second = await operatorTwo.PostAsync(Root + "/refresh", null);
            Assert.Equal(HttpStatusCode.Accepted, second.StatusCode);
            var firstBody = await first.Content.ReadFromJsonAsync<JsonElement>();
            var secondBody = await second.Content.ReadFromJsonAsync<JsonElement>();
            var attemptId = firstBody.GetProperty("attemptId").GetGuid();
            Assert.Equal(attemptId, secondBody.GetProperty("attemptId").GetGuid());
            Assert.False(secondBody.TryGetProperty("jobId", out _));
            var status = await operatorTwo.GetFromJsonAsync<JsonElement>(Root + "/status");
            Assert.Equal(attemptId, status.GetProperty("lastAttempt").GetProperty("id").GetGuid());
            Assert.False(status.GetProperty("lastAttempt").TryGetProperty("jobId", out _));

            using var scope = host.Services.CreateScope();
            var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
            var job = await db.Jobs.AsNoTracking().SingleAsync(row => row.Kind == JobKind.OnecNomenclatureRefresh);
            var jobPath = $"/api/jobs/{job.Id}";
            Assert.Equal(HttpStatusCode.OK, (await operatorOne.GetAsync(jobPath)).StatusCode);
            Assert.Equal(HttpStatusCode.NotFound, (await operatorTwo.GetAsync(jobPath)).StatusCode);
            Assert.Single((await operatorOne.GetFromJsonAsync<JsonElement>("/api/jobs/active")).EnumerateArray());

            await RevokePermissionsAsync(scope.ServiceProvider, operatorOne, CorePermissions.CatalogRead);

            Assert.Equal(HttpStatusCode.NotFound, (await operatorOne.GetAsync(jobPath)).StatusCode);
            Assert.Empty((await operatorOne.GetFromJsonAsync<JsonElement>("/api/jobs/active")).EnumerateArray());
            Assert.Equal(HttpStatusCode.Conflict, (await operatorOne.PostAsync(jobPath + "/cancel", null)).StatusCode);
            Assert.Equal(HttpStatusCode.Forbidden, (await operatorOne.GetAsync(Root + "/status")).StatusCode);
            remote.ReleaseRead.TrySetResult();
            using var wait = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            var finished = await operatorTwo.GetFromJsonAsync<JsonElement>(Root + "/status", wait.Token);
            while (finished.GetProperty("lastAttempt").GetProperty("status").GetString() == "Running")
            {
                await Task.Delay(TimeSpan.FromMilliseconds(50), wait.Token);
                finished = await operatorTwo.GetFromJsonAsync<JsonElement>(Root + "/status", wait.Token);
            }
            Assert.Equal("Failed", finished.GetProperty("lastAttempt").GetProperty("status").GetString());
            Assert.Equal("access-revoked", finished.GetProperty("lastAttempt").GetProperty("errorCode").GetString());
            var notifications = await operatorOne.GetFromJsonAsync<JsonElement>("/api/notifications", wait.Token);
            Assert.DoesNotContain(attemptId.ToString(), notifications.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.DoesNotContain(job.Id.ToString(), notifications.GetRawText(), StringComparison.OrdinalIgnoreCase);
            Assert.Equal(0, secondRemote.Requests);
            Assert.Equal(0, await db.OnecGenerations.CountAsync());
        }
        finally
        {
            remote.ReleaseRead.TrySetResult();
            using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
            while (!host.Services.GetRequiredService<BHS.CRG.Infrastructure.Jobs.JobQueue>().IsIdle)
                await Task.Delay(TimeSpan.FromMilliseconds(50), deadline.Token);
        }
    }

    [Fact]
    public async Task McpGetJob_hides_Onec_status_after_read_permission_is_revoked()
    {
        using var owner = await GrantedSignIn.WithPermissionsAsync(fixture,
            CorePermissions.OnecRead, CorePermissions.CatalogRead, CorePermissions.OnecHistoryRead);
        using var scope = fixture.Services.CreateScope();
        var db = scope.ServiceProvider.GetRequiredService<AppDbContext>();
        var userId = UserIdOf(owner);
        var onecJob = Job.Create(JobKind.OnecNomenclatureRefresh, userId, Guid.NewGuid(), "Обмен с 1С");
        onecJob.Fail("synthetic-source-failure");
        var otherJob = Job.Create(JobKind.RecognizeGostSet, userId, Guid.NewGuid(), "Распознавание");
        otherJob.Succeed();
        db.Jobs.AddRange(onecJob, otherJob);
        await db.SaveChangesAsync();

        Task<JsonElement> GetJobAsync(Guid id) =>
            McpTestClient.CallAsync(owner, "tools/call", new { name = "get_job", arguments = new { jobId = id } });

        var visible = await GetJobAsync(onecJob.Id);
        Assert.Contains("synthetic-source-failure", visible.GetRawText());

        await RevokePermissionsAsync(scope.ServiceProvider, owner, CorePermissions.CatalogRead);

        var hidden = await GetJobAsync(onecJob.Id);
        var unknown = await GetJobAsync(Guid.NewGuid());
        Assert.True(hidden.TryGetProperty("isError", out var isError) && isError.GetBoolean());
        Assert.Equal(unknown.GetProperty("content").GetRawText(), hidden.GetProperty("content").GetRawText());
        Assert.DoesNotContain("synthetic-source-failure", hidden.GetRawText());
        Assert.Contains("Succeeded", (await GetJobAsync(otherJob.Id)).GetRawText());
    }

    private static Guid UserIdOf(HttpClient client)
        => Guid.Parse(new JwtSecurityTokenHandler().ReadJwtToken(client.DefaultRequestHeaders.Authorization!.Parameter).Subject);

    private static async Task RevokePermissionsAsync(IServiceProvider services, HttpClient client, params string[] codes)
    {
        var users = services.GetRequiredService<UserManager<ApplicationUser>>();
        var roles = services.GetRequiredService<RoleManager<IdentityRole<Guid>>>();
        var user = (await users.FindByIdAsync(UserIdOf(client).ToString()))!;
        var roleNames = await users.GetRolesAsync(user);
        var role = (await roles.FindByNameAsync(Assert.Single(roleNames)))!;
        var claims = await roles.GetClaimsAsync(role);
        foreach (var code in codes)
        {
            var claim = Assert.Single(claims, entry => entry.Type == RoleSynchronizer.PermissionClaim && entry.Value == code);
            Assert.True((await roles.RemoveClaimAsync(role, claim)).Succeeded);
        }

        Assert.True((await users.UpdateSecurityStampAsync(user)).Succeeded);
        var token = JwtTokens.Create(user, roleNames, await users.GetSecurityStampAsync(user),
            services.GetRequiredService<IConfiguration>());
        client.DefaultRequestHeaders.Authorization = new AuthenticationHeaderValue("Bearer", token);
    }

    private WebApplicationFactory<Program> Host(Guid sourceId, MetadataSource remote)
        => fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.AddSingleton(new OnecODataOptions
            {
                SourceId = sourceId, BaseUrl = "https://onec-api-test.invalid/odata/standard.odata/",
                AllowedAddresses = ["192.0.2.1"], Username = "synthetic", Password = "synthetic"
            });
            services.AddHttpClient(OnecSourceResolver.ClientName).ConfigurePrimaryHttpMessageHandler(() => remote);
        }));

    private static async Task<HttpResponseMessage> PutAsync(HttpClient client, Guid version, object body)
    {
        using var request = new HttpRequestMessage(HttpMethod.Put, Root + "/settings") { Content = JsonContent.Create(body) };
        request.Headers.TryAddWithoutValidation("If-Match", version.ToString("D"));
        return await client.SendAsync(request);
    }

    private sealed class MetadataSource : HttpMessageHandler
    {
        private readonly TaskCompletionSource _twoRequests = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private int _requests;
        public int Requests => Volatile.Read(ref _requests);
        public bool HoldTwo { get; set; }
        public bool Broken { get; set; }
        public bool HoldRead { get; set; }
        public TaskCompletionSource ReadStarted { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public TaskCompletionSource ReleaseRead { get; } = new(TaskCreationOptions.RunContinuationsAsynchronously);

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Assert.Equal(HttpMethod.Get, request.Method);
            if (HoldRead && !request.RequestUri!.AbsolutePath.EndsWith("/$metadata", StringComparison.Ordinal))
            {
                ReadStarted.TrySetResult();
                await ReleaseRead.Task.WaitAsync(ct);
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("""{"value":[]}""", Encoding.UTF8, "application/json")
                };
            }
            Assert.EndsWith("/$metadata", request.RequestUri!.AbsolutePath);
            var ordinal = Interlocked.Increment(ref _requests);
            if (HoldTwo)
            {
                if (ordinal >= 2) _twoRequests.TrySetResult();
                await _twoRequests.Task.WaitAsync(TimeSpan.FromSeconds(10), ct);
            }
            var body = Broken ? "<unexpected/>" : await File.ReadAllTextAsync(
                Path.Combine(SourceTree.SolutionDir, "BHS.CRG.Tests", "Onec", "Fixtures", "Unf", "metadata.xml"), ct);
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent(body, Encoding.UTF8, "application/xml") };
        }
    }
}
