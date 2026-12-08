using System.Net;
using System.Net.Http.Json;
using System.Text;
using System.Text.Json;
using System.Xml.Linq;
using System.Text.RegularExpressions;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.Branding;
using BHS.CRG.Infrastructure.Persistence;
using BHS.CRG.Modules;
using BHS.CRG.Modules.Work.Devices;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.Extensions.DependencyInjection;

namespace BHS.CRG.Tests.Integration;

internal static class FirstFieldClient
{
    private static readonly JsonElement Snapshot = JsonSerializer.Deserialize<JsonElement>(
        File.ReadAllText(RepoPaths.File("docs", "field", "client-v1.json")));

    internal static JsonElement Operation(string name) => Snapshot.GetProperty("operations").GetProperty(name);
    internal static JsonElement WorkDisabled => Snapshot.GetProperty("workDisabled");
    internal static JsonElement InfoRateLimited => Snapshot.GetProperty("infoRateLimited");
    internal static JsonElement DefaultInfo => Snapshot.GetProperty("defaultInfo");

    internal static async Task<HttpResponseMessage> SendAsync(HttpClient client, string name)
    {
        var saved = Operation(name).GetProperty("request");
        using var request = new HttpRequestMessage(new HttpMethod(saved.GetProperty("method").GetString()!),
            saved.GetProperty("path").GetString());
        if (saved.TryGetProperty("body", out var body))
            request.Content = new StringContent(body.GetRawText(), Encoding.UTF8, "application/json");
        return await client.SendAsync(request);
    }

    // Клиент читает обязательные поля. Сервер может добавить другие поля в ответ.
    internal static async Task<JsonElement> ReadAsync(HttpResponseMessage response, JsonElement example)
    {
        Assert.Equal(example.GetProperty("status").GetInt32(), (int)response.StatusCode);
        Assert.Equal("application/json", response.Content.Headers.ContentType?.MediaType);
        var actual = await response.Content.ReadFromJsonAsync<JsonElement>();
        foreach (var property in example.GetProperty("response").EnumerateObject())
        {
            var value = actual.GetProperty(property.Name);
            if (property.Name == "protocolVersions")
            {
                Assert.Contains(1, value.EnumerateArray().Select(version => version.GetInt32()));
                continue;
            }
            if (property.Name == "minimumSenderVersionCode")
            {
                Assert.InRange(value.GetInt32(), 1, int.MaxValue);
                continue;
            }
            Assert.True(JsonElement.DeepEquals(property.Value, value),
                $"Изменилось обязательное поле {property.Name}: {actual}");
        }
        return actual;
    }

    internal static RouteEndpoint[] Routes(IServiceProvider services) =>
        EndpointInventory.Routes(services, includeRefusals: true)
            .Where(e => EndpointInventory.Matches(EndpointInventory.Route(e), "/api/field")).ToArray();
}

[Collection(WorkOnlyCollection.Name)]
public class FieldContractTests(WorkOnlyHost host)
{
    [Fact]
    public void Common_gate_inventory_accounts_for_public_field_routes() =>
        EndpointGateInventoryTests.AssertInventory(host);

    [Fact]
    public void Only_named_public_operations_and_the_logo_are_mapped_in_the_field_group()
    {
        using var client = host.CreateClient();
        var routes = FirstFieldClient.Routes(host.Services)
            .Where(endpoint => !EndpointInventory.Matches(EndpointInventory.Route(endpoint), "/api/field/v1")).ToArray();
        Assert.Equal(["GET /api/field/info", "GET /api/field/info/logo", "GET /api/field/ping",
                "POST /api/field/join", "POST /api/field/refresh"],
            routes.Select(e => $"{EndpointInventory.Verbs(e)} {EndpointInventory.Route(e)}").Order());
        Assert.All(routes, endpoint => Assert.NotNull(endpoint.Metadata.GetMetadata<IAllowAnonymous>()));
    }

    [Fact]
    public async Task Report_exchange_routes_require_the_field_device_scheme()
    {
        using var client = host.CreateClient();
        var routes = FirstFieldClient.Routes(host.Services).Where(endpoint =>
            EndpointInventory.Matches(EndpointInventory.Route(endpoint), FieldReportEndpoints.Path)).ToArray();
        var path = FieldReportEndpoints.Path;
        var expected = new[]
        {
            $"GET {path}", $"GET {path}/{{id:guid}}", $"GET {path}/photo-limits",
            $"POST {path}", $"POST {path}/{{id:guid}}/submit", $"PUT {path}/{{id:guid}}",
            $"PUT {path}/{{id:guid}}/lines/{{lineId:guid}}/photos/{{photoId:guid}}",
        };
        Assert.Equal(expected.Order(), routes.Select(e => $"{EndpointInventory.Verbs(e)} {EndpointInventory.Route(e)}").Order());
        Assert.All(routes, endpoint =>
        {
            Assert.True(EndpointInventory.IsGated(endpoint));
            Assert.Equal(FieldReportEndpoints.DevicePolicy,
                Assert.Single(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy);
        });
        var provider = host.Services.GetRequiredService<IAuthorizationPolicyProvider>();
        var policy = await provider.GetPolicyAsync(FieldReportEndpoints.DevicePolicy);
        Assert.Equal(FieldDeviceAuthentication.SchemeName, Assert.Single(policy!.AuthenticationSchemes));
        foreach (var route in routes)
        {
            var address = Regex.Replace(EndpointInventory.Route(route), @"\{[^}]+\}", Guid.Empty.ToString());
            using var request = new HttpRequestMessage(new HttpMethod(EndpointInventory.Verbs(route)), address);
            using var refused = await client.SendAsync(request);
            Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
        }
    }

    [Theory]
    [InlineData("GET", FieldReferences.Path, "/references/classifier")]
    [InlineData("PUT", FieldObservationEndpoints.Path, FieldObservationEndpoints.Path)]
    public async Task Reference_exchange_and_observation_require_the_field_device_scheme(
        string verb, string pattern, string path)
    {
        using var client = host.CreateClient();
        var endpoint = Assert.Single(FirstFieldClient.Routes(host.Services),
            route => EndpointInventory.Route(route) == "/api/field/v1" + pattern);
        Assert.Equal(verb, EndpointInventory.Verbs(endpoint));
        Assert.True(EndpointInventory.IsGated(endpoint));
        Assert.Equal(FieldReportEndpoints.DevicePolicy,
            Assert.Single(endpoint.Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy);
        using var request = new HttpRequestMessage(new HttpMethod(verb), "/api/field/v1" + path);
        using var refused = await client.SendAsync(request);
        Assert.Equal(HttpStatusCode.Unauthorized, refused.StatusCode);
    }

    [Fact]
    public async Task Saved_info_reads_default_and_configured_instance_names()
    {
        using var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var branding = scope.ServiceProvider.GetRequiredService<IBrandingService>();
        using var initial = await FirstFieldClient.SendAsync(client, "info");
        var oldInfo = await FirstFieldClient.ReadAsync(initial, FirstFieldClient.DefaultInfo);
        try
        {
            await branding.SetProductNameAsync("Пример-Строй");
            using var moved = host.CreateClient();
            moved.BaseAddress = new Uri("https://moved.example.test");
            using var configured = await FirstFieldClient.SendAsync(moved, "info");
            var newInfo = await FirstFieldClient.ReadAsync(configured, FirstFieldClient.Operation("info"));
            Assert.NotEqual(Guid.Empty, newInfo.GetProperty("instanceId").GetGuid());
            Assert.Equal(oldInfo.GetProperty("instanceId").GetGuid(), newInfo.GetProperty("instanceId").GetGuid());
            Assert.True(configured.Headers.CacheControl?.NoStore);
        }
        finally
        {
            await branding.SetProductNameAsync(null);
        }
    }

    [Fact]
    public async Task Public_info_advertises_the_android_code_without_exposing_build_metadata()
    {
        using var client = host.CreateClient();
        using var response = await FirstFieldClient.SendAsync(client, "info");
        response.EnsureSuccessStatusCode();
        Assert.True(response.Headers.CacheControl?.NoStore);
        var info = await response.Content.ReadFromJsonAsync<JsonElement>();
        var versionPayload = await client.GetFromJsonAsync<JsonElement>("/api/version");
        var productVersion = XDocument.Load(RepoPaths.File("src", "server", "Directory.Build.props"))
            .Descendants("Version").Single().Value;
        Assert.Equal(productVersion, versionPayload.GetProperty("version").GetString());
        var parts = productVersion.Split('.').Select(int.Parse).ToArray();
        Assert.Equal(parts[0] * 1_000_000 + parts[1] * 1_000 + parts[2],
            info.GetProperty("androidReleaseVersionCode").GetInt32());
        foreach (var attribute in new[] { "version", "commit", "buildDate", "applicationId", "sha256", "apkPath" })
            Assert.False(info.TryGetProperty(attribute, out _), attribute);
    }

    [Fact]
    public async Task Logo_resource_serves_the_configured_file_under_the_field_prefix()
    {
        using var client = host.CreateClient();
        using var scope = host.Services.CreateScope();
        var branding = scope.ServiceProvider.GetRequiredService<IBrandingService>();
        byte[] png = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        try
        {
            await branding.SetLogoAsync(png, "logo.png", "image/png");
            using var response = await FirstFieldClient.SendAsync(client, "info");
            response.EnsureSuccessStatusCode();
            var info = await response.Content.ReadFromJsonAsync<JsonElement>();
            var logo = info.GetProperty("logoUrl").GetString();
            Assert.Equal("/api/field/info/logo", logo);
            using var image = await client.GetAsync(logo);
            Assert.Equal(HttpStatusCode.OK, image.StatusCode);
            Assert.Equal("image/png", image.Content.Headers.ContentType?.MediaType);
            Assert.Equal(png, await image.Content.ReadAsByteArrayAsync());
        }
        finally
        {
            await branding.RemoveLogoAsync();
        }
        using var missing = await client.GetAsync("/api/field/info/logo");
        Assert.Equal(HttpStatusCode.NotFound, missing.StatusCode);
        var failure = await missing.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("logo-unavailable", failure.GetProperty("reason").GetString());
    }

    [Fact]
    public async Task Saved_ping_reaches_Work_without_an_office_session()
    {
        using var client = host.CreateClient();
        using var response = await FirstFieldClient.SendAsync(client, "ping");
        await FirstFieldClient.ReadAsync(response, FirstFieldClient.Operation("ping"));
        Assert.True(response.Headers.CacheControl?.NoStore);
    }

    [Theory]
    [InlineData("join")]
    [InlineData("refresh")]
    public async Task Saved_session_refusals_keep_their_wire_shape(string name)
    {
        using var client = host.CreateClient();
        var refusals = FirstFieldClient.Operation(name).GetProperty("refusals");
        using var unknown = await FirstFieldClient.SendAsync(client, name);
        await FirstFieldClient.ReadAsync(unknown, refusals[1]);
        using var malformed = await client.PostAsync($"/api/field/{name}",
            new StringContent("{", Encoding.UTF8, "application/json"));
        await FirstFieldClient.ReadAsync(malformed, refusals[0]);
    }
}

[Collection(PlanOnlyCollection.Name)]
public class FieldContractWorkOffTests(PlanOnlyHost host)
{
    [Fact]
    public async Task Instance_identity_read_and_fork_remain_available_without_work()
    {
        using var client = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.SystemManage);
        var before = (await client.GetFromJsonAsync<InstanceIdentityState>("/api/settings/instance-identity"))!;
        using var fork = new HttpRequestMessage(HttpMethod.Post, "/api/settings/instance-identity/fork");
        fork.Headers.TryAddWithoutValidation("If-Match", before.Version.ToString(System.Globalization.CultureInfo.InvariantCulture));
        using var reply = await client.SendAsync(fork);
        reply.EnsureSuccessStatusCode();
        var after = (await reply.Content.ReadFromJsonAsync<InstanceIdentityState>())!;
        Assert.NotEqual(before.InstanceId, after.InstanceId);
        Assert.Equal(before.Version + 1, after.Version);
        Assert.Equal(after, await client.GetFromJsonAsync<InstanceIdentityState>("/api/settings/instance-identity"));
    }

    [Fact]
    public void Common_gate_inventory_accounts_for_disabled_field_routes() =>
        EndpointGateInventoryTests.AssertInventory(host);

    [Fact]
    public async Task Both_prefixes_keep_the_module_refusal_and_all_saved_requests_can_read_its_reason()
    {
        using var client = host.CreateClient();
        var routes = FirstFieldClient.Routes(host.Services);
        Assert.Equal(["/api/field", "/api/field/{**rest}"], routes.Select(EndpointInventory.Route).Order());
        Assert.All(routes, endpoint =>
        {
            Assert.Equal("work", endpoint.Metadata.GetMetadata<DisabledModuleEndpoint>()?.Code);
            Assert.NotNull(endpoint.Metadata.GetMetadata<IAllowAnonymous>());
        });

        foreach (string operation in new[] { "info", "ping", "join", "refresh" })
        {
            using var response = await FirstFieldClient.SendAsync(client, operation);
            var actual = await FirstFieldClient.ReadAsync(response, FirstFieldClient.WorkDisabled);
            Assert.False(string.IsNullOrWhiteSpace(actual.GetProperty("error").GetString()));
            Assert.False(actual.TryGetProperty("androidReleaseVersionCode", out _));
        }

        using var fieldReports = await client.GetAsync(FieldReportClient.Path);
        var fieldRefusal = await FirstFieldClient.ReadAsync(fieldReports, FirstFieldClient.WorkDisabled);
        Assert.False(fieldRefusal.TryGetProperty("supportsReturnEventSeq", out _));
        Assert.False(fieldRefusal.TryGetProperty("items", out _));

        foreach (var path in new[] { "/api/work/assignments", $"/api/work/devices/employees/{Guid.NewGuid():D}/desk" })
        {
            using var office = await client.GetAsync(path);
            Assert.Equal(HttpStatusCode.NotImplemented, office.StatusCode);
            var refusal = await FirstFieldClient.ReadAsync(office, FirstFieldClient.WorkDisabled);
            Assert.Contains("не подключён", refusal.GetProperty("error").GetString());
        }
    }
}
