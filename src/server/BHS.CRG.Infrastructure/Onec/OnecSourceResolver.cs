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
        AuthenticationHeaderValue authorization, IPAddress[] allowedAddresses)
    {
        SourceId = sourceId;
        Profile = profile;
        Root = root;
        Fingerprint = fingerprint;
        Authorization = authorization;
        AllowedAddresses = allowedAddresses;
    }

    public Guid SourceId { get; }
    public string Profile { get; }
    public string Fingerprint { get; }
    internal Uri Root { get; }
    internal AuthenticationHeaderValue Authorization { get; }
    internal IPAddress[] AllowedAddresses { get; }
}

public sealed class OnecSourceResolver(OnecODataOptions options)
{
    public const string UnfProfile = "unf";
    public const string ClientName = "OnecOData";

    public OnecSourceConnection Resolve(Guid sourceId, string profile)
    {
        if (sourceId == Guid.Empty || sourceId != options.SourceId)
            throw new OnecODataException("source-not-configured");
        if (profile != UnfProfile)
            throw new OnecODataException("unsupported-profile");

        var root = ParseRoot();
        var addresses = ParseAddresses();
        if (root.Scheme == Uri.UriSchemeHttp && addresses.Any(address => !IsLocal(address)))
            throw new OnecODataException("invalid-route");
        if (string.IsNullOrWhiteSpace(options.Username) || options.Username.Contains(':')
            || string.IsNullOrWhiteSpace(options.Password))
            throw new OnecODataException("credentials-not-configured");

        var route = string.Join('\n', new[] { sourceId.ToString("D"), profile, root.AbsoluteUri }
            .Concat(addresses.Select(a => a.ToString()).Order(StringComparer.Ordinal)));
        var fingerprint = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(route)));
        var basic = Convert.ToBase64String(Encoding.UTF8.GetBytes($"{options.Username}:{options.Password}"));
        return new OnecSourceConnection(sourceId, profile, root, fingerprint, new AuthenticationHeaderValue("Basic", basic), addresses);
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
                ? resolved.Where(ip => route.AllowedAddresses.Contains(Normalize(ip))).ToArray()
                : [];
        });
    }

    private Uri ParseRoot()
    {
        if (!Uri.TryCreate(options.BaseUrl, UriKind.Absolute, out var uri)
            || uri.Scheme != Uri.UriSchemeHttps && (uri.Scheme != Uri.UriSchemeHttp || !options.AllowLocalHttp)
            || uri.UserInfo.Length != 0 || uri.Query.Length != 0 || uri.Fragment.Length != 0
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
            var address = Normalize(parsed);
            if (address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any)
                || address.Equals(IPAddress.Broadcast) || address.IsIPv6Multicast)
                throw new OnecODataException("invalid-route");
            addresses.Add(address);
        }

        return [.. addresses];
    }

    private static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address))
            return true;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168
            : address.IsIPv6UniqueLocal;
    }

    private static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}

public sealed class OnecODataException : Exception
{
    public OnecODataException(string code) : base($"Ошибка чтения OData 1С ({code}).") => Code = code;

    public string Code { get; }
}
