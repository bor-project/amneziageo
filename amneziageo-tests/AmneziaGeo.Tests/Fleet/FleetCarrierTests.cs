using AmneziaGeo.Dal;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetCarrierTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void RequestedTunnelsFollowPriorityDuringFailureAndRecovery(bool failedAtStartup)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "third", "second", "aside" };
        fleet.SetOrder(order);
        fleet.Place("aside", TunnelRoles.Aside);
        var now = Environment.TickCount64;
        var main = Request("main", !failedAtStartup);
        var second = Request("second", true);
        var third = Request("third", true);
        Request("aside", true);
        if (!failedAtStartup)
        {
            Check("main");
            main.SetConnected(false);
            Check("main");
            now += 60_000;
        }
        else
        {
            main.FailConnect(default, null);
        }

        Check("third");
        third.SetConnected(false);
        third.FailConnect(default, null);
        Check("second");
        second.SetConnected(false);
        second.FailConnect(default, null);
        Check("second");
        third.SetRunning(true);
        third.SetConnected(true);
        Check("third");
        main.SetRunning(true);
        main.SetConnected(true);
        Check("main");
        Assert.Equal(order, fleet.Order);
        Assert.Equal("main", fleet.Primary);

        fleet.Remove("main");
        Check("third");
        fleet.TakeAllDown();
        Assert.Empty(fleet.Wanted);
        Assert.Null(fleet.Carrier);

        AgentControl Request(string name, bool connected)
        {
            var control = new AgentControl();
            control.SetTarget(name);
            control.SetRunning(true);
            control.SetConnected(connected);
            fleet.Add(name);
            var duties = fleet.For(name);
            live.Publish(name, control, duties);
            return control;
        }

        void Check(string expected)
        {
            var fallen = live.Fallen(now);
            fleet.RefreshCarrier(fallen);
            Assert.Equal(expected, fleet.Carrier);
            foreach (var name in order)
            {
                var duty = fleet.For(name);
                Assert.Equal(name == expected, duty.CarriesDefault);
                Assert.Equal(name == expected, duty.HoldsResolver);
            }
        }
    }

    [Fact]
    public void AStalledTunnelKeepsItsGuardWithoutCarryingTheDefault()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "backup" };
        fleet.SetOrder(order);
        fleet.Add("main");
        fleet.Add("backup");
        var first = new AgentControl();
        first.SetRunning(true);
        first.SetConnected(true);
        var backup = new AgentControl();
        backup.SetRunning(true);
        backup.SetConnected(true);
        live.Publish("main", first, TunnelDuties.Sole);
        live.Publish("backup", backup, TunnelDuties.None);
        first.HoldTraffic();
        Assert.True(first.Connected);
        Assert.False(first.CanCarry);
        var carrier = live.Carrier("main");
        Assert.Null(carrier);
        var fallen = live.Fallen();
        Assert.DoesNotContain("main", fallen);
        fleet.RefreshCarrier(fallen);
        Assert.Equal("backup", fleet.Carrier);
        var plan = fleet.Describe(order);
        var pending = FleetStatusBroker.DescribeCarrier(plan, live);
        Assert.Empty(pending.Carrier);
        first.SetConnected(true);
        fleet.RefreshCarrier(fallen);
        Assert.Equal("main", fleet.Carrier);
        Assert.True(first.CanCarry);
    }

    [Fact]
    public void HandoffNeedsTheNewGuardedCarrierOrAnExplicitStop()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "backup", "aside" };
        fleet.SetOrder(order);
        fleet.Place("aside", TunnelRoles.Aside);
        fleet.Add("main");
        fleet.Add("backup");
        fleet.Add("aside");
        var first = new AgentControl();
        first.SetRunning(true);
        first.FailConnect(default, null);
        var backup = new AgentControl();
        backup.SetRunning(true);
        backup.SetConnected(true);
        var aside = new AgentControl();
        aside.SetRunning(true);
        aside.SetConnected(true);
        live.Publish("main", first, TunnelDuties.Sole);
        live.Publish("backup", backup, TunnelDuties.None);
        live.Publish("aside", aside, TunnelDuties.None);
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        var ordered = FleetHostedService.Ordered(fleet, order);
        var plan = FleetHostedService.PlanChange(ordered, Running, fleet.For);
        Assert.Equal(["main", "backup"], plan.Stop);
        Assert.Equal(["backup", "main"], plan.Start);
        Check("backup", true, false);
        live.Publish("backup", backup, TunnelDuties.Sole);
        live.SetHandoff(true);
        Check("main", true, false);
        Check("aside", true, false);
        Check("backup", false, false);
        Check("backup", true, true);
        backup.SetConnected(false);
        backup.FailConnect(default, null);
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Check("backup", true, false);
        Check(null, true, false);
        fleet.TakeAllDown();
        Check(null, false, true);

        TunnelDuties Running(string name) => name == "main" ? TunnelDuties.Sole : TunnelDuties.None;

        void Check(string? name, bool guarded, bool expected)
        {
            var allowed = FleetHostedService.CanReleaseHandoff(fleet, live, name, guarded);
            Assert.Equal(expected, allowed);
        }
    }

    [Fact]
    public void ReturningPrimaryStartsAfterPreviousResolverStops()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] { "main", "backup", "extra" };
        fleet.SetOrder(names);
        fleet.Add("backup");
        fleet.Add("extra");
        var previous = fleet.For("backup");
        var unchanged = fleet.For("extra");
        fleet.Add("main");
        var plan = FleetHostedService.PlanChange(names, Running, fleet.For);
        var expectedStop = new[] { "backup" };
        var expectedStart = new[] { "main", "backup" };
        Assert.Equal(expectedStop, plan.Stop);
        Assert.Equal(expectedStart, plan.Start);

        TunnelDuties? Running(string name) => name switch
        {
            "backup" => previous,
            "extra" => unchanged,
            _ => null,
        };
    }

    [Fact]
    public void HandoffWaitsForTheReplacementWithResolverAndDefaultRoute()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] {"main", "backup" };
        fleet.SetOrder(names);
        fleet.Add("main");
        fleet.Add("backup");
        Publish("main", TunnelDuties.Sole, true);
        Publish("backup", TunnelDuties.None, true);
        Check("main");

        fleet.Remove("main");
        live.Drop("main");
        Check(string.Empty);
        var replacement = Publish("backup", TunnelDuties.Sole, false);
        Check(string.Empty);
        live.SetHandoff(true);
        replacement.SetConnected(true);
        Check(string.Empty);
        var ready = live.ConnectedCarrier("backup");
        Assert.Same(replacement, ready);
        live.SetHandoff(false);
        Check("backup");
        replacement.SetRunning(false);
        Check(string.Empty);

        AgentControl Publish(string name, TunnelDuties duties, bool connected)
        {
            var control = new AgentControl();
            control.SetTarget(name);
            control.SetRunning(true);
            control.SetConnected(connected);
            live.Publish(name, control, duties);
            return control;
        }

        void Check(string expected)
        {
            var planned = fleet.Describe(names);
            var active = FleetStatusBroker.DescribeCarrier(planned, live);
            Assert.Equal(expected, active.Carrier);
            foreach (var server in active.Servers)
            {
                var carries = server.Name == expected;
                Assert.Equal(carries, server.CarriesDefault);
                Assert.Equal(carries, server.HoldsResolver);
            }
        }
    }

    [Fact]
    public async Task ReaddressKeepsTheAdapterOfARetryingPeerUntilItLeaves()
    {
        var folder = Path.GetTempPath();
        var id = Guid.NewGuid();
        var filename = $"fleet-peers-{id:N}.db";
        var path = Path.Combine(folder, filename);
        var store = new SqliteStateStore(path);
        var ct = TestContext.Current.CancellationToken;
        var adapterKey = TunnelPaths.AdapterPeersKey("main");
        var rulesKey = TunnelPaths.PeersKey("main");
        var all = new[] {"main", "backup" };
        var ready = new[] {"main" };
        try
        {
#pragma warning disable xUnit1030
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await FleetHostedService.PublishPeersAsync(store, all, true, ct).ConfigureAwait(false);
            await FleetHostedService.PublishPeersAsync(store, ready, false, ct).ConfigureAwait(false);
            var peers = await store.GetSettingAsync(adapterKey, ct).ConfigureAwait(false);
            var recipients = await store.GetSettingAsync(rulesKey, ct).ConfigureAwait(false);
            Assert.Equal("backup", peers);
            Assert.Equal(string.Empty, recipients);
            await FleetHostedService.PublishPeersAsync(store, ready, true, ct).ConfigureAwait(false);
            var removed = await store.GetSettingAsync(adapterKey, ct).ConfigureAwait(false);
#pragma warning restore xUnit1030
            Assert.Equal(string.Empty, removed);
        }
        finally
        {
            store.ClearPool();
            var wal = path + "-wal";
            var shm = path + "-shm";
            File.Delete(path);
            File.Delete(wal);
            File.Delete(shm);
        }
    }
}
