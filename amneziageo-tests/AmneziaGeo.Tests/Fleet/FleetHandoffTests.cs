using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetHandoffTests
{
    [Theory]
    [InlineData("awg", "xray")]
    [InlineData("xray", "awg")]
    public void ReturningPrimaryDialsBeforeTakingTheRouteAndResolver(string primary, string backup)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { primary, backup, "third" };
        fleet.SetOrder(order);
        fleet.Add(backup);
        fleet.Add("third");
        var holder = Publish(live, backup, TunnelDuties.Sole);
        Publish(live, "third", TunnelDuties.None);
        fleet.Add(primary);

        var pending = FleetHostedService.PlanChange(order, Running, fleet.For);
        Assert.Empty(pending.Stop);
        Assert.Equal([primary], pending.Start);
        CheckBackup();
        var starting = fleet.For(primary);
        Assert.Equal(TunnelDuties.None, starting);
        var candidate = Publish(live, primary, starting, connected: false);
        CheckBackup();
        candidate.SetConnected(true);
        candidate.HoldTraffic();
        CheckBackup();
        candidate.SetConnected(true);
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal(primary, fleet.Carrier);
        var promoted = fleet.For(primary);
        Assert.Equal(TunnelDuties.Sole, promoted);
        var move = FleetHostedService.PlanChange(order, Running, fleet.For);
        Assert.Equal([primary, backup], move.Stop);
        Assert.Equal([primary, backup], move.Start);
        var premature = FleetHostedService.CanReleaseHandoff(fleet, live, primary, true);
        Assert.False(premature);

        TunnelDuties? Running(string name)
        {
            if (name == backup)
            {
                return TunnelDuties.Sole;
            }

            return live.Of(name) is null ? null : TunnelDuties.None;
        }

        void CheckBackup()
        {
            var down = live.Fallen();
            fleet.RefreshCarrier(down);
            var expected = fleet.Describe(order);
            var actual = FleetStatusBroker.DescribeCarrier(expected, live);
            Assert.Equal(backup, actual.Carrier);
            var active = live.Carrier(backup);
            Assert.Same(holder, active);
            var duties = fleet.For(backup);
            Assert.Equal(TunnelDuties.Sole, duties);
        }
    }

    [Fact]
    public void FailedAndCancelledReturnLeavesTheConnectedBackupInPlace()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "backup" };
        fleet.SetOrder(order);
        fleet.Add("backup");
        Publish(live, "backup", TunnelDuties.Sole);
        fleet.Add("main");
        var candidate = Publish(live, "main", TunnelDuties.None, connected: false);
        candidate.FailConnect(default, null);
        var failed = live.Fallen();
        fleet.RefreshCarrier(failed);
        Assert.Equal("backup", fleet.Carrier);
        fleet.Remove("main");
        live.Drop("main");
        fleet.Add("main");
        Assert.Equal("backup", fleet.Carrier);
        fleet.Remove("backup");
        Assert.Equal("main", fleet.Carrier);
    }

    [Fact]
    public void ANewPriorityWinsOverTheLateReplyFromTheReturningPrimary()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "backup", "third" };
        fleet.SetOrder(order);
        fleet.Add("backup");
        fleet.Add("third");
        Publish(live, "backup", TunnelDuties.Sole);
        Publish(live, "third", TunnelDuties.None);
        fleet.Add("main");
        var returning = Publish(live, "main", TunnelDuties.None, connected: false);
        var pending = fleet.ChangeToken;
        Assert.Equal("main", fleet.Primary);
        Assert.Equal("backup", fleet.Carrier);

        fleet.Place("third", TunnelRoles.Lead);
        Assert.True(pending.IsCancellationRequested);
        returning.SetConnected(true);
        var down = live.Fallen();
        fleet.RefreshCarrier(down);
        Assert.Equal("third", fleet.Primary);
        Assert.Equal("third", fleet.Carrier);
        var stale = FleetHostedService.CanReleaseHandoff(fleet, live, "main", true);
        Assert.False(stale);
    }

    [Fact]
    public async Task SwitchKeepsOnlyConfirmedAdaptersOfUnchangedConnectedPeers()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] { "main", "target", "independent", "held", "down", "removed", "late", "replaced", "empty", "owner", "unconfirmed" };
        fleet.SetOrder(names);
        foreach (var name in names)
        {
            fleet.Add(name);
            var duties = fleet.For(name);
            var online = name != "down";
            var member = Publish(live, name, duties, online);
            if (name == "held")
            {
                member.HoldTraffic();
            }
        }

        fleet.Remove("removed");
        var changing = new[] { "main", "target" };
        var requested = new HashSet<string>();
        var ct = TestContext.Current.CancellationToken;
        var allowed = await FleetHandoff.ReadAdaptersAsync(fleet, changing, ReadAsync, ct).ConfigureAwait(false);
        var only = Assert.Single(allowed);
        Assert.Equal(77UL, only);
        Assert.DoesNotContain("main", requested);
        Assert.DoesNotContain("target", requested);
        Assert.DoesNotContain("held", requested);
        Assert.DoesNotContain("down", requested);
        Assert.DoesNotContain("removed", requested);

        Task<RuntimeSnapshotPipe.VpnPeer?> ReadAsync(string name, CancellationToken token)
        {
            Assert.Equal(ct, token);
            requested.Add(name);
            if (name == "late")
            {
                fleet.Remove(name);
            }

            if (name == "replaced")
            {
                Publish(live, name, TunnelDuties.None);
            }

            var guarded = name == "owner";
            var luid = name == "independent" ? 77UL : name == "empty" ? 0UL : 43UL;
            var peer = new RuntimeSnapshotPipe.VpnPeer("", null, null, [], [], 0, guarded, Split: true)
            {
                StandbyAdapterLuid = luid
            };
            var result = name == "unconfirmed" ? null : peer;
            return Task.FromResult(result);
        }
    }

    [Fact]
    public async Task CancellationDiscardsLateAdapterReports()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(["main", "independent"]);
        fleet.Add("main");
        fleet.Add("independent");
        Publish(live, "main", TunnelDuties.Sole);
        Publish(live, "independent", TunnelDuties.None);
        using var cancel = new CancellationTokenSource();
        var pending = FleetHandoff.ReadAdaptersAsync(fleet, [], ReadAsync, cancel.Token);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);

        Task<RuntimeSnapshotPipe.VpnPeer?> ReadAsync(string name, CancellationToken token)
        {
            cancel.Cancel();
            return Task.FromResult<RuntimeSnapshotPipe.VpnPeer?>(null);
        }
    }

    private static AgentControl Publish(
        FleetLive live,
        string name,
        TunnelDuties duties,
        bool connected = true)
    {
        var control = new AgentControl();
        control.SetTarget(name);
        control.SetRunning(true);
        control.SetConnected(connected);
        live.Publish(name, control, duties);
        return control;
    }
}
