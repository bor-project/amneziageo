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
}
