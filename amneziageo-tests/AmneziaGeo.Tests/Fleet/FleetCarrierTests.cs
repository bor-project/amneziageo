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
        var swap = new[] { "backup", "main" };
        Assert.Equal(swap, plan.Stop);
        Assert.Equal(swap, plan.Start);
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
    public async Task ReplacingAStalledCarrierFinishesBeforeTheOldPeerCanRetry()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "awg", "xray" };
        fleet.SetOrder(order);
        var controls = new Dictionary<string, AgentControl>();
        var duties = new Dictionary<string, TunnelDuties>();
        foreach (var name in order)
        {
            fleet.Add(name);
            Publish(name, true);
        }

        controls["main"].HoldTraffic();
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        var ordered = FleetHostedService.Ordered(fleet, order);
        var plan = FleetHostedService.PlanChange(ordered, Running, fleet.For);
        var swap = new[] { "awg", "main" };
        Assert.Equal(swap, plan.Stop);
        Assert.Equal(swap, plan.Start);
        foreach (var name in plan.Stop)
        {
            live.Drop(name);
        }

        live.SetHandoff(true);
        var token = TestContext.Current.CancellationToken;
        Publish("awg", false);
        var replacement = controls["awg"];
        var promotion = FleetHostedService.StartBudget(duties["awg"], true);
        var observedRetry = TimeSpan.FromSeconds(25);
        Assert.True(promotion > observedRetry);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var member = new FleetMember("awg", duties["awg"], 0, replacement, stop, Task.CompletedTask);
        var waiting = FleetHostedService.SettleAsync(member, live, true, token);
        replacement.SignalStatus();
        Assert.False(waiting.IsCompleted);
        replacement.SetConnected(true);
        replacement.SignalStatus();
#pragma warning disable xUnit1030
        await waiting.ConfigureAwait(false);
#pragma warning restore xUnit1030
        Publish("main", false);
        var demoted = new FleetMember("main", duties["main"], 0, controls["main"], stop, Task.CompletedTask);
        var background = FleetHostedService.SettleAsync(demoted, live, true, token);
        Assert.True(background.IsCompletedSuccessfully);
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("awg", fleet.Carrier);
        var released = FleetHostedService.CanReleaseHandoff(fleet, live, "awg", true);
        Assert.True(released);
        live.SetHandoff(false);
        var actual = live.Carrier("awg");
        Assert.Same(replacement, actual);
        var unchanged = FleetHostedService.PlanChange(ordered, Running, fleet.For);
        Assert.Empty(unchanged.Stop);
        Assert.Empty(unchanged.Start);

        replacement.HoldTraffic();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("xray", fleet.Carrier);
        controls["main"].SetConnected(true);
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("main", fleet.Carrier);

        TunnelDuties? Running(string name) => duties[name];

        void Publish(string name, bool connected)
        {
            var control = new AgentControl();
            control.SetTarget(name);
            control.SetRunning(true);
            control.SetConnected(connected);
            var duty = fleet.For(name);
            duties[name] = duty;
            controls[name] = control;
            live.Publish(name, control, duty);
        }
    }

    [Fact]
    public async Task FirstFailedAttemptLetsTheNextTunnelTakeOver()
    {
        var control = new AgentControl();
        control.SetRunning(true);
        var live = new FleetLive();
        var changed = live.ChangeToken;
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var member = new FleetMember("awg", TunnelDuties.Sole, 0, control, stop, Task.CompletedTask);
        var waiting = FleetHostedService.SettleAsync(member, live, true, token);
        Assert.False(waiting.IsCompleted);
        control.NextRetry();
        control.SignalStatus();
        var limit = TimeSpan.FromSeconds(2);
#pragma warning disable xUnit1030
        await waiting.WaitAsync(limit, token).ConfigureAwait(false);
#pragma warning restore xUnit1030
        Assert.False(control.CanCarry);
        Assert.True(changed.IsCancellationRequested);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task StopOrPriorityChangeInterruptsPromotion(bool stopAll)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] { "main", "awg", "xray" };
        fleet.SetOrder(names);
        foreach (var name in names)
        {
            fleet.Add(name);
        }

        live.SetHandoff(true);
        var control = new AgentControl();
        control.SetRunning(true);
        live.Publish("main", control, TunnelDuties.Sole);
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var starting = new FleetMember("main", TunnelDuties.Sole, 0, control, stop, Task.CompletedTask);
        var changed = live.ChangeToken;
        var requested = fleet.ChangeToken;
        var waiting = FleetHostedService.SettleAsync(starting, live, true, requested);
        Assert.False(waiting.IsCompleted);
        if (stopAll)
        {
            fleet.TakeAllDown();
        }
        else
        {
            fleet.Place("xray", 1);
        }

        var limit = TimeSpan.FromSeconds(2);
#pragma warning disable xUnit1030
        await waiting.WaitAsync(limit, token).ConfigureAwait(false);
#pragma warning restore xUnit1030
        Assert.True(requested.IsCancellationRequested);
        Assert.False(changed.IsCancellationRequested);
        control.SetConnected(true);
        var stale = FleetHostedService.CanReleaseHandoff(fleet, live, "main", true);
        Assert.False(stale);
        var expected = stopAll ? null : "xray";
        Assert.Equal(expected, fleet.Carrier);
        var released = FleetHostedService.CanReleaseHandoff(fleet, live, expected, false);
        Assert.Equal(stopAll, released);
    }

    [Fact]
    public void AllThreeUnavailableKeepTheGuardUntilRecovery()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "awg", "xray" };
        fleet.SetOrder(order);
        var peers = new Dictionary<string, AgentControl>();
        foreach (var name in order)
        {
            fleet.Add(name);
            var duty = fleet.For(name);
            var control = new AgentControl();
            control.SetRunning(true);
            control.SetConnected(true);
            control.HoldTraffic();
            live.Publish(name, control, duty);
            peers.Add(name, control);
        }

        live.SetHandoff(true);
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        var plan = fleet.Describe(order);
        var status = FleetStatusBroker.DescribeCarrier(plan, live);
        Assert.Empty(status.Carrier);
        var withoutPeer = FleetHostedService.CanReleaseHandoff(fleet, live, "main", true);
        Assert.False(withoutPeer);
        peers["xray"].SetConnected(true);
        fleet.RefreshCarrier(fallen);
        Assert.Equal("xray", fleet.Carrier);
        var staleDuty = FleetHostedService.CanReleaseHandoff(fleet, live, "xray", true);
        Assert.False(staleDuty);
        live.Publish("xray", peers["xray"], TunnelDuties.Sole);
        var unguarded = FleetHostedService.CanReleaseHandoff(fleet, live, "xray", false);
        Assert.False(unguarded);
        var ready = FleetHostedService.CanReleaseHandoff(fleet, live, "xray", true);
        Assert.True(ready);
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
