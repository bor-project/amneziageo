using System.Text.Json.Nodes;
using AmneziaGeo.Decl;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class XrayConfigBuilderTests
{
    [Fact]
    public void XhttpLinkPreservesEncodedTransportAndRealityOptions()
    {
        var link = "vless://89025c9d-283b-4b79-9c5f-954a9c16e802@node.example:443"
            + "?encryption=none&type=xhttp&mode=packet-up&path=%2Fa%3Fv%3D1&host=front.example"
            + "&security=reality&sni=front.example&fp=chrome&pbk=example&sid=1234"
            + "&extra=%7B%22xPaddingBytes%22%3A%22100-500%22%7D";

        var profile = XrayClientProfile.Read(link);
        Assert.NotNull(profile);
        var outbound = profile.Outbound("192.0.2.10");
        var tun = new XrayTunInput("xr-test", "Test", 1400, ["198.18.0.1/32"]);
        var config = XrayConfigBuilder.Build(tun, outbound);
        var parsed = JsonNode.Parse(config);
        Assert.NotNull(parsed);

        var inbound = parsed["inbounds"]![0]!;
        Assert.Equal("tun", (string?)inbound["protocol"]);
        Assert.Null(inbound["settings"]!["autoSystemRoutingTable"]);
        var exit = parsed["outbounds"]![0]!;
        Assert.Equal("192.0.2.10", (string?)exit["settings"]!["address"]);
        var stream = exit["streamSettings"]!;
        Assert.Equal("xhttp", (string?)stream["network"]);
        Assert.Equal("packet-up", (string?)stream["xhttpSettings"]!["mode"]);
        Assert.Equal("/a?v=1", (string?)stream["xhttpSettings"]!["path"]);
        Assert.Equal("front.example", (string?)stream["xhttpSettings"]!["host"]);
        Assert.Equal("100-500", (string?)stream["xhttpSettings"]!["extra"]!["xPaddingBytes"]);
        Assert.Equal("example", (string?)stream["realitySettings"]!["password"]);
        Assert.Equal("front.example", (string?)stream["realitySettings"]!["serverName"]);
    }

    [Fact]
    public void TunDefaultsAreSeparateFromExplicitChoices()
    {
        var builtIn = XrayTunSettings.Resolve(null);
        var mtuOnly = new ConfigTransport("xr", false, 1330, MtuMode: MtuMode.Custom);
        var custom = XrayTunSettings.Resolve(mtuOnly);
        var ipv4Only = mtuOnly with { Ipv6Mode = Ipv6Mode.Off };
        var v4 = XrayTunSettings.Resolve(ipv4Only);

        Assert.Equal(1500, builtIn.Mtu);
        Assert.True(builtIn.Ipv6);
        Assert.Equal(1330, custom.Mtu);
        Assert.True(custom.Ipv6);
        Assert.False(v4.Ipv6);
    }

    [Fact]
    public void FakeDnsUsesTheAllocatedPoolAndKeepsTunRoutesUnderAgentControl()
    {
        var tunnel = new XrayTunInput("xr-test", "Test", 1500, ["198.18.0.1/32"]);
        var outbound = new JsonObject { ["protocol"] = "freedom" };
        var options = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Client, Sniffing: XraySniffingMode.Off);
        var dns = new XrayDnsInput(53000, "1.1.1.1", "198.18.128.0/22");
        var configuration = XrayConfigBuilder.Build(tunnel, outbound, options, dns);
        var parsed = JsonNode.Parse(configuration);
        Assert.NotNull(parsed);

        var inbounds = parsed["inbounds"]!;
        var sniffing = inbounds[0]!["sniffing"]!;
        Assert.True((bool?)sniffing["enabled"]);
        Assert.True((bool?)sniffing["metadataOnly"]);
        var overrides = sniffing["destOverride"]!.AsArray();
        var protocol = Assert.Single(overrides);
        Assert.Equal("fakedns", (string?)protocol);
        Assert.Null(inbounds[0]!["settings"]!["autoSystemRoutingTable"]);
        Assert.Equal("127.0.0.1", (string?)inbounds[1]!["listen"]);
        Assert.Equal(53000, (int?)inbounds[1]!["port"]);
        Assert.Equal("198.18.128.0/22", (string?)parsed["fakedns"]!["ipPool"]);
        Assert.Equal(1023, (int?)parsed["fakedns"]!["poolSize"]);
        Assert.Equal("fakedns", (string?)parsed["dns"]!["servers"]![0]);
    }

    [Fact]
    public void BlockedTrafficCombinesNetworkPortAndTargetBeforeDirectRoutes()
    {
        var input = new XrayTunInput("ageo-test", "Test", 1500, ["198.19.0.1/32"]);
        var main = new JsonObject { ["protocol"] = "freedom", ["tag"] = "up" };
        var options = XrayTunOptions.Default;
        var json = XrayConfigBuilder.Build(input, main, options);
        var direct = new XrayRoutingBucket(["192.0.2.0/24"], [], ["dir=/opt/browser"]);
        var empty = new XrayRoutingBucket([], []);
        var filters = TrafficFilter.ReadBlocked(
        [
            new(GeoRuleKind.App, "flow=tcp;443-445;cidr:192.0.2.0/24", RouteRole.Block),
            new(GeoRuleKind.App, "flow=udp;53;app:pkg=org.example.browser", RouteRole.Block),
            new(GeoRuleKind.App, "flow=udp;53;any", RouteRole.Proxy),
        ]);
        var routing = new XrayRoutingInput(empty, direct, empty, true, false)
        {
            BlockedTraffic = filters,
        };

        var result = XrayRoutingBuilder.Build(json, routing);
        var config = JsonNode.Parse(result);
        var rules = config!["routing"]!["rules"]!.AsArray();

        Assert.Equal(4, rules.Count);
        Assert.Equal("ageo-block", (string?)rules[0]!["outboundTag"]);
        Assert.Equal("tcp", (string?)rules[0]!["network"]);
        Assert.Equal("443-445", (string?)rules[0]!["port"]);
        Assert.Equal("192.0.2.0/24", (string?)rules[0]!["ip"]![0]);
        Assert.Equal("ageo-block", (string?)rules[1]!["outboundTag"]);
        Assert.Equal("udp", (string?)rules[1]!["network"]);
        Assert.Equal("53", (string?)rules[1]!["port"]);
        Assert.Equal("org.example.browser", (string?)rules[1]!["process"]![0]);
        Assert.Equal("ageo-direct", (string?)rules[2]!["outboundTag"]);
        Assert.Equal("/opt/browser/", (string?)rules[3]!["process"]![0]);
    }

    [Fact]
    public void TunDnsIsScopedToItsAddressAndPrecedesAgentRules()
    {
        var input = new XrayTunInput("ageo-test", "Test", 1500, ["198.19.0.1/30"]);
        var main = new JsonObject { ["protocol"] = "freedom", ["tag"] = "up" };
        var options = XrayTunOptions.Default;
        var dns = new XrayDnsInput(53, "1.1.1.1", TunAddress: "198.19.0.2");
        var builder = XrayConfigBuilder.Build(input, main, options, dns);

        var allow = new XrayRoutingBucket([], [], ["vpn-app"]);
        var direct = new XrayRoutingBucket(["192.0.2.0/24"], []);
        var block = new XrayRoutingBucket([], [new GeoDomain(GeoDomainKind.Domain, "example.org")]);
        var profile = new XrayRoutingInput(allow, direct, block, false, false);
        var config = XrayRoutingBuilder.Build(builder, profile);
        var parsed = JsonNode.Parse(config);
        Assert.NotNull(parsed);
        Assert.Single(parsed["inbounds"]!.AsArray());
        var rules = parsed["routing"]!["rules"]!.AsArray();

        Assert.Equal("tun", (string?)rules[0]!["inboundTag"]![0]);
        Assert.Equal("198.19.0.2", (string?)rules[0]!["ip"]![0]);
        Assert.Equal("53", (string?)rules[0]!["port"]);
        Assert.Equal("ageo-dns-out", (string?)rules[0]!["outboundTag"]);
        Assert.Equal("domain:example.org", (string?)rules[1]!["domain"]![0]);
        Assert.Equal("ageo-block", (string?)rules[1]!["outboundTag"]);
        Assert.Equal("192.0.2.0/24", (string?)rules[2]!["ip"]![0]);
        Assert.Equal("vpn-app", (string?)rules[3]!["process"]![0]);
        Assert.Equal("up", (string?)rules[3]!["outboundTag"]);
        Assert.Equal("ageo-direct", (string?)rules[4]!["outboundTag"]);
    }

    [Fact]
    public void TunOptionsRoundTripAndRequireTheSelectedDnsSource()
    {
        var settings = new XrayTunOptions(
            CustomJson: """{"dns":{"servers":["https://dns.example.net/dns-query"]}}""",
            UseJsonDns: true,
            FakeDns: XrayFakeDnsMode.Client);
        var serialized = settings.Write();
        var wasRead = XrayTunOptions.TryRead(serialized, out var saved);

        Assert.True(wasRead);
        Assert.Equal(settings, saved);

        var missingResolver = settings with { CustomJson = "{}" };
        var unsupportedServerMode = settings with { FakeDns = XrayFakeDnsMode.Server };
        var unmanagedRoutes = settings with { CustomJson = """{"routing":{"rules":[]}}""" };
        Assert.False(missingResolver.IsValid);
        Assert.False(unsupportedServerMode.IsValid);
        Assert.False(unmanagedRoutes.IsValid);
    }

    [Fact]
    public void FullJsonKeepsSourceAndReusesItsOutboundsAndRouting()
    {
        var source = """
            {
              "remarks": "Custom profile",
              "inbounds": [{"tag":"socks","protocol":"socks","listen":"127.0.0.1","port":1080}],
              "outbounds": [
                {"tag":"up","protocol":"vless","settings":{"vnext":[{"address":"node.example","port":443,"users":[{"id":"89025c9d-283b-4b79-9c5f-954a9c16e802","encryption":"none"}]}]},
                 "streamSettings":{"network":"ws","security":"tls","tlsSettings":{},"wsSettings":{"path":"/custom"}}},
                {"tag":"direct","protocol":"freedom"}
              ],
              "routing":{"domainStrategy":"AsIs","rules":[{"inboundTag":["socks"],"domain":["domain:example.org"],"outboundTag":"direct"}]},
              "dns":{"servers":["https://dns.example.net/dns-query","localhost"]}
            }
            """;
        var imported = VpnLinkCodec.TryDecode(source);
        Assert.NotNull(imported);
        Assert.Equal(source, imported.ConfText);
        var profile = XrayClientProfile.Read(imported.ConfText);
        Assert.NotNull(profile?.Json);
        Assert.True(profile.Json.HasDns);
        Assert.Equal("node.example", profile.Endpoint.Host);
        var addresses = new Dictionary<Uri, string> { [profile.Endpoint] = "192.0.2.10" };
        var tun = new XrayTunInput("xr-test", "Test", 1500, ["198.18.0.1/32"]);
        var relay = new XrayDnsInput(53000, "1.1.1.1");
        var config = XrayConfigBuilder.BuildImported(tun, profile.Json, addresses, XrayTunOptions.Default, relay);
        var parsed = JsonNode.Parse(config);
        Assert.NotNull(parsed);

        var inbounds = parsed["inbounds"]!.AsArray();
        Assert.Equal(2, inbounds.Count);
        Assert.Equal("tun", (string?)inbounds[0]!["protocol"]);
        Assert.Equal("127.0.0.1", (string?)inbounds[1]!["listen"]);
        var outbound = parsed["outbounds"]![0]!;
        Assert.Equal("192.0.2.10", (string?)outbound["settings"]!["vnext"]![0]!["address"]);
        Assert.Equal("node.example", (string?)outbound["streamSettings"]!["tlsSettings"]!["serverName"]);
        Assert.Equal("/custom", (string?)outbound["streamSettings"]!["wsSettings"]!["path"]);
        var rules = parsed["routing"]!["rules"]!.AsArray();
        Assert.Equal("ageo-dns-in", (string?)rules[0]!["inboundTag"]![0]);
        Assert.Equal("tun", (string?)rules[1]!["inboundTag"]![0]);
        Assert.Equal("direct", (string?)rules[1]!["outboundTag"]);
        var resolvers = parsed["dns"]!["servers"]!.AsArray();
        var resolver = Assert.Single(resolvers);
        Assert.Equal("https://dns.example.net/dns-query", (string?)resolver);
    }

    [Fact]
    public void FullJsonDoesNotReadExternalCertificateFiles()
    {
        var source = """
            {"outbounds":[{"protocol":"trojan","settings":{"servers":[{"address":"node.example","port":443}]},
             "streamSettings":{"security":"tls","tlsSettings":{"certificates":[{"keyFile":"C:/example.key"}]}}}]}
            """;
        var config = XrayJsonConfig.Read(source);
        Assert.Null(config);
    }
}
