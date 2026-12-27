using System.Net;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class TunnelServicesTests
{
    private const string Config = """
        [Interface]
        Address = 10.217.85.2/32, fd01::2/128
        PrivateKey = a
        DNS = 10.217.85.1, 1.1.1.1, fd01::1

        [Peer]
        PublicKey = b
        Endpoint = vpn.example:17851
        AllowedIPs = 10.217.85.0/24, fd01::/64, 1.1.1.1/32, 8.8.8.8/32
        """;

    private const string First = "10.217.85.1/32";
    private const string Second = "10.217.85.3/32";

    private static ServerOffer Fresh()
    {
        const string json = """
            {"server":"amneziageo","version":"1","client":"c","features":{
                "routing":{"port":28561,"from":["10.217.85.4","fd01::4"]},
                "dns":{"mode":"routing","servers":["10.217.85.3"],"resolver":["10.217.85.3"]}
            }}
            """;
        return ServerOffer.Parse(json);
    }

    [Fact]
    public void StandbyWithNoHelloKeepsOnlyPrivateServiceHostsThroughBroadDirectRule()
    {
        var services = TunnelServices.Plan(Config, ServerOffer.None, null, [], [], false, true, false, false, true);
        var direct = new GeoRule(GeoRuleKind.Cidr, "10.0.0.0/8", RouteRole.Direct);
        var own = PrivateNetworks.ForTunnel(Config, []);
        var standing = StandingRanges.Of([], [direct], true, false, own, []);
        var initial = services.Routes.Union(standing.All).ToList();
        var configured = WgConfigEditor.GetAllowedIps(Config);
        var allowed = AllowedIpsResolver.Build(true, configured, initial);
        var v4 = allowed.Where(route => !route.Contains(':')).ToList();

        Assert.Equal([First], v4);
        Assert.Empty(services.Routed);
        Assert.Null(services.Signal);
    }

    [Fact]
    public void StandbyAcquiresAndReleasesResolverRoutesWithItsFirstAndLastDomain()
    {
        var idle = TunnelServices.Plan("", ServerOffer.None, null, [], [], false, false, false, false, true);
        var active = TunnelServices.Plan("", ServerOffer.None, null, [], [], false, false, true, false, true);
        var dns = DohResolver.DefaultAddress;
        var prefix = $"{dns}/32";
        var installed = new HashSet<string>();
        var engine = XrayAllowedDestinations.Instance;
        Assert.Empty(idle.Routes);
        var added = Change(idle, active);
        Assert.True(added);
        Assert.Contains(prefix, installed);
        var removed = Change(active, idle);
        Assert.True(removed);
        Assert.Empty(installed);

        bool Change(TunnelServices before, TunnelServices after)
        {
            return TunnelServices.Apply(
                before.Routes,
                after.Routes,
                _ => false,
                routes => engine.AddAllowedIps("spare", "tun", routes),
                installed.Add,
                route => installed.Remove(route),
                routes => engine.RemoveAllowedIps("spare", "tun", routes));
        }
    }

    [Fact]
    public void FreshOfferChangesDnsAndSignalForOnlyOneTunnel()
    {
        var fresh = Fresh();
        var one = TunnelServices.Plan(Config, fresh, null, [], [], false, false, false, false, false);
        var two = TunnelServices.Plan(Config, ServerOffer.None, null, [], [], true, false, false, false, false);

        Assert.Equal([Second, "10.217.85.4/32"], one.Routes);
        Assert.Equal(28561, one.Signal?.Port);
        Assert.False(one.Signal?.AllowDisconnect);
        Assert.Equal([First, "fd01::1/128"], two.Routes);
    }

    [Fact]
    public void LocalAndUnrelatedPrivateResolversAreNotBorrowed()
    {
        var fresh = Fresh();
        var here = TunnelServices.Plan(Config, fresh, null, ["10.217.85.0/24"], [], false, true, true, false, false);
        var own = new ConfigDns("two", "", VpnDnsMode.Own, "10.9.9.1, 9.9.9.9");
        var other = TunnelServices.Plan(Config, ServerOffer.None, own, [], [], false, true, false, false, false);

        Assert.DoesNotContain(Second, here.Routes);
        Assert.Null(here.Signal);
        Assert.Empty(other.Routes);
    }

    [Fact]
    public void NetworkChoiceAndServerSignalHaveIndependentPaths()
    {
        var fresh = Fresh();
        var choice = new ConfigDns("one", "", VpnDnsMode.Network);
        var next = TunnelServices.Plan(Config, fresh, choice, [], ["192.168.3.1"], true, true, true, false, false);

        Assert.True(next.Network);
        Assert.Equal(["192.168.3.1"], next.Resolvers);
        Assert.Equal(["10.217.85.4/32", "fd01::4/128"], next.Routes);
    }

    [Fact]
    public void ChangingServicesPreservesOtherOwnersAndDoesNotRepeatWrites()
    {
        const string shared = "10.217.85.7/32";
        const string other = "203.0.113.0/24";
        var os = new HashSet<string> { First, shared, other };
        var peer = new HashSet<string>(os);
        var writes = 0;
        bool Allow(IReadOnlyList<string> add)
        {
            writes++;
            peer.UnionWith(add);
            return true;
        }

        bool Install(string route)
        {
            Assert.Contains(route, peer);
            return os.Add(route);
        }

        void Withdraw(IReadOnlyList<string> removed)
        {
            foreach (var route in removed)
            {
                Assert.DoesNotContain(route, os);
                peer.Remove(route);
            }
        }

        var applied = TunnelServices.Apply([First, shared], [Second], route => route == shared,
            Allow, Install, route => os.Remove(route), Withdraw);
        var repeated = TunnelServices.Apply([Second], [Second], _ => false,
            Allow, Install, route => os.Remove(route), Withdraw);

        Assert.True(applied);
        Assert.True(repeated);
        Assert.Equal(1, writes);
        var expected = new HashSet<string> { Second, shared, other };
        Assert.Equivalent(expected, os);
        Assert.Equivalent(os, peer);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void FailureKeepsThePreviousService(bool rejectPeer)
    {
        var os = new HashSet<string> { First };
        var peer = new HashSet<string>(os);
        bool Allow(IReadOnlyList<string> added)
        {
            if (rejectPeer)
            {
                return false;
            }

            peer.UnionWith(added);
            return true;
        }

        var applied = TunnelServices.Apply([First], [Second, "10.217.85.5/32"], _ => false,
            Allow, route => route == Second && os.Add(route), route => os.Remove(route), peer.ExceptWith);
        Assert.False(applied);
        Assert.Equal([First], os);
        Assert.Equal([First], peer);
    }

    [Fact]
    public void FullTunnelDoesNotAddPublicFallbackHosts()
    {
        var services = TunnelServices.Plan(Config, ServerOffer.None, null, [], [], false, true, true, false, true, split: false);
        Assert.Equal([First], services.Routes);
        Assert.Contains("1.1.1.1", services.Routed);
    }

    [Fact]
    public void TheRunningProxyAdoptsTheNewResolverOnce()
    {
        var before = IPAddress.Parse("10.217.85.1");
        var after = IPAddress.Parse("10.217.85.3");
        var log = NullLogger<DnsProxy>.Instance;
        var proxy = new DnsProxy([], [], before, before, null, [], false, [], [], null, log, true, listen: false);
        var changed = proxy.UpdateTunnel(["10.217.85.3"], false);
        var repeated = proxy.UpdateTunnel(["10.217.85.3"], false);

        Assert.True(changed);
        Assert.False(repeated);
        Assert.Equal(after, proxy.TunnelUpstream);
    }
}
