using System.Net;
using System.Net.Http.Json;
using System.Reflection;
using System.Text.Json;
using BHS.CRG.Api.Auth;
using BHS.CRG.Application.DataSets;
using BHS.CRG.Modules;
using BHS.CRG.Tests.Support;
using Microsoft.AspNetCore.Authorization;
using Microsoft.AspNetCore.Routing;
using Microsoft.AspNetCore.TestHost;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.DependencyInjection.Extensions;

namespace BHS.CRG.Tests.Integration;

[Collection("Integration")]
public class DataSetPermissionGateTests(IntegrationTestFixture fixture)
{
    [Fact]
    public void All_dataset_routes_have_the_documented_policy()
    {
        string[] read =
        [
            "GET /api/datasets/files",
            "GET /api/datasets/available",
            "GET /api/datasets/system-candidates",
            "GET /api/datasets/files/{id:guid}/download",
            "GET /api/datasets/files/{fileId:guid}/sources",
            "GET /api/datasets/files/{fileId:guid}/source-candidates",
            "GET /api/datasets/sources/{sourceId:guid}/preview",
            "GET /api/datasets/sources/{sourceId:guid}/export",
            "POST /api/datasets/sources/{sourceId:guid}/auto-map",
            "GET /api/datasets/files/{fileId:guid}/zip-xml-entries",
            "POST /api/datasets/files/{fileId:guid}/expression-preview",
            "POST /api/datasets/sources/{sourceId:guid}/materialization/preview",
            "GET /api/datasets/files/{fileId:guid}/pages",
            "GET /api/datasets/files/{fileId:guid}/pages/{pageIndex:int}/thumbnail",
            "GET /api/datasets/processing-templates",
            "GET /api/datasets/bindings",
            "GET /api/datasets/bindings/preview",
        ];
        string[] write =
        [
            "POST /api/datasets/files",
            "POST /api/datasets/files/system",
            "PUT /api/datasets/files/{id:guid}",
            "DELETE /api/datasets/files/{id:guid}",
            "POST /api/datasets/files/{fileId:guid}/sources",
            "PUT /api/datasets/sources/{sourceId:guid}",
            "PUT /api/datasets/sources/{sourceId:guid}/name",
            "DELETE /api/datasets/sources/{sourceId:guid}",
            "POST /api/datasets/sources/{sourceId:guid}/duplicate",
            "PUT /api/datasets/sources/{sourceId:guid}/materialization",
            "POST /api/datasets/files/{fileId:guid}/pdf-sources",
            "POST /api/datasets/files/{fileId:guid}/recognize",
            "POST /api/datasets/sources/{sourceId:guid}/recognize",
            "PUT /api/datasets/files/{fileId:guid}/grouping",
            "POST /api/datasets/files/{fileId:guid}/grouping/recut",
            "PUT /api/datasets/files/{fileId:guid}/document-tags",
            "PUT /api/datasets/files/{fileId:guid}/document-profile",
            "PUT /api/datasets/files/{fileId:guid}/recognition-profiles",
            "POST /api/datasets/files/{fileId:guid}/recognize-table",
            "POST /api/datasets/files/{fileId:guid}/recognize-document",
            "PUT /api/datasets/sources/{sourceId:guid}/processing",
            "POST /api/datasets/sources/{sourceId:guid}/apply-template/{templateId:guid}",
            "POST /api/datasets/processing-templates",
            "PUT /api/datasets/processing-templates/{id:guid}",
            "POST /api/datasets/sources/{sourceId:guid}/processing-template",
            "DELETE /api/datasets/processing-templates/{id:guid}",
            "POST /api/datasets/bindings",
            "PUT /api/datasets/bindings/{id:guid}",
            "DELETE /api/datasets/bindings/{id:guid}",
        ];

        _ = fixture.CreateClient();
        var routes = fixture.Services.GetRequiredService<EndpointDataSource>().Endpoints
            .OfType<RouteEndpoint>()
            .Where(e => e.RoutePattern.RawText is string path &&
                (path == "/api/datasets" || path.StartsWith("/api/datasets/", StringComparison.Ordinal)))
            .SelectMany(e => e.Metadata.GetMetadata<IHttpMethodMetadata>()!.HttpMethods.Select(method => (
                Address: $"{method} {e.RoutePattern.RawText!.TrimEnd('/')}",
                Policy: Assert.Single(e.Metadata.GetOrderedMetadata<IAuthorizeData>()).Policy ?? string.Empty,
                AllowsAnonymous: e.Metadata.GetMetadata<IAllowAnonymous>() is not null)))
            .OrderBy(e => e.Address, StringComparer.Ordinal);

        var expected = read.Select(address => (Address: address, Policy: AppPolicies.Permission(CorePermissions.DataSetsRead), AllowsAnonymous: false))
            .Concat(write.Select(address => (Address: address, Policy: AppPolicies.Permission(CorePermissions.DataSetsEdit), AllowsAnonymous: false)))
            .OrderBy(e => e.Address, StringComparer.Ordinal);

        Assert.Equal(expected, routes);
    }

    [Fact]
    public async Task Reader_can_compute_but_only_editor_can_change_a_source()
    {
        var service = DispatchProxy.Create<IDataSetService, DataSetServiceStub>();
        var stub = (DataSetServiceStub)service;
        await using var host = fixture.WithWebHostBuilder(builder => builder.ConfigureTestServices(services =>
        {
            services.RemoveAll<IDataSetService>();
            services.AddSingleton(service);
        }));
        using var reader = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.DataSetsRead);
        using var editor = await GrantedSignIn.WithPermissionsAsync(host, CorePermissions.DataSetsRead, CorePermissions.DataSetsEdit);
        var sourceId = Guid.NewGuid();
        var rename = $"/api/datasets/sources/{sourceId}/name";

        Assert.Equal(HttpStatusCode.Forbidden, (await reader.PutAsJsonAsync(rename, new { name = "Новое имя" })).StatusCode);
        Assert.Equal(0, stub.RenameCalls);
        Assert.Empty((await reader.GetFromJsonAsync<DataSetFileDto[]>("/api/datasets/files"))!);
        var mapping = await reader.PostAsJsonAsync($"/api/datasets/sources/{sourceId}/auto-map",
            new { fields = new[] { new { key = "number", title = "Номер" } } });
        Assert.Equal(HttpStatusCode.OK, mapping.StatusCode);
        var result = await mapping.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal("Номер", result.GetProperty("mapping").GetProperty("number").GetString());

        var changed = await editor.PutAsJsonAsync(rename, new { name = "Новое имя" });
        Assert.Equal(HttpStatusCode.OK, changed.StatusCode);
        var source = await changed.Content.ReadFromJsonAsync<JsonElement>();
        Assert.Equal(sourceId, source.GetProperty("id").GetGuid());
        Assert.Equal("Новое имя", source.GetProperty("name").GetString());
        Assert.Equal(1, stub.RenameCalls);
    }

    public class DataSetServiceStub : DispatchProxy
    {
        public int RenameCalls { get; private set; }

        protected override object Invoke(MethodInfo? targetMethod, object?[]? args) => targetMethod?.Name switch
        {
            nameof(IDataSetService.ListFilesAsync) => Task.FromResult<IReadOnlyList<DataSetFileDto>>([]),
            nameof(IDataSetService.AutoMapAsync) => Task.FromResult<Dictionary<string, string>?>(
                new Dictionary<string, string> { ["number"] = "Номер" }),
            nameof(IDataSetService.RenameSourceAsync) => Rename((Guid)args![0]!, (string)args[1]!),
            _ => throw new InvalidOperationException($"Unexpected service call: {targetMethod?.Name}"),
        };

        private Task<DataSetSourceDto?> Rename(Guid id, string name)
        {
            RenameCalls++;
            return Task.FromResult<DataSetSourceDto?>(
                new(id, Guid.Empty, name, "Лист", null, "{}", 0, null, null, null, null));
        }
    }
}
