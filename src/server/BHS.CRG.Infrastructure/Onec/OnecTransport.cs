using System.Net;
using BHS.CRG.Infrastructure.Http;

namespace BHS.CRG.Infrastructure.Onec;

public static class OnecTransport
{
    internal static HttpClient CreateClient(OnecSourceConnection source)
    {
        var root = source.Root;
        var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseCookies = false,
            UseProxy = false,
        };
        var localOnly = root.Scheme == Uri.UriSchemeHttp;
        OutboundConnect.Apply(handler, (host, resolved) =>
            string.Equals(host, root.IdnHost, StringComparison.OrdinalIgnoreCase)
                ? resolved.Select(Normalize).Where(address => IsAllowed(address, localOnly)
                    && (source.AllowedAddresses is null || source.AllowedAddresses.Contains(address))).Distinct().ToArray()
                : []);
        return new HttpClient(handler) { Timeout = Timeout.InfiniteTimeSpan };
    }

    public static bool IsAllowed(IPAddress address, bool localOnly)
    {
        address = Normalize(address);
        var bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            if (bytes[0] is 0 or >= 224 || bytes[0] == 169 && bytes[1] == 254)
                return false;
        }
        else if (address.Equals(IPAddress.IPv6Any) || address.IsIPv6LinkLocal || address.IsIPv6Multicast
            || bytes.AsSpan(0, 12).IndexOfAnyExcept((byte)0) < 0 && !IPAddress.IsLoopback(address))
        {
            return false;
        }
        return !localOnly || IsLocal(address);
    }

    internal static bool IsLocal(IPAddress address)
    {
        if (IPAddress.IsLoopback(address)) return true;
        var bytes = address.GetAddressBytes();
        return bytes.Length == 4
            ? bytes[0] == 10 || bytes[0] == 172 && bytes[1] is >= 16 and <= 31 || bytes[0] == 192 && bytes[1] == 168
            : address.IsIPv6UniqueLocal;
    }

    internal static IPAddress Normalize(IPAddress address) => address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
}
