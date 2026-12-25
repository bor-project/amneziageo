using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayDatagramGuardTests
{
    [Fact]
    public void BurstLimitIsScopedToClientAndDestinationAndRecoversAfterAnswer()
    {
        const uint source = 0xc0a88902;
        var target = new GatewayAdapter.Endpoint(0xc6120001, 53);
        var other = target with { Port = 443 };
        var guard = new GatewayDatagramGuard(NullLogger.Instance);
        for (var i = 0; i < 128; i++)
        {
            Assert.True(guard.TryAdmit(source, target, 20_000 + i));
        }

        Assert.False(guard.TryAdmit(source, target, 20_128));
        Assert.True(guard.TryAdmit(source, other, 20_128));
        Assert.True(guard.TryAdmit(source + 1, target, 20_128));
        guard.Release(source, target);

        Assert.True(guard.TryAdmit(source, target, 20_129));
        Assert.Equal((0L, 1L), guard.Counters);
    }

    [Fact]
    public void SlowLimitRejectsSustainedUnansweredFlows()
    {
        const uint source = 0xc0a88902;
        var target = new GatewayAdapter.Endpoint(0xc6120001, 443);
        var guard = new GatewayDatagramGuard(NullLogger.Instance);
        for (var i = 0; i < 512; i++)
        {
            Assert.True(guard.TryAdmit(source, target, 20_000 + i * 50));
        }

        Assert.False(guard.TryAdmit(source, target, 45_600));
        Assert.True(guard.TryAdmit(source, target, 60_000));
        Assert.Equal((0L, 1L), guard.Counters);
    }

    [Fact]
    public void OnlyTheSharingHopIncrementsTheHopCounter()
    {
        var guard = new GatewayDatagramGuard(NullLogger.Instance);
        Assert.False(guard.DropHop(0xac1f4801));
        Assert.True(guard.DropHop(0xac1f4802));
        Assert.Equal((1L, 0L), guard.Counters);
    }
}
