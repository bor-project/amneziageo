using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

/// <summary>
/// A machine looks addresses up through one tunnel, so a name matched by a rule riding another one arrives at
/// the holder. It has to tell whose name it is before it can hand it over.
/// </summary>
public sealed class FleetLentNamesTests
{
    [Fact]
    public void ANameARuleOfAnotherTunnelMatchesNamesThatTunnel()
    {
        var youtube = new GeoDomain(GeoDomainKind.Domain, "youtube.com");
        var tracker = new GeoDomain(GeoDomainKind.Full, "rutracker.org");
        var bravo = new NameRules([youtube], [], []);
        var charlie = new NameRules([tracker], [], []);
        var owners = new List<FleetLentOwner>
        {
            new("bravo", bravo),
            new("charlie", charlie),
        };

        var suffix = FleetLentNames.Pick(owners, "www.youtube.com");
        var full = FleetLentNames.Pick(owners, "rutracker.org");
        var other = FleetLentNames.Pick(owners, "example.com");
        var subdomain = FleetLentNames.Pick(owners, "forum.rutracker.org");
        var alone = FleetLentNames.Pick([], "www.youtube.com");

        Assert.Equal("bravo", suffix.Owner);
        Assert.Equal("charlie", full.Owner);
        Assert.Null(other.Owner);
        Assert.Null(subdomain.Owner);
        Assert.Null(alone.Owner);
    }
}
