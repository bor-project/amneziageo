using System.Text.Json;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetServiceRecoveryTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void LostServiceImmediatelyVacatesRoutesAndResolver(bool withBackup)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "main", "backup", "third" };
        fleet.SetOrder(order);
        var main = Add("main", TunnelDuties.Sole);
        if (withBackup)
        {
            Add("third", TunnelDuties.None);
            Add("backup", TunnelDuties.None);
        }

        var now = Environment.TickCount64;
        var standing = live.Fallen(now);
        Assert.Empty(standing);
        var wake = main.StatusToken;
        main.LostService();
        Assert.True(wake.IsCancellationRequested);
        Assert.True(main.Running);
        Assert.False(main.Connected);
        Assert.False(main.CanCarry);
        Assert.False(main.ConnectFailed);
        var lost = live.Fallen(now);
        Assert.Contains("main", lost);
        fleet.RefreshCarrier(lost);
        var requested = fleet.Describe(order);
        var actual = FleetStatusBroker.DescribeCarrier(requested, live);
        Assert.Empty(actual.Carrier);
        Assert.DoesNotContain(actual.Servers, member => member.HoldsResolver || member.CarriesDefault);
        var next = withBackup ? "backup" : "main";
        Assert.Equal(next, fleet.Carrier);
        var duties = fleet.For(next);
        Assert.True(duties.CarriesDefault);
        Assert.True(duties.HoldsResolver);

        main.SetConnected(false);
        var retrying = live.Fallen(now);
        Assert.Contains("main", retrying);
        main.SetConnected(true);
        var restored = live.Fallen(now);
        Assert.Empty(restored);
        fleet.RefreshCarrier(restored);
        Assert.False(main.ServiceLost);
        Assert.Equal("main", fleet.Carrier);
        Assert.Equal(order, fleet.Order);

        AgentControl Add(string name, TunnelDuties duties)
        {
            var control = new AgentControl();
            control.SetTarget(name);
            control.SetRunning(true);
            control.SetConnected(true, name);
            fleet.Add(name);
            live.Publish(name, control, duties);
            return control;
        }
    }

    [Fact]
    public void RejectedRecoveryPreservesProtectionUntilExplicitDisconnect()
    {
        var control = new AgentControl();
        control.SetTarget("main");
        control.SetRunning(true);
        control.SetConnected(true, "main");
        control.LostService();
        control.FailHeld(ConnectFailureReason.TransportRejected, "proxy-catalog-invalid");
        Assert.True(control.Running);
        Assert.True(control.ConnectFailed);
        Assert.False(control.CanCarry);
        Assert.Equal(ConnectFailureReason.TransportRejected, control.ConnectFailReason);
        var retry = control.KeepRunning();
        Assert.False(retry);
        control.SetRunning(false);
        Assert.False(control.ConnectFailed);
        Assert.False(control.Running);
        Assert.False(control.ServiceLost);
    }

    [Theory]
    [InlineData(1, 0, true)]
    [InlineData(3, 10, true)]
    [InlineData(4, 10, false)]
    [InlineData(4, 11, true)]
    public void ServiceWatchDistinguishesStopsAndReplacements(
        int state,
        int pid,
        bool lost)
    {
        var current = (ServiceStatusWatch.State)state;
        var process = (uint)pid;
        var snapshot = new ServiceStatusWatch.Snapshot(current, process, 0, 0);
        var ended = ConfigRunner.ServiceEnded(snapshot, 10);
        Assert.Equal(lost, ended);
    }

    [Fact]
    public void UnreadableStateAloneDoesNotRestartAHealthyService()
    {
        var ended = ConfigRunner.ServiceEnded(null, 10);
        Assert.False(ended);
    }

    [Theory]
    [InlineData(true, true, true, false, 12, true)]
    [InlineData(true, true, false, false, 12, false)]
    [InlineData(true, true, true, false, 13, false)]
    [InlineData(true, true, true, false, 0, false)]
    [InlineData(true, false, false, false, 12, false)]
    [InlineData(true, false, false, true, 12, true)]
    [InlineData(false, false, false, true, 12, false)]
    [InlineData(true, true, false, true, 12, false)]
    public void ProtectionMustBelongToTheActiveService(
        bool guarded,
        bool routes,
        bool confirmed,
        bool staging,
        int pid,
        bool accepted)
    {
        var peer = new RuntimeSnapshotPipe.VpnPeer("", null, null, [], [], 0, guarded, false, routes)
        {
            ServiceProtected = confirmed,
        };
        var current = (uint)pid;
        var ok = ConfigRunner.ProtectedCarrier(peer, 12, current, staging);
        Assert.Equal(accepted, ok);
    }

    [Fact]
    public async Task OnlyTheRequestedServiceCanConfirmTheGuard()
    {
        var id = Guid.NewGuid();
        var name = $"service-test-{id:N}";
        var log = NullLogger.Instance;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        var peer = new RuntimeSnapshotPipe.VpnPeer("", null, null, [], [], 0, true, false, true)
        {
            ServiceProtected = true,
            ResolverReady = true,
        };
        var payload = JsonSerializer.Serialize(peer);
        var reply = Task.FromResult(payload);
        var empty = Task.FromResult("null");
        var token = stop.Token;
        var server = RuntimeSnapshotPipe.ServeAsync(name, (op, _) =>
            op == RuntimeSnapshotPipe.OpProtectCarrier ? reply : empty, log, token);
        try
        {
            var pid = (uint)Environment.ProcessId;
            var wrong = pid + 1;
            var stale = await RuntimeSnapshotPipe.ProtectCarrierAsync(name, wrong, log, token).ConfigureAwait(false);
            Assert.Null(stale);
            var active = await RuntimeSnapshotPipe.ProtectCarrierAsync(name, pid, log, token).ConfigureAwait(false);
            var valid = ConfigRunner.ProtectedCarrier(active, pid, pid, false);
            Assert.True(valid);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await server.ConfigureAwait(false);
        }
    }
}
