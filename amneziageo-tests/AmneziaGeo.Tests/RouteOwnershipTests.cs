using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// A route past the tunnel that stood there before the client asked for it belongs to whoever put it: the client
/// takes back only a route it put itself or one a tunnel of its own records.
/// </summary>
public sealed class RouteOwnershipTests
{
    private const uint Put = 0;
    private const uint AlreadyThere = 5010;
    private const uint Refused = 5;
    private const string Record = "203.0.113.7 19 192.168.1.1";

    private static Lazy<RouteStateFile.Held> Recorded(params string[] records)
    {
        return new Lazy<RouteStateFile.Held>(() =>
        {
            var held = new RouteStateFile.Held();
            held.Add(records);
            return held;
        });
    }

    [Fact]
    public void ARouteTheTunnelPut_IsItsOwn_AndNobodyIsAskedWhoRecordsIt()
    {
        var recorded = Recorded();

        Assert.True(RouteManager.Ours(Put, recorded, Record));
        Assert.False(recorded.IsValueCreated);
    }

    [Fact]
    public void ARouteThatStoodThereAlready_IsNotTheClients()
    {
        Assert.False(RouteManager.Ours(AlreadyThere, Recorded(), Record));
    }

    [Fact]
    public void ARouteThatStoodThereAlready_IsTheClients_WhenATunnelOfItRecordsTheRoute()
    {
        Assert.True(RouteManager.Ours(AlreadyThere, Recorded(Record), Record));
        Assert.True(RouteManager.Ours(AlreadyThere, Recorded("203.0.113.7"), Record));
    }

    [Fact]
    public void ARouteThatStoodThereAlready_IsNotTheClients_WhenItsTunnelsRecordAnotherHopOrAnotherDestination()
    {
        Assert.False(RouteManager.Ours(AlreadyThere, Recorded("203.0.113.7 19 192.168.1.254"), Record));
        Assert.False(RouteManager.Ours(AlreadyThere, Recorded("203.0.113.8 19 192.168.1.1"), Record));
    }

    [Fact]
    public void ARouteThatCouldNotBePut_IsNotTheClients()
    {
        Assert.False(RouteManager.Ours(Refused, Recorded(Record), Record));
    }

    [Fact]
    public void OwnedHostRouteRecordKeepsItsExactInterfaceAndHop()
    {
        var route = new RouteManager.HostRoute(0x077100cb, 0x0101a8c0, 19, 1689399783849984, 1, 10_000);

        Assert.Equal(route, RouteManager.HostRoute.Parse(route.Serialize()));
        Assert.NotEqual(route.FileName, (route with { NextHop = 0 }).FileName);
        Assert.NotEqual(route.FileName, (route with { Metric = 0 }).FileName);
        Assert.Null(RouteManager.HostRoute.Parse(route.Serialize().TrimEnd()));
        Assert.Null(RouteManager.HostRoute.Parse("203.0.113.7 19 192.168.1.1\n"));
        Assert.Null(RouteManager.HostRoute.Parse("1 0 19 0 1 10000\n"));
    }

    [Theory]
    [InlineData(3u, 0u, 1u, 9u, 19_300L, true)]
    [InlineData(2u, 0u, 1u, 9u, 19_300L, false)]
    [InlineData(3u, 2u, 1u, 9u, 19_300L, false)]
    [InlineData(3u, 0u, 41u, 9u, 19_300L, false)]
    [InlineData(3u, 0u, 1u, 1u, 19_300L, false)]
    [InlineData(3u, 0u, 1u, 0u, 9_999L, false)]
    public void OnlyAnUnchangedManuallyCreatedHostRouteMatches(uint protocol, uint origin, uint metric, uint age, long now, bool matches)
    {
        var route = new RouteManager.HostRoute(0x077100cb, 0, 19, 1689399783849984, 1, 10_000);

        Assert.Equal(matches, route.Matches(protocol, origin, metric, age, now));
    }
}
