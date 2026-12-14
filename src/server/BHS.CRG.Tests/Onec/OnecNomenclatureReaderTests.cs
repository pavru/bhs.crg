using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json.Nodes;
using BHS.CRG.Infrastructure.Onec;
using BHS.CRG.Tests.Common;
using Microsoft.AspNetCore.WebUtilities;

namespace BHS.CRG.Tests.Onec;

public sealed partial class OnecNomenclatureReaderTests
{
    private const string Root = "https://onec.example.invalid/odata/standard.odata/";
    private const string Nomenclature = "Catalog_Номенклатура";
    private const string Categories = "Catalog_КатегорииНоменклатуры";
    private const string Units = "Catalog_КлассификаторЕдиницИзмерения";
    private const string UnitKey = "30000000-0000-4000-8000-000000000001";
    private const string Empty = """{"value":[]}""";
    private static readonly Guid SourceId = Guid.Parse("989a2563-ec8b-4976-aaf1-e56f1ce655e7");

    [Fact]
    public async Task Reads_both_trees_and_full_classifier_until_empty_page()
    {
        using var remote = new OnecStub();
        var rows = await ReadNomenclatureAsync(remote);

        Assert.Collection(remote.Requests.Where(r => r.Path == "$metadata" || r.Query["$top"] == "50"),
            request => Assert.Equal("$metadata", request.Path),
            request => AssertPage(request, Units, 0),
            request => AssertPage(request, Units, 1),
            request => AssertPage(request, Nomenclature, 0),
            request => AssertPage(request, Nomenclature, 2),
            request => AssertPage(request, Nomenclature, 3),
            request => AssertPage(request, Categories, 0),
            request => AssertPage(request, Categories, 2));

        var positions = rows.Where(row => row.Kind == OnecEntityKind.Nomenclature).ToArray();
        Assert.Equal(3, positions.Length);
        Assert.True(positions[0].IsFolder);
        Assert.Null(positions[0].ParentKey);
        Assert.Equal(positions[0].RefKey, positions[1].ParentKey);
        Assert.Equal("", positions[1].Article);
        Assert.StartsWith("SYNTHETIC", positions[1].DataVersion);
        Assert.True(positions[2].DeletionMark);
        var categories = rows.Where(row => row.Kind == OnecEntityKind.Category).ToArray();
        Assert.Equal(categories[0].RefKey, categories[1].ParentKey);
        Assert.Equal(categories[1].RefKey, positions[1].CategoryKey);
        var unit = Assert.Single(rows, row => row.Kind == OnecEntityKind.Unit);
        Assert.Equal(unit.RefKey, positions[1].UnitKey);
        Assert.Equal(unit.RefKey, categories[1].UnitKey);
        Assert.Equal("SYN-U01", unit.Code);
    }

    [Fact]
    public async Task Empty_collections_can_publish_a_successful_empty_result()
    {
        using var remote = new OnecStub(request =>
            request.Path == Nomenclature ? Json(Fixture("empty-filter.json")) :
            request.Path is Categories or Units ? Json(Empty) : null);

        Assert.Empty(await ReadNomenclatureAsync(remote));
        Assert.Equal(8, remote.Requests.Count);
    }

    [Theory]
    [InlineData("http://schemas.microsoft.com/ado/2009/11/edm", "https://example.invalid/edm")]
    [InlineData("Name=\"Ref_Key\" Type=\"Edm.Guid\"", "Name=\"Ref_Key\" Type=\"Edm.String\"")]
    [InlineData("Name=\"IsFolder\"", "Name=\"WrongField\"")]
    [InlineData("ToRole=\"End\"", "ToRole=\"WrongTarget\"")]
    [InlineData("Role=\"End\" Type=\"StandardODATA.Catalog_КлассификаторЕдиницИзмерения\"", "Role=\"End\" Type=\"StandardODATA.Catalog_ЕдиницыИзмерения\"")]
    [InlineData("EntitySet Name=\"Catalog_КатегорииНоменклатуры\"", "EntitySet Name=\"WrongCatalog\"")]
    [InlineData("EntityType=\"StandardODATA.Catalog_КатегорииНоменклатуры\"", "EntityType=\"StandardODATA.Catalog_Номенклатура\"")]
    [InlineData("m:DataServiceVersion=\"3.0\"", "m:DataServiceVersion=\"4.0\"")]
    [InlineData("<edmx:Edmx", "<!DOCTYPE edmx:Edmx [<!ENTITY dummy SYSTEM 'https://example.invalid/never'>]><edmx:Edmx")]
    public async Task Rejects_incompatible_metadata_before_reading_any_rows(string original, string replacement)
    {
        using var remote = new OnecStub(request => request.Path == "$metadata"
            ? Xml(Fixture("metadata.xml").Replace(original, replacement, StringComparison.Ordinal))
            : null);

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            ReadNomenclatureAsync(remote));

        Assert.Equal("incompatible-metadata", error.Code);
        Assert.DoesNotContain("example.invalid", error.Message);
        Assert.DoesNotContain(remote.Requests, request => request.Path == Nomenclature);
    }

    [Theory]
    [InlineData("Catalog_КлассификаторЕдиницИзмерения", true)]
    [InlineData("Catalog_КатегорииНоменклатуры", false)]
    public async Task Validates_association_set_bindings_when_explicitly_published(string target, bool compatible)
    {
        var metadata = Fixture("metadata.xml").Replace("</EntityContainer>", $"""
            <AssociationSet Name="НоменклатураЕдиница" Association="StandardODATA.Catalog_Номенклатура_ЕдиницаИзмерения">
              <End Role="Begin" EntitySet="Catalog_Номенклатура" />
              <End Role="End" EntitySet="{target}" />
            </AssociationSet>
            </EntityContainer>
            """, StringComparison.Ordinal);
        using var remote = new OnecStub(_ => Xml(metadata));
        var reader = new OnecNomenclatureReader(remote);
        if (compatible)
            await reader.CheckAsync(Connection(), default);
        else
            Assert.Equal("incompatible-metadata", (await Assert.ThrowsAsync<OnecODataException>(() =>
                reader.CheckAsync(Connection(), default))).Code);
        Assert.Single(remote.Requests);
    }

    [Theory]
    [InlineData("duplicate-source-key", "Ref_Key", "10000000-0000-4000-8000-000000000001")]
    [InlineData("invalid-source-tree", "Parent_Key", "10000000-0000-4000-8000-000000000002")]
    [InlineData("invalid-source-tree", "Parent_Key", "10000000-0000-4000-8000-000000000099")]
    [InlineData("invalid-source-tree", "Parent_Key", "10000000-0000-4000-8000-000000000003")]
    [InlineData("unresolved-category", "КатегорияНоменклатуры_Key", "20000000-0000-4000-8000-000000000099")]
    public async Task Refuses_incomplete_or_inconsistent_collection(string failure, string field, string value)
    {
        var index = field == "Parent_Key" && value.EndsWith("0002", StringComparison.Ordinal) ? 0 : 1;
        var page = JsonNode.Parse(Fixture("nomenclature-page-1.json"))!;
        page["value"]![index]![field] = value;
        using var remote = new OnecStub(request => request.Path == Nomenclature && request.Skip == "0" && request.Query["$top"] == "50"
            ? Json(page.ToJsonString())
            : null);

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            ReadNomenclatureAsync(remote));

        Assert.Equal(failure, error.Code);
    }

    [Fact]
    public async Task Refuses_a_cycle_of_folder_nodes()
    {
        var page = JsonNode.Parse(Fixture("nomenclature-page-1.json"))!;
        var rows = page["value"]!;
        rows[0]!["Parent_Key"] = "10000000-0000-4000-8000-000000000002";
        rows[1]!["IsFolder"] = true;
        using var remote = new OnecStub(request => request.Path == Nomenclature && request.Skip == "0" && request.Query["$top"] == "50"
            ? Json(page.ToJsonString())
            : null);

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            ReadNomenclatureAsync(remote));

        Assert.Equal("invalid-source-tree", error.Code);
    }

    [Fact]
    public async Task Preserves_nullable_attributes_without_creating_references()
    {
        var page = JsonNode.Parse(Fixture("nomenclature-page-1.json"))!;
        var folder = page["value"]![0]!;
        folder["Parent_Key"] = null;
        folder["ЕдиницаИзмерения_Key"] = null;
        folder["КатегорияНоменклатуры_Key"] = null;
        folder["Артикул"] = null;
        using var remote = new OnecStub(request => request.Path == Nomenclature && request.Skip == "0" && request.Query["$top"] == "50"
            ? Json(page.ToJsonString())
            : null);

        var rows = await ReadNomenclatureAsync(remote);

        var first = rows[0];
        Assert.Null(first.ParentKey);
        Assert.Null(first.UnitKey);
        Assert.Null(first.CategoryKey);
        Assert.Null(first.Article);
    }

    [Fact]
    public async Task Rejects_missing_referenced_unit()
    {
        using var remote = new OnecStub(request => request.Path == Units ? Json(Empty) : null);

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            ReadNomenclatureAsync(remote));

        Assert.Equal("unresolved-unit", error.Code);
    }

    [Fact]
    public async Task Rejects_continuation_instead_of_opening_another_url()
    {
        using var remote = new OnecStub(request => request.Path == Nomenclature
            ? Json("""{"value":[],"odata.nextLink":"https://other.invalid/private"}""") : null);

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            ReadNomenclatureAsync(remote));

        Assert.Equal("invalid-selection", error.Code);
        Assert.Contains(remote.Requests, request => request.Path == Nomenclature);
    }

    [Theory]
    [InlineData(HttpStatusCode.TemporaryRedirect, "unexpected-source-response", 1)]
    [InlineData(HttpStatusCode.Unauthorized, "source-access-denied", 1)]
    [InlineData(HttpStatusCode.TooManyRequests, "temporary-source-failure", 3)]
    public async Task Returns_sanitized_errors_and_only_retries_transient_status(
        HttpStatusCode status, string code, int attempts)
    {
        using var remote = new OnecStub(_ =>
        {
            var response = new HttpResponseMessage(status) { Content = new StringContent("synthetic-secret") };
            if (status == HttpStatusCode.TemporaryRedirect)
                response.Headers.Location = new Uri("https://other.invalid/");
            return response;
        });

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            new OnecNomenclatureReader(remote).CheckAsync(Connection(), default));

        Assert.Equal(code, error.Code);
        Assert.DoesNotContain("synthetic-secret", error.ToString());
        Assert.DoesNotContain("other.invalid", error.ToString());
        Assert.Equal(attempts, remote.Requests.Count);
    }

    [Fact]
    public async Task Retries_request_timeout_and_preserves_caller_cancellation()
    {
        using var timeoutRemote = new OnecStub(_ => throw new OperationCanceledException());
        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            new OnecNomenclatureReader(timeoutRemote).CheckAsync(Connection(), default));
        Assert.Equal("source-timeout", error.Code);
        Assert.Equal(3, timeoutRemote.Requests.Count);

        using var ct = new CancellationTokenSource();
        using var cancelledRemote = new OnecStub(_ =>
        {
            ct.Cancel();
            throw new OperationCanceledException(ct.Token);
        });
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            new OnecNomenclatureReader(cancelledRemote).CheckAsync(Connection(), ct.Token));
        Assert.Single(cancelledRemote.Requests);
    }

    [Fact]
    public async Task Rejects_an_oversized_body_without_content_length()
    {
        using var remote = new OnecStub(request => request.Path == Nomenclature
            ? new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StreamContent(new MemoryStream(new byte[2 * 1024 * 1024 + 1]))
                {
                    Headers = { ContentType = new MediaTypeHeaderValue("application/json") }
                }
            }
            : null);

        var error = await Assert.ThrowsAsync<OnecODataException>(() =>
            ReadNomenclatureAsync(remote));

        Assert.Equal("source-response-limit", error.Code);
        Assert.Contains(remote.Requests, request => request.Path == Nomenclature);
    }

    private static async Task<IReadOnlyList<OnecNomenclatureRow>> ReadNomenclatureAsync(OnecStub remote)
    {
        var results = await new OnecNomenclatureReader(remote).ReadSnapshotsAsync(Connection(), OnecSnapshotScope.Stock, default);
        var result = Assert.Single(results);
        if (result.Error is { } error) throw new OnecODataException(error);
        return result.Rows;
    }

    private static void AssertPage(OnecRequest request, string set, int offset)
    {
        Assert.Equal(set, request.Path);
        Assert.Equal(offset.ToString(), request.Skip);
        Assert.Equal("50", request.Query["$top"]);
        Assert.Equal("Ref_Key asc", request.Query["$orderby"]);
        Assert.Contains("Ref_Key", request.Query["$select"].ToString());
        Assert.Equal("json", request.Query["$format"]);
    }

    private static OnecSourceConnection Connection() =>
        new OnecSourceResolver(new OnecODataOptions
        {
            SourceId = SourceId,
            BaseUrl = Root,
            AllowedAddresses = ["192.0.2.4"],
            Username = "synthetic",
            Password = "synthetic-secret"
        }).Resolve(SourceId, OnecSourceResolver.UnfProfile);

    private static HttpResponseMessage Json(string content) => new(HttpStatusCode.OK)
        { Content = new StringContent(content, Encoding.UTF8, "application/json") };

    private static HttpResponseMessage Xml(string content) => new(HttpStatusCode.OK)
        { Content = new StringContent(content, Encoding.UTF8, "application/xml") };

    private static string Fixture(string file) =>
        File.ReadAllText(Path.Combine(SourceTree.SolutionDir, "BHS.CRG.Tests", "Onec", "Fixtures", "Unf", file));

    private sealed record OnecRequest(string Path, Dictionary<string, Microsoft.Extensions.Primitives.StringValues> Query)
    {
        public string Skip => Query.GetValueOrDefault("$skip").ToString();
    }

    private sealed class OnecStub(Func<OnecRequest, HttpResponseMessage?>? handler = null, TimeSpan? responseDelay = null)
        : HttpMessageHandler, IHttpClientFactory
    {
        public List<OnecRequest> Requests { get; } = [];

        public HttpClient CreateClient(string name)
        {
            Assert.Equal(OnecSourceResolver.ClientName, name);
            return new HttpClient(this, disposeHandler: false);
        }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage message, CancellationToken cancellationToken)
        {
            Assert.Equal(HttpMethod.Get, message.Method);
            var uri = Assert.IsType<Uri>(message.RequestUri);
            Assert.StartsWith(Root, uri.AbsoluteUri, StringComparison.Ordinal);
            Assert.Equal("Basic", message.Headers.Authorization?.Scheme);
            var path = Uri.UnescapeDataString(uri.AbsolutePath["/odata/standard.odata/".Length..]);
            var request = new OnecRequest(path, QueryHelpers.ParseQuery(uri.Query));
            Requests.Add(request);

            if (responseDelay is { } delay)
                await Task.Delay(delay, cancellationToken);

            var response = handler?.Invoke(request);
            if (response is not null)
                return response;

            if (request.Query.GetValueOrDefault("$top") == "1") return Json(Empty);

            return (request.Path, request.Skip) switch
            {
                ("$metadata", _) => Xml(Fixture("metadata.xml")),
                (Nomenclature, "0") => Json(Fixture("nomenclature-page-1.json")),
                (Nomenclature, "2") => Json(Fixture("nomenclature-page-2.json")),
                (Nomenclature, "3") => Json(Fixture("nomenclature-page-3.json")),
                (Categories, "0") => Json(Fixture("categories.json")),
                (Categories, "2") => Json(Empty),
                (Units, "0") => Json("{\"value\":[" + Fixture("unit-by-key.json") + "]}"),
                (Units, "1") => Json(Empty),
                _ => throw new InvalidOperationException("Неожиданный синтетический запрос.")
            };
        }
    }
}
