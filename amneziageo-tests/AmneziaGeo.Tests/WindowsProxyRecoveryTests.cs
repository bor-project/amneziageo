using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class WindowsProxyRecoveryTests
{
    private static readonly ProxyReference First = new("local", "first");
    private static readonly ProxyReference Second = new("local", "second");
    private static readonly ProxyReference Third = new("local", "third");

    [Fact]
    public async Task HeldCarrierTriesTheConfiguredReservesAfterItsRecoveryBudget()
    {
        var plan = new[] { First, Third, Second };
        var proxy = new ProxyRecovery();
        proxy.Connected(First);
        var recovery = new LinkRecovery([RecoveryStep.Rebind, RecoveryStep.Resolve, RecoveryStep.Restart])
        {
            Held = true,
        };
        var sample = new LinkSample(true, false, 100, false, 0);
        const int budget = LinkRecovery.CarrierDeadSeconds;
        for (var elapsed = 0; elapsed < budget; elapsed += 5)
        {
            var now = 1000L + elapsed * 1000L;
            var early = recovery.Sample(sample, now, rebindOnSilence: false, deadSeconds: budget);
            Assert.Null(early);
        }

        const long deadline = 1000L + budget * 1000L;
        var step = recovery.Sample(sample, deadline, rebindOnSilence: false, deadSeconds: budget);
        Assert.Equal(RecoveryStep.Rebind, step);
        var canSwitch = proxy.HasReserve(plan);
        Assert.True(canSwitch);
        proxy.Redial(canSwitch);
        var order = proxy.Order(plan);
        var tried = new List<ProxyReference>();
        var ct = TestContext.Current.CancellationToken;
        var outcome = await ProxyFailover.RunAsync(order, Attempt, (_, _) => { }, ct).ConfigureAwait(false);
        Assert.True(outcome.Up);
        Assert.Equal([Third, Second], tried);
        Assert.Equal([First, Third, Second], plan);

        Task<DialOutcome> Attempt(ProxyReference candidate, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            tried.Add(candidate);
            var result = candidate == Second ? DialOutcome.Raised : DialOutcome.Failed(ConnectFailureReason.NoHandshake);
            return Task.FromResult(result);
        }
    }

    [Fact]
    public void OnlyTheFailedCarrierMovesBehindTheOtherEnabledCandidates()
    {
        var plan = new[] { First, Third, Second };
        var proxy = new ProxyRecovery();
        proxy.Connected(Third);
        var canSwitch = proxy.HasReserve(plan);
        proxy.Redial(canSwitch);
        var order = proxy.Order(plan);
        Assert.Equal([First, Second, Third], order);
        proxy.Connected(Second);
        var next = proxy.Order(plan);
        Assert.Same(plan, next);
        Assert.Equal(Second, proxy.Active);
        proxy.Redial(false);
        var fresh = proxy.Order(plan);
        Assert.Same(plan, fresh);
        Assert.Null(proxy.Active);
    }

    [Fact]
    public void DirectAndDisabledPlansNeverTriggerAProxySwitch()
    {
        var plan = new[] { First, Second };
        var proxy = new ProxyRecovery();
        var direct = proxy.HasReserve(plan);
        Assert.False(direct);
        proxy.Connected(First);
        var disabled = proxy.HasReserve(null);
        var empty = proxy.HasReserve([]);
        var single = proxy.HasReserve([First]);
        Assert.False(disabled);
        Assert.False(empty);
        Assert.False(single);
    }

    [Theory]
    [InlineData(true, true, true, true)]
    [InlineData(true, false, true, false)]
    [InlineData(false, false, true, true)]
    [InlineData(false, false, false, false)]
    public void AStandbyConfirmsItsRoutesAndTheCarrierMustConfirmItsGuard(
        bool carriesDefault,
        bool guarded,
        bool ready,
        bool expected)
    {
        var peer = new RuntimeSnapshotPipe.VpnPeer("", null, null, [], [], 0, guarded, true, ready);
        var accepted = ConfigRunner.ProtectionReady(peer, carriesDefault);
        Assert.Equal(expected, accepted);
    }
}
