using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetVpnNodeTests
{
    [Fact]
    public void SwitchingAnEndpointOnlyRestartsItsSupervisor()
    {
        var main = Connected("work");
        var backup = Connected("home");
        var mainRun = main.ChangeToken;
        var backupRun = backup.ChangeToken;
        var mainSwitch = main.VpnNodeSwitch;
        var backupSwitch = backup.VpnNodeSwitch;
        backup.ApplyVpnSelection(true);

        Assert.False(mainRun.IsCancellationRequested);
        Assert.True(main.Connected);
        Assert.False(backupRun.IsCancellationRequested);
        Assert.False(mainSwitch.IsCompleted);
        Assert.True(backupSwitch.IsCompletedSuccessfully);
        backup.ResetVpnNodeSwitch();
        Assert.False(backup.VpnNodeSwitch.IsCompleted);
        Assert.True(backup.Running);
        Assert.Equal("home", backup.RunningTarget);
    }

    [Fact]
    public void SelectingTheLiveNodeDoesNotRestartItsTunnel()
    {
        var member = Connected("home");
        var running = member.ChangeToken;
        var status = member.StatusToken;
        member.ApplyVpnSelection(false);

        Assert.True(status.IsCancellationRequested);
        Assert.False(running.IsCancellationRequested);
        Assert.False(member.VpnNodeSwitch.IsCompleted);
        Assert.True(member.Connected);
    }

    [Fact]
    public void SelectingDuringRetryInterruptsOnlyThatAttempt()
    {
        var main = Connected("home");
        var backup = Connected("work");
        main.SetConnected(false);
        var retry = main.ChangeToken;
        var other = backup.ChangeToken;
        main.ApplyVpnSelection(true);

        Assert.True(retry.IsCancellationRequested);
        Assert.False(other.IsCancellationRequested);
        Assert.True(backup.CanCarry);
        Assert.False(main.VpnNodeSwitch.IsCompleted);
        Assert.True(main.Running);
    }

    [Fact]
    public async Task LateCatalogUpdatesOnlyItsFleetMemberWithoutChangingTheCarrier()
    {
        var ct = TestContext.Current.CancellationToken;
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "home", "work" };
        fleet.SetOrder(order);
        fleet.Add("home");
        fleet.Add("work");
        var main = Connected("home");
        var backup = Connected("work");
        backup.SetConnected(true, "work");
        live.Publish("home", main, TunnelDuties.Sole);
        live.Publish("work", backup, TunnelDuties.None);
        var carrier = fleet.Carrier;
        var mainStatus = main.StatusToken;
        var backupStatus = backup.StatusToken;
        var node = new VpnPriorityEntry("original", "work.example", 443);
        var accepted = Task.FromResult<VpnPriorityEntry?>(node);
        await backup.ConfirmOriginalAsync("work", _ => accepted, ct).ConfigureAwait(false);

        var reported = backup.ActiveVpnNodeFor("work");
        Assert.Equal(node, reported);
        Assert.True(backupStatus.IsCancellationRequested);
        Assert.False(mainStatus.IsCancellationRequested);
        Assert.Equal(carrier, fleet.Carrier);
        Assert.Equal(order, fleet.Order);
        Assert.True(main.CanCarry);
        Assert.True(backup.CanCarry);
    }

    [Fact]
    public void SelectingANodeDoesNotPreventCarrierFailoverByPriority()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "home", "work" };
        fleet.SetOrder(order);
        fleet.Add("home");
        fleet.Add("work");
        var main = Connected("home");
        var backup = Connected("work");
        live.Publish("home", main, TunnelDuties.Sole);
        live.Publish("work", backup, TunnelDuties.None);
        main.ApplyVpnSelection(false);
        main.HoldTraffic();
        var held = live.Fallen();
        fleet.RefreshCarrier(held);
        Assert.Equal("work", fleet.Carrier);
        var promoted = fleet.For("work");
        Assert.True(promoted.CarriesDefault);
        Assert.True(promoted.HoldsResolver);
        Assert.True(backup.CanCarry);
        Assert.Equal(order, fleet.Order);
    }

    private static AgentControl Connected(string name)
    {
        var control = new AgentControl();
        control.SetTarget(name);
        control.SetRunning(true);
        var active = new VpnPriorityEntry("original", "home.example", 51820);
        control.SetConnected(true, name, active);
        return control;
    }
}
