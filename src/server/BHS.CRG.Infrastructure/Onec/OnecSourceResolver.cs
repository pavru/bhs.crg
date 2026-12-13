using System.Net;
using System.Net.Http.Headers;
using System.Security.Cryptography;
using System.Text;
using BHS.CRG.Infrastructure.Http;

namespace BHS.CRG.Infrastructure.Onec;

public sealed class OnecODataOptions
{
    public Guid SourceId { get; set; }
    public string? BaseUrl { get; set; }
    public string[] AllowedAddresses { get; set; } = [];
    public string? Username { get; set; }
    public string? Password { get; set; }
    public bool AllowLocalHttp { get; set; }
}

public sealed class OnecSourceConnection
{
    internal OnecSourceConnection(Guid sourceId, string profile, Uri root, string fingerprint,
        AuthenticationHeaderValue authorization, IPAddress[]? allowedAddresses, bool managed = false)
    {
        SourceId = sourceId;
        Profile = profile;
        Root = root;
        Fingerprint = fingerprint;
        Authorization = authorization;
        AllowedAddresses = allowedAddresses;
        Managed = managed;
    }

    public Guid SourceId { get; }
    public string Profile { get; }
    public string Fingerprint { get; }
    internal Uri Root { get; }
    internal AuthenticationHeaderValue Authorization { get; }
    internal IPAddress[]? AllowedAddresses { get; }
    internal bool Managed { get; }

    public OnecSourceConnection RestrictToLegacyRoute(OnecSourceConnection legacy)
    {
        if (!Managed || legacy.Managed || legacy.Root != Root || legacy.SourceId != SourceId)
            throw new InvalidOperationException("Проверка переноса должна использовать прежнюю публикацию.");
        return new OnecSourceConnection(SourceId, Profile, Root, Fingerprint, Authorization, legacy.AllowedAddresses, true);
    }
}

public sealed class OnecSourceResolver(OnecODataOptions options)
{
    public const string UnfProfile = "unf";
    public const string ClientName = "OnecOData";
    public Guid LegacySourceId => options.SourceId;
    public bool HasLegacyConfiguration => options.SourceId != Guid.Empty || !string.IsNullOrEmpty(options.BaseUrl)
        || !string.IsNullOrEmpty(options.Username) || !string.IsNullOrEmpty(options.Password);

    public OnecSourceConnection Resolve(Guid sourceId, string profile)
    {
        if (sourceId == Guid.Empty || sourceId != options.SourceId)
            throw new OnecODataException("source-not-configured");
        if (profile != UnfProfile)
            throw new OnecODataException("unsupported-profile");

        var root = ParseRoot(options.BaseUrl, options.AllowLocalHttp);
        var addresses = ParseAddresses();
        if (root.Scheme == Uri.UriSchemeHttp && addresses.Any(address => !OnecTransport.IsLocal(address)))
            throw new OnecODataException("invalid-route");
        return Build(sourceId, profile, root, options.Username, options.Password, addresses);
    }

    public OnecSourceConnection Resolve(OnecSetting setting, OnecPasswordProtector protector)
    {
        if (setting.SourceId is not { } sourceId || setting.Profile is not { } profile)
            throw new OnecODataException("source-not-configured");
        if (!setting.Managed) return Resolve(sourceId, profile);

        var password = protector.Unprotect(setting.ProtectedPassword);
        if (password is null) throw new OnecODataException("password-required");
        return CreateManaged(sourceId, profile, setting.BaseUrl, setting.Username, password, setting.AllowLocalHttp);
    }

    public (OnecSourceConnection Connection, string BaseUrl, string Username, string Password, bool AllowLocalHttp)
        ReadLegacyCredentials()
    {
        var connection = Resolve(options.SourceId, UnfProfile);
        return (connection, connection.Root.AbsoluteUri, options.Username!, options.Password!, options.AllowLocalHttp);
    }

    public (string BaseUrl, string Username)? DescribeLegacy()
    {
        try
        {
            var connection = Resolve(options.SourceId, UnfProfile);
            return (connection.Root.AbsoluteUri, options.Username!);
        }
        catch (OnecODataException)
        {
            return null;
        }
    }

    public static OnecSourceConnection CreateManaged(
        Guid sourceId, string profile, string? baseUrl, string? username, string? password, bool allowLocalHttp)
    {
        if (profile != UnfProfile) throw new OnecODataException("unsupported-profile");
        var root = ParseRoot(baseUrl, allowLocalHttp);
        return Build(sourceId, profile, root, username, password, null, managed: true);
    }

    private static OnecSourceConnection Build(
        Guid sourceId, string profile, Uri root, string? username, string? password, IPAddress[]? addresses, bool managed = false)
    {
        if (string.IsNullOrWhiteSpace(username) || username.Contains(':') || string.IsNullOrWhiteSpace(password))
            throw new OnecODataException("credentials-not-configured");

        var route = string.Join('\n', new[] { sourceId.ToString("D"), profile, root.AbsoluteUri }
            .Concat(addresses?.Select(a => a.ToString()).Order(StringComparer.Ordinal) ?? Enumerable.Empty<string>()));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(route)));
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{username}:{password}"));
        return new OnecSourceConnection(sourceId, profile, root, fingerprint, new AuthenticationHeaderValue("Basic", basic), addresses, managed);
    }

    public void ConfigureHandler(SocketsHttpHandler handler)
    {
        handler.AllowAutoRedirect = false;
        handler.UseCookies = false;
        handler.UseProxy = false;
        handler.Proxy = null;
        OutboundConnect.Apply(handler, (host, resolved) =>
        {
            var route = Resolve(options.SourceId, UnfProfile);
            return string.Equals(host, route.Root.IdnHost, StringComparison.OrdinalIgnoreCase)
                ? resolved.Where(ip => route.AllowedAddresses!.Contains(OnecTransport.Normalize(ip))).ToArray()
                : [];
        });
    }

    public static Uri ParseRoot(string? address, bool allowLocalHttp)
    {
        if (address?.Length > 2048 || !Uri.TryCreate(address, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !allowLocalHttp)
            || uri.GetLeftPart(UriPartial.Authority).Contains('@') || uri.Query.Length != 0 || uri.Fragment.Length != 0
            || !uri.AbsolutePath.EndsWith("/odata/standard.odata/", StringComparison.Ordinal)
            || uri.OriginalString.Contains('\\') || uri.AbsolutePath.Contains('%')
            || uri.OriginalString != uri.AbsoluteUri)
            throw new OnecODataException("invalid-route");
        return uri;
    }

    private IPAddress[] ParseAddresses()
    {
        if (options.AllowedAddresses.Length == 0)
            throw new OnecODataException("invalid-route");

        var addresses = new HashSet<IPAddress>();
        foreach (var literal in options.AllowedAddresses)
        {
            if (!IPAddress.TryParse(literal, out var parsed))
                throw new OnecODataException("invalid-route");
            var address = OnecTransport.Normalize(parsed);
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.Broadcast) || address.IsIPv6Multicast)
                throw new OnecODataException("invalid-route");
            addresses.Add(address);
        }

        return [.. addresses];
    }

}

public sealed class OnecODataException : Exception
{
    public OnecODataException(string code, IReadOnlyDictionary<string, string>? directions = null)
        : base($"Ошибка чтения OData 1С ({code}).")
    {
        Code = code;
        Directions = directions;
    }

    public string Code { get; }
    public IReadOnlyDictionary<string, string>? Directions { get; }
}
