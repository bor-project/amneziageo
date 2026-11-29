using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The MTU a tunnel comes up with is a choice of three: the size the client picks for the link, the one the
/// config text declares, and the one a person set. A packet that comes out too large is fragmented or dropped by
/// the path, so the picked size has to leave room for the headers and for the padding a 3.1 profile adds.
/// </summary>
public sealed class MtuPlanTests
{
    private const string Plain = """
        [Interface]
        Address = 10.0.0.2/32
        Jc = 4
        S1 = 30
        H1 = 1234567
        """;

    private const string Extended = """
        [Interface]
        Address = 10.0.0.2/32
        Jc = 4
        H1 = 1234567-2234567
        ContentPaddingAddition = 0-44
        RandomTrailers = on
        """;

    private static string WithMtu(string config, int mtu) => config + "\nMTU = " + mtu + "\n";

    [Fact]
    public void Auto_LeavesRoomForTheHeaders()
    {
        Assert.Equal(1440, MtuPlan.Ceiling(Plain));
    }

    [Fact]
    public void Auto_LeavesRoomForThePaddingA31ProfileAdds()
    {
        // 1500 - 60 header - 44 padding - 16 trailer.
        Assert.Equal(1380, MtuPlan.Ceiling(Extended));
    }

    [Fact]
    public void Auto_ChargesNothingForKeysTheConfigTurnedOff()
    {
        var off = """
            [Interface]
            Address = 10.0.0.2/32
            S1 = 86
            H1 = 1701064620
            RandomTrailers = off
            DisableCookies = off
            """;

        Assert.Equal(1440, MtuPlan.Ceiling(off));
    }

    [Fact]
    public void Auto_ChargesOnlyThePaddingTheConfigNames()
    {
        var padded = """
            [Interface]
            Address = 10.0.0.2/32
            ContentPaddingAddition = 13-42
            """;

        Assert.Equal(1398, MtuPlan.Ceiling(padded));
    }

    [Fact]
    public void Auto_FollowsTheLinkWhenItCarriesLess()
    {
        Assert.Equal(1432, MtuPlan.Ceiling(Plain, 1492));
    }

    [Fact]
    public void Auto_NeverGoesOverWhatTheConfigDeclares()
    {
        Assert.Equal(1340, MtuPlan.Resolve(MtuMode.Auto, 0, WithMtu(Plain, 1340)));
    }

    [Fact]
    public void Auto_IgnoresTheStoredSize()
    {
        Assert.Equal(1440, MtuPlan.Resolve(MtuMode.Auto, 1200, Plain));
    }

    [Fact]
    public void Config_TakesTheDeclaredSizeOverTheStoredOne()
    {
        Assert.Equal(1340, MtuPlan.Resolve(MtuMode.Config, 1200, WithMtu(Plain, 1340)));
    }

    [Fact]
    public void Config_WithoutOneDeclared_TakesTheDefault()
    {
        Assert.Equal(WgConfigEditor.DefaultMtu, MtuPlan.Resolve(MtuMode.Config, 1200, Plain));
    }

    [Fact]
    public void Custom_TakesTheStoredSize()
    {
        Assert.Equal(1300, MtuPlan.Resolve(MtuMode.Custom, 1300, WithMtu(Plain, 1340)));
    }

    [Fact]
    public void Custom_BelowTheSmallestSize_IsRaisedToIt()
    {
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Custom, 1279, Plain));
    }

    [Fact]
    public void ADeclaredSizeBelowTheSmallestOne_IsRaisedToItInEveryMode()
    {
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Config, 0, WithMtu(Plain, 1200)));
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Custom, 0, WithMtu(Plain, 1200)));
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Auto, 0, WithMtu(Plain, 1200)));
    }

    [Fact]
    public void Auto_UnderALinkOf1400InAWebsocket_StaysAtTheSmallestSize()
    {
        var trailers = """
            [Interface]
            Address = 10.0.0.2/32
            RandomTrailers = on
            """;

        // 1400 - 78 carrier - 32 tunnel - 16 trailer.
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Auto, 0, trailers, 1400, webSocket: true));
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Auto, 0, Plain, 1339));
    }

    [Fact]
    public void Custom_WithoutAStoredSize_FallsBackToTheConfig()
    {
        Assert.Equal(1340, MtuPlan.Resolve(MtuMode.Custom, 0, WithMtu(Plain, 1340)));
    }

    [Fact]
    public void Auto_LeavesRoomForTheWebsocketCarrier()
    {
        // 1500 - 78 carrier - 32 tunnel.
        Assert.Equal(1390, MtuPlan.Ceiling(Plain, MtuModes.MaxMtu, webSocket: true));
    }

    [Fact]
    public void Auto_CountsTheWebsocketCarrierAndThePaddingTogether()
    {
        // 1500 - 78 carrier - 32 tunnel - 44 padding - 16 trailer.
        Assert.Equal(1330, MtuPlan.Ceiling(Extended, MtuModes.MaxMtu, webSocket: true));
    }

    [Fact]
    public void Custom_KeepsItsSizeWhateverCarriesIt()
    {
        Assert.Equal(1400, MtuPlan.Resolve(MtuMode.Custom, 1400, Plain, MtuModes.MaxMtu, webSocket: true));
    }

    [Fact]
    public void Ceiling_StaysWithinTheAllowedSizes()
    {
        Assert.Equal(MtuModes.Ipv6MinMtu, MtuPlan.Ceiling(Extended, 300));
        Assert.Equal(1440, MtuPlan.Ceiling(Plain, 9000));
    }

    [Fact]
    public void Mode_ReadsWhatWasStored()
    {
        Assert.Equal(MtuMode.Auto, MtuModes.From(0));
        Assert.Equal(MtuMode.Config, MtuModes.From(1));
        Assert.Equal(MtuMode.Custom, MtuModes.From(2));
        Assert.Equal(MtuMode.Auto, MtuModes.From(7));
    }

    [Fact]
    public void Mode_ReadsWhatWasTyped()
    {
        Assert.True(MtuModes.TryParse("auto", out var auto, out var noSize));
        Assert.Equal(MtuMode.Auto, auto);
        Assert.Equal(0, noSize);

        Assert.True(MtuModes.TryParse("config", out var config, out _));
        Assert.Equal(MtuMode.Config, config);

        Assert.True(MtuModes.TryParse("1380", out var custom, out var size));
        Assert.Equal(MtuMode.Custom, custom);
        Assert.Equal(1380, size);
    }

    [Fact]
    public void Mode_TurnsDownASizeNoTunnelTakes()
    {
        Assert.False(MtuModes.TryParse("0", out _, out _));
        Assert.False(MtuModes.TryParse("9000", out _, out _));
        Assert.False(MtuModes.TryParse("wide", out _, out _));
    }

    [Theory]
    [InlineData(1, 576)]
    [InlineData(575, 576)]
    [InlineData(576, 576)]
    [InlineData(1200, 1200)]
    [InlineData(1279, 1279)]
    [InlineData(1280, 1280)]
    public void Custom_UsesTheActiveIpFamilyMinimum(int requested, int ipv4)
    {
        Assert.Equal(ipv4, MtuPlan.Resolve(MtuMode.Custom, requested, Plain, ipv6: false));
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Custom, requested, Plain, ipv6: true));
    }

    [Fact]
    public void Config_UsesTheDeclaredIpv4Size()
    {
        Assert.Equal(1200, MtuPlan.Resolve(MtuMode.Config, 0, WithMtu(Plain, 1200), ipv6: false));
        Assert.Equal(1280, MtuPlan.Resolve(MtuMode.Auto, 0, WithMtu(Plain, 1200), ipv6: false));
    }

    [Fact]
    public void ResolveForLink_UsesTheEffectiveIpv6Mode()
    {
        var config = WithMtu(Plain, 1200);
        var transport = new ConfigTransport("office", false, 1200, MtuMode: MtuMode.Custom) { Ipv6Mode = Ipv6Mode.Off };
        Assert.Equal(1200, MtuPlan.ResolveForLink(transport, config));
        Assert.Equal(1280, MtuPlan.ResolveForLink(transport with { Ipv6Mode = Ipv6Mode.On }, config));
    }

    [Theory]
    [InlineData("1", 1)]
    [InlineData("1200", 1200)]
    [InlineData("1280", 1280)]
    public void Mode_PreservesTheRequestedSize(string input, int expected)
    {
        Assert.True(MtuModes.TryParse(input, out var mode, out var size));
        Assert.Equal(MtuMode.Custom, mode);
        Assert.Equal(expected, size);
    }

    [Fact]
    public void Mode_KeepsTheStoredOneWhenTheNameIsUnknown()
    {
        Assert.Equal(MtuMode.Custom, MtuModes.Parse("", MtuMode.Custom));
        Assert.Equal(MtuMode.Auto, MtuModes.Parse("auto", MtuMode.Custom));
    }

    [Fact]
    public void OnlyTheCustomMode_LeavesTheSizeToThePerson()
    {
        Assert.True(MtuModes.IsReadOnly(MtuMode.Auto));
        Assert.True(MtuModes.IsReadOnly(MtuMode.Config));
        Assert.False(MtuModes.IsReadOnly(MtuMode.Custom));
    }
}
