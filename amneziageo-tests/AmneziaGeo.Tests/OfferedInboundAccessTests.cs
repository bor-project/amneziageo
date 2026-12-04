using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;

using Xunit;

namespace AmneziaGeo.Tests;

public sealed class OfferedInboundAccessTests
{
    private const string Config = "[Interface]\nAddress = 10.8.0.2/24, fd00:8::2/64\n[Peer]\nAllowedIPs = 0.0.0.0/0, ::/0\n";

    [Theory]
    [InlineData("{}")]
    [InlineData("null")]
    [InlineData("[]")]
    [InlineData("{\"version\":2,\"sources\":[]}")]
    [InlineData("{\"version\":\"1\",\"sources\":[]}")]
    [InlineData("{\"version\":1,\"sources\":[\"0.0.0.0/0\"]}")]
    [InlineData("{\"version\":1,\"sources\":[\"10.0.0.0/8\"]}")]
    [InlineData("{\"version\":1,\"sources\":[\"::/0\"]}")]
    [InlineData("{\"version\":1,\"sources\":[\"127.0.0.1\"]}")]
    [InlineData("{\"version\":1,\"sources\":[\"224.0.0.1\"]}")]
    [InlineData("{\"version\":1,\"sources\":[\"10.9.0.2\"],\"error\":\"too-many-inbound-sources\"}")]
    public void InvalidOffersDoNotFallBackToTheLocalNetwork(string value)
    {
        var offer = Offer(value);
        Assert.True(offer.HasInboundAccess);
        Assert.Null(offer.InboundAccess);
        Assert.Empty(TunnelInbound.Of(Config, new("sample", false, AllowInbound: true, InboundNetwork: true), offer));
    }

    [Fact]
    public void AHostListAddsExactIpv4AndIpv6RoutesOnly()
    {
        var offer = Offer("{\"version\":1,\"sources\":[\"10.9.0.2\",\"fd00:9::2\",\"10.9.0.2/32\"]}");
        Assert.Equal(["10.9.0.2/32", "fd00:9::2/128"], TunnelInbound.Of(Config,
            new("sample", false, AllowInbound: true, InboundNetwork: true), offer));
        Assert.Empty(TunnelInbound.Of(Config, new("sample", false), offer));
    }

    [Fact]
    public void ServerOnlyLocalAccessDoesNotAcceptOfferedClients()
    {
        var offer = Offer("{\"version\":1,\"sources\":[\"10.8.0.1\",\"10.9.0.2\",\"fd00:8::1\"]}");
        Assert.Equal(["10.8.0.1/32", "fd00:8::1/128"], TunnelInbound.Of(Config,
            new("sample", false, AllowInbound: true, InboundNetwork: false), offer));
    }

    [Fact]
    public void AClosedPolicyKeepsBothLocalModesClosed()
    {
        var offer = Offer("{\"version\":1,\"sources\":[]}");
        Assert.NotNull(offer.InboundAccess);
        Assert.Empty(TunnelInbound.Of(Config, new("sample", false, AllowInbound: true), offer));
        Assert.Empty(TunnelInbound.Of(Config, new("sample", false, AllowInbound: true, InboundNetwork: true), offer));
    }

    [Fact]
    public void LegacyServersRetainTheLocalSetting()
    {
        var transport = new ConfigTransport("sample", false, AllowInbound: true, InboundNetwork: true);
        Assert.Equal(TunnelInbound.Of(Config, transport), TunnelInbound.Of(Config, transport, ServerOffer.None));
        Assert.Equal(TunnelInbound.Ranges(["10.8.0.2/24", "fd00:8::2/64"], true),
            TunnelInbound.Of(Config, transport, ServerOffer.None));
    }

    [Fact]
    public void PermissionChangesRefreshTheOfferButOrderingDoesNot()
    {
        var first = Offer("{\"version\":1,\"sources\":[\"10.9.0.2\",\"10.9.0.3\"]}");
        var ordered = Offer("{\"version\":1,\"sources\":[\"10.9.0.3\",\"10.9.0.2\"]}");
        var changed = Offer("{\"version\":1,\"sources\":[\"10.9.0.2\"]}");
        Assert.True(first.Settles(ordered));
        Assert.False(first.Settles(changed));
        Assert.False(first.SettlesInbound(ServerOffer.None));
        Assert.False(first.SettlesInbound(Offer("null")));
    }

    private static ServerOffer Offer(string value)
    {
        using var json = JsonDocument.Parse(value);
        return new ServerOffer("1.0.3.6", "test", new Dictionary<string, JsonElement>
        {
            [ServerOffer.InboundAccessFeature] = json.RootElement,
        });
    }
}
