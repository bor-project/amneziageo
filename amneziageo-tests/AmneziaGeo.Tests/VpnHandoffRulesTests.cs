using System.Net;
using AmneziaGeo.Routing;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class VpnHandoffRulesTests
{
    private const string Drop = "meta l4proto { tcp, udp } th dport 53 drop";
    private const string Service = "meta skuid 0 socket cgroupv2 level 2 \"system.slice/amneziageo-agent.service\"";
    private static readonly IPAddress V4 = IPAddress.Parse("192.0.2.21");
    private static readonly IPAddress V6 = IPAddress.Parse("2001:db8::21");

    [Theory]
    [InlineData(null)]
    [InlineData("/")]
    [InlineData("/system.slice")]
    [InlineData("/system.slice/sshd.service")]
    [InlineData("/user.slice/session-3.scope")]
    [InlineData("/../system.slice/amneziageo-agent.service")]
    [InlineData("/system.slice/amneziageo-agent.service/other")]
    [InlineData("/user.slice/\" accept\n/amneziageo-handoff-00000000000000000000000000000001")]
    public void MissingOrSharedGroupNeverExemptsRootOrAPeerOnTheDnsPort(string? group)
    {
        var peers = new HashSet<IPEndPoint> { new(V4, 53), new(V6, 53), new(V4, 51820) };
        var https = new HashSet<IPEndPoint>();
        var rules = VpnHandoffRules.Build("awg0", peers, https, group, [V4, V6]);

        Assert.Contains("policy drop;", rules, StringComparison.Ordinal);
        Assert.Contains(Drop, rules, StringComparison.Ordinal);
        Assert.DoesNotContain("th dport 53 accept", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("socket cgroupv2", rules, StringComparison.Ordinal);
        Assert.Contains("meta skuid 0 ip daddr 192.0.2.21 meta l4proto { tcp, udp } th dport 51820 accept", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void ServiceLookupsUseOnlyTheSelectedResolversOnBothTransports()
    {
        const string config = """
            # nameserver 192.0.2.99
            nameserver 127.0.0.53
            nameserver ::1
            nameserver 192.0.2.21 # primary
            nameserver ::ffff:192.0.2.21
            search example.test
            nameserver 2001:db8::21
            nameserver 0.0.0.0
            nameserver ::
            nameserver invalid
            """;
        var upstream = VpnHandoffRules.Resolvers(config);
        var peers = new HashSet<IPEndPoint>();
        var rules = VpnHandoffRules.Build("awg0", peers, peers, VpnHandoffRules.AgentGroup, upstream);

        var expected = new[] { V4, V6 };
        Assert.Equal(expected, upstream);
        Assert.Contains(Service + " ip daddr 192.0.2.21 meta l4proto { tcp, udp } th dport 53 accept", rules, StringComparison.Ordinal);
        Assert.Contains(Service + " ip6 daddr 2001:db8::21 meta l4proto { tcp, udp } th dport 53 accept", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("meta skuid 0 meta l4proto", rules, StringComparison.Ordinal);
        var local = rules.IndexOf("oifname { \"lo\", \"awg0\" } accept", StringComparison.Ordinal);
        var permit = rules.LastIndexOf("th dport 53 accept", StringComparison.Ordinal);
        var drop = rules.IndexOf(Drop, StringComparison.Ordinal);
        var reply = rules.IndexOf("ct direction reply accept", StringComparison.Ordinal);
        Assert.True(local >= 0 && local < permit && permit < drop && drop < reply);
    }

    [Fact]
    public void ForegroundAgentUsesItsPrivateChildInsteadOfTheSharedSession()
    {
        var id = Guid.NewGuid();
        var group = VpnHandoffRules.PrivateGroup("/user.slice/session-7.scope", id);
        var owner = $"meta skuid 0 socket cgroupv2 level 3 \"user.slice/session-7.scope/amneziageo-handoff-{id:N}\"";
        var tls = new IPEndPoint(V4, 53);
        var peers = new HashSet<IPEndPoint> { tls, new(V6, 53) };
        var https = new HashSet<IPEndPoint> { tls };
        var rules = VpnHandoffRules.Build("awg0", peers, https, group, []);

        Assert.Contains(owner + " ip daddr 192.0.2.21 meta l4proto tcp th dport 53 accept", rules, StringComparison.Ordinal);
        Assert.Contains(owner + " ip6 daddr 2001:db8::21 meta l4proto { tcp, udp } th dport 53 accept", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("meta skuid 0 ip", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("socket cgroupv2 level 2", rules, StringComparison.Ordinal);
    }

    [Fact]
    public void NumericServerNeedsNoResolverAndKeepsItsHttpsRestriction()
    {
        var peers = new HashSet<IPEndPoint> { new(V6, 443) };
        var rules = VpnHandoffRules.Build("tun0", peers, peers, VpnHandoffRules.AgentGroup, []);

        Assert.Contains("meta skuid 0 ip6 daddr 2001:db8::21 meta l4proto tcp th dport 443 accept", rules, StringComparison.Ordinal);
        Assert.DoesNotContain("th dport 53 accept", rules, StringComparison.Ordinal);
        Assert.Contains("type filter hook forward priority -5; policy drop;", rules, StringComparison.Ordinal);
        Assert.Contains("oifname \"tun0\" accept", rules, StringComparison.Ordinal);
    }
}
