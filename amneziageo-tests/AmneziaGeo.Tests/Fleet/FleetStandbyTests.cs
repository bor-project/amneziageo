using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetStandbyTests
{
    [Fact]
    public void RejectedStandbyCannotBeReelectedFromAStaleConnectedStatus()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "xray", "backup" };
        fleet.SetOrder(order);
        foreach (var name in order)
        {
            fleet.Add(name);
        }

        var main = Publish(live, "main", TunnelDuties.Sole);
        var rejected = Publish(live, "xray", TunnelDuties.None);
        Publish(live, "backup", TunnelDuties.None);
        main.HoldTraffic();
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen, 1_000);
        Assert.Equal("xray", fleet.Carrier);

        fleet.DeferStandby("xray", rejected, 1_000);
        fleet.RefreshCarrier(fallen, 2_000);
        Assert.Equal("backup", fleet.Carrier);
        Assert.True(rejected.CanCarry);

        fleet.RefreshCarrier(fallen, 26_001);
        Assert.Equal("xray", fleet.Carrier);
    }

    [Theory]
    [InlineData("awg", "xray", false)]
    [InlineData("xray", "awg", false)]
    [InlineData("awg", "xray", true)]
    [InlineData("xray", "awg", true)]
    public void ConnectedReserveKeepsItsSupervisorAndRoutes(
        string primary,
        string backup,
        bool skipFirst)
    {
        var order = new[] { primary, "first", backup, "other" };
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(order);
        foreach (var name in order)
        {
            fleet.Add(name);
        }

        var owner = Publish(live, primary, TunnelDuties.Sole);
        var first = Publish(live, "first", TunnelDuties.None);
        var next = Publish(live, backup, TunnelDuties.None);
        var other = Publish(live, "other", TunnelDuties.None);
        owner.HoldTraffic();
        if (skipFirst)
        {
            first.HoldTraffic();
        }

        var nameToPromote = skipFirst ? backup : "first";
        var incoming = skipFirst ? next : first;
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal(nameToPromote, fleet.Carrier);
        var retained = live.RetainCarrier(fleet.Carrier, fleet.Wanted);
        Assert.Equal(primary, retained);

        using var stop = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new FleetMember(nameToPromote, TunnelDuties.None, 7, incoming, stop, running.Task);
        var peer = Standby();
        var prepared = fleet.StageStandby(candidate, 42, 42, peer, CancellationToken.None);
        Assert.True(prepared);
        var pending = live.Pending(nameToPromote);
        var early = live.Carrier(nameToPromote);
        Assert.True(pending);
        Assert.Null(early);
        Assert.Equal(42u, candidate.PromotionPid);

        var plan = FleetHostedService.PlanChange(order, Running, fleet.For);
        Assert.Equal([primary], plan.Stop);
        Assert.Equal([primary], plan.Start);
        Assert.False(stop.IsCancellationRequested);
        Assert.Same(running.Task, candidate.Run);
        var standing = live.Of("other");
        Assert.Same(other, standing);
        var active = fleet.StageStandby(candidate, 42, 42, peer, CancellationToken.None);
        Assert.False(active);

        var promotion = incoming.Promotion;
        var signal = promotion.Signal;
        var waiting = promotion.Request(42);
        Assert.False(waiting);
        Assert.True(signal?.IsCompletedSuccessfully);
        var received = promotion.Receive(42);
        Assert.True(received);
        Assert.Null(promotion.Signal);
        promotion.Confirm(42);
        var confirmed = promotion.Request(42);
        Assert.True(confirmed);
        var ready = FleetHostedService.CanTransfer(fleet, live, nameToPromote, confirmed);
        Assert.True(ready);
        candidate.ConfirmPromotion();
        live.ReleaseCarrier();
        var current = live.Carrier(nameToPromote);
        Assert.Same(incoming, current);

        TunnelDuties Running(string name)
        {
            if (name == primary)
            {
                return TunnelDuties.Sole;
            }

            return name == nameToPromote ? candidate.Duties : TunnelDuties.None;
        }
    }

    [Fact]
    public void FailureDuringPromotionLeavesTheNextReserveRunning()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "first", "second" };
        fleet.SetOrder(order);
        foreach (var name in order)
        {
            fleet.Add(name);
        }

        var owner = Publish(live, "main", TunnelDuties.Sole);
        var first = Publish(live, "first", TunnelDuties.None);
        var second = Publish(live, "second", TunnelDuties.None);
        owner.HoldTraffic();
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        var retained = live.RetainCarrier(fleet.Carrier, fleet.Wanted);
        Assert.Equal("main", retained);

        using var stop = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new FleetMember("first", TunnelDuties.None, 1, first, stop, running.Task);
        var peer = Standby();
        var prepared = fleet.StageStandby(candidate, 42, 42, peer, CancellationToken.None);
        Assert.True(prepared);
        first.HoldTraffic();
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("second", fleet.Carrier);
        var obsolete = live.SupersededCandidate(fleet.Carrier, true);
        Assert.Equal("first", obsolete);
        var retainedOnAbort = live.HasRemainingOwner(["first"]);
        Assert.True(retainedOnAbort);
        live.Drop("first");
        var stillServing = live.RetainCarrier(fleet.Carrier, fleet.Wanted);
        Assert.Equal("main", stillServing);
        var reserve = new FleetMember("second", TunnelDuties.None, 2, second, stop, running.Task);
        var switched = fleet.StageStandby(reserve, 77, 77, peer, CancellationToken.None);
        Assert.True(switched);
        Assert.False(stop.IsCancellationRequested);
        var early = live.Carrier("second");
        Assert.Null(early);
    }

    [Fact]
    public void ReturningPrimaryWaitsForTheReplacementServiceToConfirm()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "xray" };
        fleet.SetOrder(order);
        fleet.Add("main");
        fleet.Add("xray");
        var owner = Publish(live, "main", TunnelDuties.Sole);
        var next = Publish(live, "xray", TunnelDuties.None);
        owner.LostService();
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("xray", fleet.Carrier);
        using var stop = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new FleetMember("xray", TunnelDuties.None, 1, next, stop, running.Task);
        var peer = Standby();
        var pending = fleet.StageStandby(candidate, 42, 42, peer, CancellationToken.None);
        Assert.True(pending);
        owner.SetConnected(true);
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("xray", fleet.Carrier);
        live.ReleaseCarrier();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("main", fleet.Carrier);
    }

    [Fact]
    public void PromotedReserveReturnsToStandbyAndCanTakeOverAgain()
    {
        const uint pid = 42;
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "xray" };
        fleet.SetOrder(order);
        fleet.Add("main");
        fleet.Add("xray");
        var main = Publish(live, "main", TunnelDuties.Sole);
        var reserve = Publish(live, "xray", TunnelDuties.None);
        using var stop = new CancellationTokenSource();
        var work = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var member = new FleetMember("xray", TunnelDuties.None, 1, reserve, stop, work.Task);
        var peer = Standby();

        main.LostService();
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("xray", fleet.Carrier);
        var staged = fleet.StageStandby(member, pid, pid, peer, CancellationToken.None);
        Assert.True(staged);
        var request = reserve.Promotion.Request(pid);
        Assert.False(request);
        var received = reserve.Promotion.Receive(pid);
        Assert.True(received);
        reserve.Promotion.Confirm(pid);
        member.ConfirmPromotion();
        live.ReleaseCarrier();

        main.SetConnected(true);
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("main", fleet.Carrier);
        var stale = live.DemoteCarrier(member, pid + 1);
        Assert.False(stale);
        var carrier = live.Carrier("xray");
        Assert.Same(reserve, carrier);
        var demoted = live.DemoteCarrier(member, pid);
        Assert.True(demoted);
        carrier = live.Carrier("xray");
        Assert.Null(carrier);
        var signal = reserve.Promotion.Signal;
        Assert.True(signal?.IsCompletedSuccessfully);
        var observed = reserve.Promotion.ReceiveDemotion(pid);
        Assert.True(observed);
        Assert.Equal(TunnelDuties.None, member.Duties);
        Assert.False(stop.IsCancellationRequested);
        Assert.Same(work.Task, member.Run);
        live.ReleaseCarrier();

        main.LostService();
        fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        staged = fleet.StageStandby(member, pid, pid, peer, CancellationToken.None);
        Assert.True(staged);
        request = reserve.Promotion.Request(pid);
        Assert.False(request);
        received = reserve.Promotion.Receive(pid);
        Assert.True(received);
        reserve.Promotion.Confirm(pid);
        var confirmed = reserve.Promotion.Request(pid);
        Assert.True(confirmed);
    }

    [Fact]
    public void LastRecoveringPathSurvivesAChangeOfCandidate()
    {
        var live = new FleetLive();
        var order = new[] { "main", "recovering" };
        var owner = Publish(live, "recovering", TunnelDuties.None);
        live.Publish("recovering", owner, TunnelDuties.Sole, true);
        owner.HoldTraffic();
        var incoming = Publish(live, "main", TunnelDuties.None);
        var obsolete = live.SupersededCandidate("main", true);
        Assert.Null(obsolete);
        var retained = live.RetainCarrier("main", order);
        Assert.Equal("recovering", retained);
        live.Publish("main", incoming, TunnelDuties.Sole, true);
        owner.SetConnected(true);
        var premature = live.Carrier("recovering");
        Assert.Null(premature);
        var limit = TimeSpan.FromSeconds(60);
        var first = live.PreparationExpired("main", 1, limit);
        var timeout = live.PreparationExpired("main", 60001, limit);
        Assert.False(first);
        Assert.True(timeout);
        var hasOwner = live.HasRemainingOwner(["main"]);
        Assert.True(hasOwner);
        live.Drop("main");
        var again = live.RetainCarrier("main", order);
        Assert.Equal("recovering", again);
        var cancelled = live.RetainCarrier("recovering", order);
        Assert.Null(cancelled);
        var pending = live.Pending("recovering");
        Assert.True(pending);
        var unverified = live.Carrier("recovering");
        Assert.Null(unverified);
    }

    [Fact]
    public void ServiceConfirmationCanRetryAfterTemporaryHold()
    {
        var promotion = new CarrierPromotion();
        var waiting = promotion.Request(17);
        var first = promotion.Receive(17);
        Assert.False(waiting);
        Assert.True(first);
        Assert.Null(promotion.Signal);
        var retry = promotion.Receive(17);
        Assert.True(retry);
        promotion.Confirm(17);
        var accepted = promotion.Request(17);
        var duplicate = promotion.Receive(17);
        Assert.True(accepted);
        Assert.False(duplicate);
    }

    [Fact]
    public void ReplacedProcessCannotConfirmThePreviousRequest()
    {
        var promotion = new CarrierPromotion();
        var sent = promotion.Request(21);
        var received = promotion.Receive(22);
        promotion.Confirm(22);
        var stale = promotion.Request(21);
        var other = promotion.Request(22);
        Assert.False(sent);
        Assert.False(received);
        Assert.False(stale);
        Assert.False(other);
    }

    [Fact]
    public void OnlyTheElectedRunningProcessMayTakeTheRole()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "backup" };
        fleet.SetOrder(order);
        fleet.Add("main");
        fleet.Add("backup");
        var owner = Publish(live, "main", TunnelDuties.Sole);
        var next = Publish(live, "backup", TunnelDuties.None);
        var peer = Standby();
        using var stop = new CancellationTokenSource();
        var running = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var candidate = new FleetMember("backup", TunnelDuties.None, 3, next, stop, running.Task);
        Check(peer);
        owner.HoldTraffic();
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("backup", fleet.Carrier);
        Check(null);
        var legacy = peer with { CanPromote = false };
        Check(legacy);
        var noRoute = peer with { RoutesReady = false };
        Check(noRoute);
        var stalled = peer with { Stalled = true };
        Check(stalled);
        var previouslyReady = stalled with { Guarded = true, ResolverReady = true };
        var ready = CarrierLaunch.Ready(previouslyReady, 42, 42, true);
        Assert.False(ready);
        Check(peer, 45);
        var cancelled = new CancellationToken(true);
        Check(peer, 42, cancelled);
        next.HoldTraffic();
        Check(peer);
        next.SetConnected(true);
        live.Drop("backup");
        Publish(live, "backup", TunnelDuties.None);
        Check(peer);

        void Check(
            RuntimeSnapshotPipe.VpnPeer? report,
            uint current = 42,
            CancellationToken change = default)
        {
            var accepted = fleet.StageStandby(candidate, 42, current, report, change);
            Assert.False(accepted);
            Assert.Equal(TunnelDuties.None, candidate.Duties);
            Assert.Equal(0u, candidate.PromotionPid);
        }
    }

    [Fact]
    public void PromotionAddsOnlyDefaultsAndRespectsTheProfile()
    {
        var none = TunnelDuties.None;
        var declared = new[] { "0.0.0.0/0", "::/0", "10.0.0.1/32" };
        var v4 = CarrierLaunch.StandbyRoutes(none, false, false, false, declared, true);
        var dual = CarrierLaunch.StandbyRoutes(none, false, false, false, declared, false);
        var split = CarrierLaunch.StandbyRoutes(none, true, false, false, declared, true);
        var list = CarrierLaunch.StandbyRoutes(none, false, true, false, declared, true);
        var server = CarrierLaunch.StandbyRoutes(none, false, false, true, declared, true);
        var partial = CarrierLaunch.StandbyRoutes(none, false, false, false, ["0.0.0.0/1"], true);
        var offered = new[] { "0.0.0.0/0", "10.9.0.0/24" };
        var restricted = CarrierLaunch.StandbyRoutes(none, false, false, false, offered, false);
        Assert.Equal(["0.0.0.0/1", "128.0.0.0/1"], restricted);
        Assert.Equal(["0.0.0.0/1", "128.0.0.0/1"], v4);
        Assert.Equal(["0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1"], dual);
        Assert.Empty(split);
        Assert.Empty(list);
        Assert.Empty(server);
        Assert.Empty(partial);
    }

    private static AgentControl Publish(
        FleetLive live,
        string name,
        TunnelDuties duties)
    {
        var control = new AgentControl();
        control.SetTarget(name);
        control.SetRunning(true);
        control.SetConnected(true);
        live.Publish(name, control, duties);
        return control;
    }

    private static RuntimeSnapshotPipe.VpnPeer Standby() =>
        new("", null, null, [], [], 0, false, Split: true, RoutesReady: true) { CanPromote = true };
}
