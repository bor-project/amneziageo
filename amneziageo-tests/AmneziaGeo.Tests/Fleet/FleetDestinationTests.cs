using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetDestinationTests
{
    [Fact]
    public void HandoffProtectsBothFamiliesOfTunnelNamesOnly()
    {
        var proxy = new GeoDomain(GeoDomainKind.Domain, "example.org");
        var direct = new GeoDomain(GeoDomainKind.Full, "direct.example.org");
        var block = new GeoDomain(GeoDomainKind.Full, "deny.example.org");
        var rules = new NameRules([proxy], [direct], [block]);
        var routed = new DomainResolution("www.example.org", ["192.0.2.1", "2001:db8::1", "invalid"]);
        var bypass = new DomainResolution("direct.example.org", ["192.0.2.2"]);
        var denied = new DomainResolution("deny.example.org", ["192.0.2.3"]);
        var other = new DomainResolution("example.net", ["192.0.2.4"]);
        var held = new HashSet<IPAddress>();

        FleetHostedService.CollectDestinations(held, rules, [routed, bypass, denied, other, routed]);

        var v4 = IPAddress.Parse("192.0.2.1");
        var v6 = IPAddress.Parse("2001:db8::1");
        Assert.Equal(2, held.Count);
        Assert.Contains(v4, held);
        Assert.Contains(v6, held);
    }

    [Theory]
    [InlineData(AddressFamily.InterNetwork, 32, true)]
    [InlineData(AddressFamily.InterNetworkV6, 128, true)]
    [InlineData(AddressFamily.InterNetworkV6, 32, false)]
    [InlineData(AddressFamily.InterNetwork, 24, false)]
    public void OnlyExactHostRoutesCanGainNamePriority(
        AddressFamily family,
        byte prefix,
        bool expected)
    {
        var range = RouteManager.RangeMetric;
        var name = RouteManager.NameMetric;
        var promote = RouteManager.PromoteHostMetric(family, prefix, range, name);
        var demote = RouteManager.PromoteHostMetric(family, prefix, name, range);
        var replace = RouteManager.PromoteHostMetric(family, prefix, 99, name);
        Assert.True(name < range);
        Assert.Equal(expected, promote);
        Assert.False(demote);
        Assert.False(replace);
    }
}
