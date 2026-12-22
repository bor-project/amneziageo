using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetRangeHandoffTests
{
    private const long ListId = 9;
    private const string Host = "cidr:203.0.113.7/32";
    private const string Network = "cidr:198.51.100.0/24";

    private static FleetControl CreateFleet()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(["main", "first", "second"]);
        fleet.SetRole("main", TunnelRoles.Primary);
        fleet.SetRole("first", TunnelRoles.Reserve);
        fleet.SetRole("second", TunnelRoles.Reserve);
        fleet.Add("main");
        fleet.Add("first");
        fleet.Add("second");
        return fleet;
    }

    private static RuleRoute To(string server, string fallback)
    {
        var primary = RuleTarget.Parse(server);
        var reserve = RuleTarget.Parse(fallback);
        return new RuleRoute(primary, reserve);
    }

    [Theory]
    [InlineData(32, 32, 8, true)]
    [InlineData(32, 24, 8, false)]
    [InlineData(24, 24, 9, false)]
    [InlineData(128, 128, 9, false)]
    [InlineData(64, 64, 8, true)]
    [InlineData(64, 128, 8, false)]
    public void AStandingRouteMustMatchItsTunnelAndPrefix(
        byte prefix,
        byte actualPrefix,
        uint adapter,
        bool expected)
    {
        var matches = RouteManager.MatchesTunnelPrefix(8, prefix, adapter, actualPrefix);
        Assert.Equal(expected, matches);
    }

    [Theory]
    [InlineData("203.0.113.7/32")]
    [InlineData("198.51.100.0/24")]
    [InlineData("2001:db8:20::/64")]
    [InlineData("2001:db8::1/128")]
    public async Task ReassignmentPreparesAllReceiversBeforeThePreviousOwnerReleases(string cidr)
    {
        var fleet = CreateFleet();
        var token = $"cidr:{cidr}";
        var key = FleetTargets.Key(ListId, token);
        var rule = new GeoRule(GeoRuleKind.Cidr, cidr);
        var first = To("first", "main");
        var second = To("second", "first");
        fleet.SetTarget(key, first);
        var before = fleet.Share("first", ListId, [rule]);
        Assert.Single(before);

        var standing = new HashSet<string>(StringComparer.Ordinal) { "first" };
        var calls = new List<string>();
        fleet.SetTarget(key, second);
        var transferred = await FleetHostedService.HandoffAsync(fleet.Wanted, SendAsync, CancellationToken.None).ConfigureAwait(false);
        Assert.True(transferred);
        Assert.Equal(["second"], standing);
        Assert.Equal(["prepare-rules", "prepare-rules", "prepare-rules", "rules", "rules", "rules"], calls);

        fleet.Remove("second");
        var fallback = fleet.Share("first", ListId, [rule]);
        Assert.Single(fallback);
        fleet.Add("second");
        var restored = fleet.Share("second", ListId, [rule]);
        var old = fleet.Share("first", ListId, [rule]);
        Assert.Single(restored);
        Assert.Empty(old);

        Task<string?> SendAsync(string name, string operation)
        {
            calls.Add(operation);
            var active = fleet.Share(name, ListId, [rule]);
            if (operation == RuntimeSnapshotPipe.OpPrepareRules && active.Count > 0)
            {
                standing.Add(name);
            }

            if (operation == RuntimeSnapshotPipe.OpRules && active.Count == 0)
            {
                standing.Remove(name);
            }

            Assert.NotEmpty(standing);
            return Task.FromResult<string?>("ok");
        }
    }

    [Theory]
    [InlineData(null)]
    [InlineData("-")]
    public async Task MissingAcknowledgementKeepsTheOldRoute(string? response)
    {
        var calls = new List<string>();
        var transferred = await FleetHostedService.HandoffAsync(["first", "second"], SendAsync, CancellationToken.None).ConfigureAwait(false);
        Assert.False(transferred);
        Assert.Equal(["prepare-rules", "prepare-rules"], calls);

        Task<string?> SendAsync(string name, string operation)
        {
            calls.Add(operation);
            var answer = name == "first" ? "ok" : response;
            return Task.FromResult(answer);
        }
    }

    [Fact]
    public async Task SupersededTransferDoesNotReleaseThePreviousOwner()
    {
        using var change = new CancellationTokenSource();
        var calls = new List<string>();
        var transferred = await FleetHostedService.HandoffAsync(["first", "second"], SendAsync, change.Token).ConfigureAwait(false);
        Assert.False(transferred);
        Assert.Equal(["prepare-rules", "prepare-rules"], calls);

        Task<string?> SendAsync(string name, string operation)
        {
            calls.Add(operation);
            if (name == "second")
            {
                change.Cancel();
            }

            return Task.FromResult<string?>("ok");
        }
    }

    [Fact]
    public void ListAndChangedAssignmentsAreSavedInOneCommand()
    {
        var fleet = CreateFleet();
        var before = fleet.StampOf("main");
        var values = new[] { "9", "example", $"proxy|{Host}", $"proxy|{Network}" };
        var changes = new Dictionary<string, RuleRoute>
        {
            [Host] = To("first", "second"),
            [Network] = To("second", "first")
        };
        var command = FleetRuleEdits.Save(values, changes);
        Assert.Equal(FleetOps.SaveRules, command.Op);
        var parsed = FleetRuleEdits.TryRead(command.Args, out var list, out var edits);
        Assert.True(parsed);
        Assert.Equal(values, list);

        var tokens = new HashSet<string>(StringComparer.Ordinal) { Host, Network };
        fleet.ReplaceRules(ListId, tokens, edits);
        var after = fleet.StampOf("main");
        Assert.NotEqual(before, after);
        var hostKey = FleetTargets.Key(ListId, Host);
        var networkKey = FleetTargets.Key(ListId, Network);
        var address = fleet.TargetOf(hostKey);
        var subnet = fleet.TargetOf(networkKey);
        Assert.Equal(changes[Host], address);
        Assert.Equal(changes[Network], subnet);

        tokens.Remove(Network);
        fleet.ReplaceRules(ListId, tokens, null);
        var unchanged = fleet.TargetOf(hostKey);
        var removed = fleet.TargetOf(networkKey);
        Assert.Equal(address, unchanged);
        Assert.Equal(RuleRoute.Default, removed);
    }

    [Fact]
    public void EditsWithoutNewTargetsKeepTheExistingProtocol()
    {
        var changes = new Dictionary<string, RuleRoute>();
        var command = FleetRuleEdits.Save(["9", "example", "proxy|domain:example.org"], changes);
        Assert.Equal(IpcContract.OpSaveRoutingList, command.Op);
    }

    [Fact]
    public void IncompleteOrUnrelatedAssignmentsAreRejected()
    {
        var different = new[] { "1", Host, "first", "second", "9", "example", $"direct|{Host}" };
        var invalid = FleetRuleEdits.TryRead(different, out _, out _);
        Assert.False(invalid);
        var incomplete = FleetRuleEdits.TryRead(["2147483647", Host, "first", "second", "9", "example"], out _, out _);
        Assert.False(incomplete);
    }
}
