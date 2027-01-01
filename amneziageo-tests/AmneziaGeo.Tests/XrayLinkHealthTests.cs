using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed class XrayLinkHealthTests
{
    [Fact]
    public void RepeatedFailureTransfersBothDutiesUntilThePathRecovers()
    {
        var health = new XrayLinkHealth();
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "xray", "awg", "reserve" };
        fleet.SetOrder(order);
        foreach (var name in order)
        {
            fleet.Add(name);
            var member = new AgentControl();
            member.SetRunning(true);
            member.SetConnected(true);
            var duties = fleet.For(name);
            live.Publish(name, member, duties);
        }

        var primary = live.All().Single(entry => entry.Key == "xray").Value;
        Check(false, "xray");
        Check(true, "xray");
        Check(false, "xray");
        Check(false, "awg");
        Check(false, "awg");
        Check(true, "xray");

        void Check(bool available, string expected)
        {
            health.Observe(available);
            if (health.Stalled)
            {
                primary.HoldTraffic();
            }
            else
            {
                primary.SetConnected(true);
            }

            var fallen = live.Fallen();
            fleet.RefreshCarrier(fallen);
            Assert.Equal(expected, fleet.Carrier);
            Assert.Equal("xray", fleet.Primary);
            Assert.Equal(order, fleet.Order);
            Assert.True(primary.Connected);
            foreach (var name in order)
            {
                var duty = fleet.For(name);
                var carries = name == expected;
                Assert.Equal(carries, duty.CarriesDefault);
                Assert.Equal(carries, duty.HoldsResolver);
            }
        }
    }

    [Fact]
    public async Task MissingRouteIsNotAConfirmedOutage()
    {
        var health = new XrayLinkHealth();
        var ct = TestContext.Current.CancellationToken;
        var result = await XrayTunnelEngine.TryRoutesAsync(
            _ => (false, null),
            _ => throw new InvalidOperationException(),
            ct).ConfigureAwait(false);
        Assert.Null(result);
        health.Observe(false);
        health.Observe(result);
        Assert.False(health.Stalled);
        health.Observe(false);
        health.Observe(result);
        Assert.True(health.Stalled);
        health.Observe(true);
        Assert.False(health.Stalled);
    }

    [Fact]
    public async Task AStalledPathCanRecoverAfterItsProbeRoutesAreWithdrawn()
    {
        var health = new XrayLinkHealth();
        var ct = TestContext.Current.CancellationToken;
        var probeResult = default(bool?);
        var relayResult = true;
        var relayed = 0;

        await health.CheckAsync(Check, Relay, ct).ConfigureAwait(false);
        Assert.Equal(0, relayed);
        Assert.False(health.Stalled);

        probeResult = false;
        await health.CheckAsync(Check, Relay, ct).ConfigureAwait(false);
        await health.CheckAsync(Check, Relay, ct).ConfigureAwait(false);
        await health.CheckAsync(Check, Relay, ct).ConfigureAwait(false);
        Assert.Equal(0, relayed);
        Assert.True(health.Stalled);

        probeResult = null;
        relayResult = false;
        await health.CheckAsync(Check, Relay, ct).ConfigureAwait(false);
        Assert.True(health.Stalled);
        relayResult = true;
        await health.CheckAsync(Check, Relay, ct).ConfigureAwait(false);
        Assert.Equal(2, relayed);
        Assert.False(health.Stalled);

        Task<bool?> Check(CancellationToken _) => Task.FromResult(probeResult);

        Task<bool> Relay(CancellationToken token)
        {
            Assert.Equal(ct, token);
            relayed++;
            return Task.FromResult(relayResult);
        }
    }

    [Fact]
    public async Task StartupProtectionLearnsTheTransportBeforeConnection()
    {
        var ready = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        var updated = 0;
        var waiting = FleetHostedService.FollowTransportAsync(ready.Task, RefreshAsync, ct);
        var budget = TimeSpan.FromSeconds(3);
        await waiting.WaitAsync(budget, ct).ConfigureAwait(false);
        Assert.True(ready.Task.IsCompletedSuccessfully);
        Assert.Equal(1, updated);

        Task RefreshAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            updated++;
            ready.SetResult();
            return Task.CompletedTask;
        }
    }

    [Fact]
    public async Task SupersededConnectionCancelsAnOutstandingTransportRead()
    {
        var waiting = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var ct = TestContext.Current.CancellationToken;
        using var change = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var cancelled = false;
        var task = FleetHostedService.FollowTransportAsync(waiting.Task, RefreshAsync, change.Token);
        await change.CancelAsync().ConfigureAwait(false);
        var budget = TimeSpan.FromSeconds(3);
        await task.WaitAsync(budget, ct).ConfigureAwait(false);
        Assert.True(cancelled);

        async Task RefreshAsync(CancellationToken token)
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
            }
            finally
            {
                cancelled = token.IsCancellationRequested;
            }
        }
    }
}
#pragma warning restore xUnit1030
