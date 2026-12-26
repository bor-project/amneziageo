using System.Net;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayDemandTests
{
    [Fact]
    public void StopsAfterSharingUnlessDnsStillNeedsRoutes()
    {
        var demand = new GatewayDemand();
        var idle = demand.Current(0, false, false);
        var active = demand.Current(5, true, false);
        var both = demand.Current(10, true, true);
        var dns = demand.Current(15, false, true);
        var stopped = demand.Current(20, false, false);
        Assert.Equal(GatewayUse.None, idle);
        Assert.Equal(GatewayUse.Sharing, active);
        Assert.Equal(GatewayUse.Sharing, both);
        Assert.Equal(GatewayUse.Substitution, dns);
        Assert.Equal(GatewayUse.None, stopped);
    }

    [Fact]
    public void KeepsTheAdapterDuringAHotspotRestartAndExpiresAnUnsuccessfulStart()
    {
        var demand = new GatewayDemand();
        demand.Prepare(0);
        var initial = demand.Current(0, false, false);
        var running = demand.Current(100, true, false);
        demand.Prepare(200);
        var restarting = demand.Current(GatewayDemand.StartupMs, false, false);
        var until = GatewayDemand.StartupMs + 200;
        var expired = demand.Current(until, false, false);
        var substituted = demand.Current(until, false, true);
        Assert.Equal(GatewayUse.Sharing, initial);
        Assert.Equal(GatewayUse.Sharing, running);
        Assert.Equal(GatewayUse.Sharing, restarting);
        Assert.Equal(GatewayUse.None, expired);
        Assert.Equal(GatewayUse.Substitution, substituted);
    }

    [Fact]
    public Task CoalescesWakeupsAndCancelsTheIdleWait() => CheckWakeupsAsync();

    private static async Task CheckWakeupsAsync()
    {
        var demand = new GatewayDemand();
        var budget = TimeSpan.FromSeconds(4);
        using var limit = new CancellationTokenSource(budget);
        for (var index = 0; index < 100; index++)
        {
            demand.Wake();
        }

        await demand.WaitAsync(60_000, limit.Token).ConfigureAwait(false);
        var waiting = demand.WaitAsync(60_000, limit.Token);
        Assert.False(waiting.IsCompleted);
        demand.Prepare(10);
        await waiting.ConfigureAwait(false);
        var idle = demand.WaitAsync(60_000, limit.Token);
        Assert.False(idle.IsCompleted);
        await limit.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle).ConfigureAwait(false);
    }

    [Fact]
    public void SubstitutionsAreScopedToTheCurrentTunnel()
    {
        var addresses = new SubstitutedAddresses();
        var demand = new GatewayDemand();
        var ignored = addresses.Add(IPAddress.Loopback);
        var initial = demand.Current(0, false, addresses.Any);
        Assert.False(ignored);
        Assert.Equal(GatewayUse.None, initial);
        var ip = IPAddress.Parse("192.0.2.17");
        var added = addresses.Add(ip);
        var duplicate = addresses.Add(ip);
        var current = demand.Current(5, false, addresses.Any);
        var next = new SubstitutedAddresses();
        var reconnected = demand.Current(10, false, next.Any);
        Assert.True(added);
        Assert.False(duplicate);
        Assert.Equal(GatewayUse.Substitution, current);
        Assert.Equal(GatewayUse.None, reconnected);
    }

    [WindowsFact("Gateway service pipe")]
    public Task PreparesTheGatewayOnlyWhenRequested() => CheckPipeAsync();

    private static async Task CheckPipeAsync()
    {
        var budget = TimeSpan.FromSeconds(8);
        using var stop = new CancellationTokenSource(budget);
        var id = Guid.NewGuid();
        var name = $"test-{id:N}";
        var logger = NullLogger.Instance;
        var demand = new GatewayDemand();
        var required = false;
        var server = RuntimeSnapshotPipe.ServeAsync(name, Handle, logger, stop.Token);
        try
        {
            var unsupported = await RuntimeSnapshotPipe.PrepareHotspotAsync(name, logger, stop.Token).ConfigureAwait(false);
            Assert.False(unsupported);
            required = true;
            var expected = await RuntimeSnapshotPipe.PrepareHotspotAsync(name, logger, stop.Token).ConfigureAwait(false);
            Assert.True(expected);
            var active = demand.Current(10, false, false);
            Assert.Equal(GatewayUse.Sharing, active);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await server.ConfigureAwait(false);
        }

        Task<string> Handle(string operation, CancellationToken ct)
        {
            Assert.Equal(RuntimeSnapshotPipe.OpPrepareHotspot, operation);
            if (required)
            {
                demand.Prepare(10);
            }

            var response = new RuntimeSnapshotPipe.HotspotPreparation(required);
            var json = System.Text.Json.JsonSerializer.Serialize(response);
            return Task.FromResult(json);
        }
    }
}
