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

    [Theory]
    [InlineData("awg", "xray")]
    [InlineData("xray", "awg")]
    public void PromotionKeepsThePreviousCarrierUntilTheNewServiceIsReady(
        string primary,
        string backup)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { primary, backup, "third" };
        fleet.SetOrder(order);
        fleet.Add(backup);
        fleet.Add("third");
        Publish(live, backup, TunnelDuties.Sole);
        Publish(live, "third", TunnelDuties.None);
        fleet.Add(primary);
        Publish(live, primary, TunnelDuties.None);
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        var retained = live.RetainCarrier(fleet.Carrier, fleet.Wanted);
        Assert.Equal(backup, retained);
        var staging = fleet.Staging(primary);
        Assert.True(staging);
        live.Drop(primary);
        Check(backup);
        var control = Publish(live, primary, TunnelDuties.Sole, connected: false);
        var early = FleetHostedService.CanTransfer(fleet, live, primary, true);
        Assert.False(early);
        Check(backup);
        control.SetConnected(true);
        var pending = FleetHostedService.CanTransfer(fleet, live, primary, false);
        Assert.False(pending);
        Check(backup);
        var ready = FleetHostedService.CanTransfer(fleet, live, primary, true);
        Assert.True(ready);
        live.ReleaseCarrier();
        Check(primary);
        live.Drop(backup);
        Check(primary);

        void Check(string name)
        {
            var snapshot = fleet.Describe(order);
            var view = FleetStatusBroker.DescribeCarrier(snapshot, live);
            Assert.Equal(name, view.Carrier);
            var owner = Assert.Single(view.Servers, member => member.HoldsResolver);
            var route = Assert.Single(view.Servers, member => member.CarriesDefault);
            Assert.Equal(name, owner.Name);
            Assert.Equal(name, route.Name);
        }
    }

    [Theory]
    [InlineData("awg", "xray")]
    [InlineData("xray", "awg")]
    public void RecoveryStagesThePrimaryWhileTheLastRouteOwnerIsHeld(
        string primary,
        string firstReserve)
    {
        var last = "last";
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { primary, firstReserve, last };
        fleet.SetOrder(order);
        foreach (var name in order)
        {
            fleet.Add(name);
        }

        var incoming = Publish(live, primary, TunnelDuties.None);
        var reserve = Publish(live, firstReserve, TunnelDuties.None);
        var owner = Publish(live, last, TunnelDuties.Sole);
        reserve.HoldTraffic();
        incoming.HoldTraffic();
        Refresh();
        Assert.Equal(last, fleet.Carrier);
        owner.HoldTraffic();
        Refresh();
        CheckOwner(string.Empty);

        incoming.SetConnected(true);
        Refresh();
        Assert.Equal(primary, fleet.Carrier);
        var retained = live.RetainCarrier(fleet.Carrier, fleet.Wanted);
        Assert.Equal(last, retained);
        var staging = fleet.Staging(primary);
        Assert.True(staging);
        live.Publish(primary, incoming, TunnelDuties.Sole, staging);
        CheckOwner(string.Empty);

        owner.SetConnected(true);
        Refresh();
        CheckOwner(last);
        var early = FleetHostedService.CanTransfer(fleet, live, primary, false);
        Assert.False(early);
        var ready = FleetHostedService.CanTransfer(fleet, live, primary, true);
        Assert.True(ready);
        live.ReleaseCarrier();
        CheckOwner(primary);

        void Refresh()
        {
            var fallen = live.Fallen();
            fleet.RefreshCarrier(fallen);
        }

        void CheckOwner(string expected)
        {
            var requested = fleet.Describe(order);
            var view = FleetStatusBroker.DescribeCarrier(requested, live);
            Assert.Equal(expected, view.Carrier);
            foreach (var server in view.Servers)
            {
                var active = server.Name == expected;
                Assert.Equal(active, server.CarriesDefault);
                Assert.Equal(active, server.HoldsResolver);
            }
        }
    }

    [Fact]
    public void CancellingRecoveryKeepsThePendingCandidateFromTakingOwnership()
    {
        var live = new FleetLive();
        var order = new[] { "main", "backup" };
        var owner = Publish(live, "backup", TunnelDuties.Sole);
        owner.HoldTraffic();
        var retained = live.RetainCarrier("main", order);
        Assert.Equal("backup", retained);
        var candidate = Publish(live, "main", TunnelDuties.None);
        live.Publish("main", candidate, TunnelDuties.Sole, staging: true);
        candidate.HoldTraffic();
        owner.SetConnected(true);
        var cancelled = live.RetainCarrier("backup", order);
        Assert.Null(cancelled);
        var staging = live.ShouldStage("backup", order);
        Assert.False(staging);
        candidate.SetConnected(true);
        var stale = live.RetainCarrier("backup", order);
        Assert.Null(stale);
        var current = live.Carrier("backup");
        Assert.Same(owner, current);
        var hidden = live.Carrier("main");
        Assert.Null(hidden);
    }

    [Fact]
    public void ProtectedHandoffClearsTheHeldRouteOwner()
    {
        var live = new FleetLive();
        var order = new[] { "main", "backup" };
        var owner = Publish(live, "backup", TunnelDuties.Sole);
        owner.HoldTraffic();
        var retained = live.RetainCarrier("main", order);
        Assert.Equal("backup", retained);
        live.SetHandoff(true);
        var retry = live.RetainCarrier("main", order);
        Assert.Null(retry);
        var staging = live.ShouldStage("main", order);
        Assert.False(staging);
        live.SetHandoff(false);
        var stale = live.ShouldStage("main", order);
        Assert.False(stale);
    }

    [Fact]
    public void PendingCarrierOutlivesTheIncumbentWithoutClaimingItsDuties()
    {
        var live = new FleetLive();
        var order = new[] { "main", "backup" };
        Publish(live, "backup", TunnelDuties.Sole);
        live.RetainCarrier("main", order);
        var candidate = new AgentControl();
        candidate.SetTarget("main");
        candidate.SetRunning(true);
        candidate.SetConnected(true);
        live.Publish("main", candidate, TunnelDuties.Sole, staging: true);
        live.Drop("backup");
        var retained = live.RetainCarrier("main", order);
        var pending = live.Pending("main");
        var visible = live.Carrier("main");
        var connected = live.ConnectedCarrier("main");
        Assert.Null(retained);
        Assert.True(pending);
        Assert.Null(visible);
        Assert.Same(candidate, connected);
        var limit = TimeSpan.FromSeconds(60);
        var waiting = live.PreparationExpired("main", 20, limit);
        var expired = live.PreparationExpired("main", 60020, limit);
        Assert.False(waiting);
        Assert.True(expired);
        live.ReleaseCarrier();
        var active = live.Carrier("main");
        var stillPending = live.Pending("main");
        Assert.Same(candidate, active);
        Assert.False(stillPending);
    }

    [Fact]
    public void HeldOrRemovedCarrierCannotBeReportedDuringPromotion()
    {
        var live = new FleetLive();
        var order = new[] { "main", "backup" };
        var backup = Publish(live, "backup", TunnelDuties.Sole);
        var retained = live.RetainCarrier("main", order);
        Assert.Equal("backup", retained);
        var remaining = new[] { "main" };
        var removed = live.Serving("main", remaining);
        Assert.Equal("main", removed);
        var removedStage = live.ShouldStage("main", remaining);
        Assert.False(removedStage);
        backup.HoldTraffic();
        var held = live.Serving("main", order);
        Assert.Equal("main", held);
        var heldStage = live.ShouldStage("main", order);
        Assert.True(heldStage);
        backup.SetConnected(false);
        var disconnectedStage = live.ShouldStage("main", order);
        Assert.False(disconnectedStage);
        live.Drop("backup");
        Publish(live, "backup", TunnelDuties.Sole);
        var replaced = live.Serving("main", order);
        Assert.Equal("main", replaced);
        var replacedStage = live.ShouldStage("main", order);
        Assert.False(replacedStage);
    }

    [Fact]
    public void PromotionRequiresRouteResolverGuardAndTheSameServiceProcess()
    {
        var ready = new RuntimeSnapshotPipe.VpnPeer("node", null, null, [], [], 0, true, RoutesReady: true)
        {
            ResolverReady = true,
        };
        var unprotected = ready with { Guarded = false };
        var noRoute = ready with { RoutesReady = false };
        var noResolver = ready with { ResolverReady = false };
        var confirmed = CarrierLaunch.Ready(ready, 101, 101, true);
        var changed = CarrierLaunch.Ready(ready, 101, 102, true);
        var missing = CarrierLaunch.Ready(null, 101, 101, true);
        var unsafeRoute = CarrierLaunch.Ready(unprotected, 101, 101, true);
        var routing = CarrierLaunch.Ready(noRoute, 101, 101, true);
        var dns = CarrierLaunch.Ready(noResolver, 101, 101, true);
        Assert.True(confirmed);
        Assert.False(changed);
        Assert.False(missing);
        Assert.False(unsafeRoute);
        Assert.False(routing);
        Assert.False(dns);
    }

    [Fact]
    public void StagedLaunchLeavesBothDefaultRoutesOnTheIncumbent()
    {
        var value = CarrierLaunch.Format(TunnelDuties.Sole, true);
        var duties = TunnelDuties.Parse(value);
        var staging = CarrierLaunch.Staging(value);
        Assert.Equal(TunnelDuties.Sole, duties);
        Assert.True(staging);
        var planned = new[] { "0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1", "10.0.0.1/32" };
        var initial = CarrierLaunch.Prepare(planned, staging, out var deferred);
        Assert.Equal(["10.0.0.1/32"], initial);
        Assert.Equal(["0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1"], deferred);
        var normal = CarrierLaunch.Prepare(planned, false, out var none);
        Assert.Same(planned, normal);
        Assert.Empty(none);
    }

    [Fact]
    public void FailedDnsConfirmationRestoresOnlyAnExistingResolver()
    {
        var original = new SavedDns(["192.0.2.1"], []);
        var entry = new DnsStateEntry("ethernet", null, original, false);
        var owner = new DnsRedirectState([entry], ["127.0.0.2"]);
        var fallback = new Dictionary<string, string[]> { ["ethernet"] = owner.RedirectTargets };
        var running = DnsConfigurator.TransferRollback(entry, fallback, [owner]);
        var gone = DnsConfigurator.TransferRollback(entry, fallback, []);
        Assert.Equal(["127.0.0.2"], running.Saved.V4);
        Assert.Equal(["::1"], running.Saved.V6);
        Assert.Same(entry, gone);
    }

    [Fact]
    public void PartialResolverTransferDoesNotReleaseTheIncumbent()
    {
        var adapters = new HashSet<string> { "ethernet", "vpn" };
        var accepted = DnsConfigurator.TransferComplete(adapters, ["ethernet"]);
        var partial = DnsConfigurator.TransferComplete(adapters, ["ethernet", "wifi"]);
        adapters.Clear();
        var empty = DnsConfigurator.TransferComplete(adapters, []);
        Assert.True(accepted);
        Assert.False(partial);
        Assert.False(empty);
    }

    [Fact]
    public void ResolverTransferInheritsOnlyTheMatchingAdaptersOriginalSettings()
    {
        var saved = new SavedDns(["192.0.2.1"], ["2001:db8::1"]);
        var entry = new DnsStateEntry("adapter", null, saved, false);
        var state = new DnsRedirectState([entry], ["127.0.0.1"]);
        var matched = DnsConfigurator.PreviousSettings("ADAPTER", [state], list => list[0] == "127.0.0.1");
        var changed = DnsConfigurator.PreviousSettings("ADAPTER", [state], _ => false);
        var other = DnsConfigurator.PreviousSettings("other", [state], _ => true);
        Assert.Same(saved, matched);
        Assert.Null(changed);
        Assert.Null(other);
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

    [Theory]
    [InlineData("xray", "awg")]
    [InlineData("awg", "xray")]
    public void ManualStopKeepsTheServingTunnelWhileTheBackupAcquiresItsDuties(
        string primary,
        string backup)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { primary, backup, "third" };
        fleet.SetOrder(order);
        foreach (var name in order)
        {
            fleet.Add(name);
        }

        var original = Publish(live, primary, TunnelDuties.Sole);
        Publish(live, backup, TunnelDuties.None);
        var third = Publish(live, "third", TunnelDuties.None);
        var removed = fleet.Disconnect(primary);
        Assert.True(removed);
        Assert.Equal(backup, fleet.Carrier);
        var saved = fleet.Snapshot();
        Assert.DoesNotContain(primary, saved.Desired);
        var standing = fleet.Standing(backup);
        Assert.Contains(primary, standing);
        Assert.Contains("third", standing);
        var staging = fleet.Staging(backup);
        Assert.True(staging);
        CheckOwner(primary);

        live.Drop(backup);
        CheckOwner(primary);
        var promoted = new AgentControl();
        promoted.SetTarget(backup);
        promoted.SetRunning(true);
        live.Publish(backup, promoted, TunnelDuties.Sole, staging: true);
        var beforeConnection = FleetHostedService.CanTransfer(fleet, live, backup, true);
        Assert.False(beforeConnection);
        CheckOwner(primary);

        promoted.SetConnected(true);
        var beforeResolver = FleetHostedService.CanTransfer(fleet, live, backup, false);
        Assert.False(beforeResolver);
        CheckOwner(primary);
        var before = live.Carrier(primary);
        Assert.Same(original, before);
        var ready = FleetHostedService.CanTransfer(fleet, live, backup, true);
        Assert.True(ready);
        live.ReleaseCarrier();
        CheckOwner(backup);
        live.Drop(primary);
        var after = fleet.Standing(backup);
        Assert.DoesNotContain(primary, after);
        var independent = live.Of("third");
        Assert.Same(third, independent);

        void CheckOwner(string expected)
        {
            var requested = fleet.Describe(order);
            var view = FleetStatusBroker.DescribeCarrier(requested, live);
            var route = Assert.Single(view.Servers, member => member.CarriesDefault);
            var resolver = Assert.Single(view.Servers, member => member.HoldsResolver);
            Assert.Equal(expected, view.Carrier);
            Assert.Equal(expected, route.Name);
            Assert.Equal(expected, resolver.Name);
        }
    }

    [Fact]
    public void ManualStopChoosesTheFirstAvailableReserve()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] { "main", "held", "ready", "neutral" };
        fleet.SetOrder(names);
        fleet.Place("neutral", TunnelRoles.Aside);
        foreach (var name in names)
        {
            fleet.Add(name);
        }

        Publish(live, "main", TunnelDuties.Sole);
        var held = Publish(live, "held", TunnelDuties.None);
        held.HoldTraffic();
        Publish(live, "ready", TunnelDuties.None);
        Publish(live, "neutral", TunnelDuties.None);
        fleet.Disconnect("main");
        Assert.Equal("ready", fleet.Carrier);
        var outgoing = live.Departing("ready");
        Assert.Equal("main", outgoing);
        var stale = live.Departing("held");
        Assert.Null(stale);
    }

    [Theory]
    [InlineData("server")]
    [InlineData("forget")]
    [InlineData("withdraw")]
    [InlineData("all")]
    [InlineData("repeat")]
    [InlineData("reconnect")]
    [InlineData("lost")]
    [InlineData("replaced")]
    public void DepartingTunnelCannotOutliveTheManualRequestOrItsConnection(string cause)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(["main", "backup"]);
        fleet.Add("main");
        fleet.Add("backup");
        var owner = Publish(live, "main", TunnelDuties.Sole);
        Publish(live, "backup", TunnelDuties.None);
        fleet.Disconnect("main");
        var started = live.Departing("backup");
        Assert.Equal("main", started);

        switch (cause)
        {
            case "server":
                fleet.ServerAskedDown("main");
                break;
            case "forget":
                fleet.Forget("main");
                break;
            case "withdraw":
                var guarded = new HashSet<string> { "main" };
                var remaining = new PersonalSlot("backup", 1, null);
                fleet.Withdraw(["main"], [remaining], guarded);
                break;
            case "all":
                fleet.TakeAllDown();
                break;
            case "repeat":
                fleet.Disconnect("main");
                break;
            case "reconnect":
                fleet.Add("main");
                break;
            case "lost":
                owner.HoldTraffic();
                break;
            case "replaced":
                Publish(live, "main", TunnelDuties.Sole);
                break;
        }

        var stale = live.Departing("backup");
        Assert.Null(stale);
    }

    [Fact]
    public void AStalledBackupCannotDelayManualStopIndefinitely()
    {
        var live = new FleetLive();
        var limit = TimeSpan.FromSeconds(30);
        Publish(live, "main", TunnelDuties.Sole);
        Publish(live, "backup", TunnelDuties.None);
        live.BeginDeparture("main", "backup", 100);
        live.ExpireDeparture(30099, limit);
        var active = live.Departing("backup");
        Assert.Equal("main", active);
        live.ExpireDeparture(30100, limit);
        var expired = live.Departing("backup");
        Assert.Null(expired);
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
