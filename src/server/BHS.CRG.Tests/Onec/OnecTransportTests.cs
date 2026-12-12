using System.Net;
using BHS.CRG.Infrastructure.Onec;

namespace BHS.CRG.Tests.Onec;

public sealed class OnecTransportTests
{
    [Theory]
    [InlineData("93.184.216.34", true, false)]
    [InlineData("10.20.30.40", true, true)]
    [InlineData("192.168.10.5", true, true)]
    [InlineData("fd00::7", true, true)]
    [InlineData("127.0.0.1", true, true)]
    [InlineData("::1", true, true)]
    [InlineData("::ffff:172.16.0.5", true, true)]
    [InlineData("169.254.169.254", false, false)]
    [InlineData("::ffff:169.254.169.254", false, false)]
    [InlineData("fe80::1", false, false)]
    [InlineData("255.255.255.255", false, false)]
    [InlineData("224.0.0.1", false, false)]
    [InlineData("ff02::1", false, false)]
    [InlineData("0.0.0.0", false, false)]
    [InlineData("::", false, false)]
    public void Actual_ip_is_checked_for_both_transport_modes(string literal, bool https, bool http)
    {
        var address = IPAddress.Parse(literal);
        Assert.Equal(https, OnecTransport.IsAllowed(address, localOnly: false));
        Assert.Equal(http, OnecTransport.IsAllowed(address, localOnly: true));
    }

    [Theory]
    [InlineData("https://user:password@example.invalid/odata/standard.odata/")]
    [InlineData("https://@example.invalid/odata/standard.odata/")]
    [InlineData("https://example.invalid/odata/standard.odata/?x=1")]
    [InlineData("https://example.invalid/odata/standard.odata/#fragment")]
    [InlineData("https://example.invalid/another/")]
    [InlineData("http://127.0.0.1/odata/standard.odata/")]
    public void Unsupported_publication_roots_are_refused(string address)
    {
        var result = Assert.Throws<OnecODataException>(() => OnecSourceResolver.ParseRoot(address, allowLocalHttp: false));
        Assert.Equal("invalid-route", result.Code);
    }
}
