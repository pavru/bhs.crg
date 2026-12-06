using System.Net;
using BHS.CRG.Infrastructure.Onec;

namespace BHS.CRG.Tests.Onec;

public sealed class OnecNomenclatureRouteTests
{
    [Theory]
    [InlineData("http://127.0.0.1:8090/demo/odata/standard.odata/", false)]
    [InlineData("http://192.0.2.4/odata/standard.odata/", true)]
    [InlineData("https://user:password@onec.example.invalid/odata/standard.odata/", false)]
    [InlineData("https://onec.example.invalid/odata/standard.odata/?query=synthetic-secret", false)]
    [InlineData("https://onec.example.invalid/odata/standard.odata/#fragment", false)]
    [InlineData("https://onec.example.invalid/odata/standard.odata", false)]
    [InlineData("https://onec.example.invalid/demo/../odata/standard.odata/", false)]
    public void Refuses_route_outside_expected_form(string endpoint, bool localHttp)
    {
        var settings = Options(endpoint);
        settings.AllowLocalHttp = localHttp;
        var error = Assert.Throws<OnecODataException>(() =>
            new OnecSourceResolver(settings).Resolve(settings.SourceId, "unf"));
        Assert.Equal("invalid-route", error.Code);
        Assert.DoesNotContain("synthetic-secret", error.ToString());
    }

    [Fact]
    public void Allows_explicit_local_http_only_for_the_configured_source_and_profile()
    {
        var settings = Options("http://127.0.0.1:8090/demo/odata/standard.odata/");
        settings.AllowLocalHttp = true;
        settings.AllowedAddresses = ["127.0.0.1"];
        var resolver = new OnecSourceResolver(settings);

        Assert.Equal(settings.SourceId, resolver.Resolve(settings.SourceId, "unf").SourceId);
        Assert.Equal("source-not-configured", Assert.Throws<OnecODataException>(() =>
            resolver.Resolve(Guid.NewGuid(), "unf")).Code);
        Assert.Equal("unsupported-profile", Assert.Throws<OnecODataException>(() =>
            resolver.Resolve(settings.SourceId, "unsf")).Code);
    }

    [Fact]
    public void Fingerprint_tracks_route_without_including_credentials()
    {
        var settings = Options();
        var resolver = new OnecSourceResolver(settings);
        var original = resolver.Resolve(settings.SourceId, "unf");
        settings.Password = "another-synthetic-secret";
        settings.Username = "another-account";
        Assert.Equal(original.Fingerprint, resolver.Resolve(settings.SourceId, "unf").Fingerprint);

        settings.BaseUrl = "https://onec.example.invalid/another/odata/standard.odata/";
        Assert.NotEqual(original.Fingerprint, resolver.Resolve(settings.SourceId, "unf").Fingerprint);

        settings.BaseUrl = Options().BaseUrl;
        settings.AllowedAddresses = ["192.0.2.5"];
        Assert.NotEqual(original.Fingerprint, resolver.Resolve(settings.SourceId, "unf").Fingerprint);
    }

    [Fact]
    public async Task Handler_does_not_connect_to_unapproved_candidate_or_use_ambient_proxy()
    {
        var settings = Options("https://192.0.2.5/odata/standard.odata/");
        using var handler = new SocketsHttpHandler();
        new OnecSourceResolver(settings).ConfigureHandler(handler);

        Assert.False(handler.AllowAutoRedirect);
        Assert.False(handler.UseCookies);
        Assert.False(handler.UseProxy);
        Assert.Null(handler.Proxy);

        // A literal outside the explicit allowlist is rejected before opening a socket.
        using var client = new HttpClient(handler, disposeHandler: false);
        var error = await Assert.ThrowsAsync<HttpRequestException>(() =>
            client.GetAsync("https://192.0.2.5/odata/standard.odata/$metadata"));
        var socket = Assert.IsType<System.Net.Sockets.SocketException>(error.InnerException);
        Assert.Equal(System.Net.Sockets.SocketError.HostNotFound, socket.SocketErrorCode);
    }

    private static OnecODataOptions Options(string endpoint = "https://onec.example.invalid/odata/standard.odata/") =>
        new()
        {
            SourceId = Guid.NewGuid(),
            BaseUrl = endpoint,
            AllowedAddresses = ["192.0.2.4"],
            Username = "synthetic",
            Password = "synthetic-secret"
        };
}
