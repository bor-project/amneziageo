using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayResourcesTests
{
    [Fact]
    public void CpuUsesTheIntervalAndMachineCapacity()
    {
        var now = DateTimeOffset.UtcNow;
        var elapsed = TimeSpan.FromSeconds(1);
        var later = now + elapsed;
        var spent = TimeSpan.FromMilliseconds(500);
        var first = new GatewayResources.Reading(now, elapsed, 0, now, null);
        var cpu = elapsed + spent;
        var last = new GatewayResources.Reading(now, cpu, Stopwatch.Frequency, later, 4096);
        var sample = GatewayResources.Sample(17, first, last, 0, 4);

        Assert.Equal(12.5, sample.CpuPercent);
        Assert.Equal(1000, sample.IntervalMs);
        Assert.Equal(4096, sample.PrivateBytes);
        Assert.Equal(0, sample.UdpSockets);
        Assert.Equal(later, sample.SampledUtc);

        var idle = last with { Cpu = first.Cpu };
        var unavailable = GatewayResources.Sample(17, first, idle, null, 4);
        Assert.Equal(0, unavailable.CpuPercent);
        Assert.Null(unavailable.UdpSockets);
    }

    [Fact]
    public void RecycledPidDoesNotInheritTheOriginalProcessMeasurements()
    {
        var now = DateTimeOffset.UtcNow;
        var later = now.AddSeconds(1);
        var first = new GatewayResources.Reading(now, TimeSpan.Zero, 0, now, null);
        var last = new GatewayResources.Reading(later, TimeSpan.Zero, Stopwatch.Frequency, later, 4096);
        var sample = GatewayResources.Sample(17, first, last, 10, 4);
        Assert.Equal(17, sample.Pid);
        Assert.Null(sample.StartedUtc);
        Assert.Null(sample.PrivateBytes);
        Assert.Null(sample.UdpSockets);
        Assert.Null(sample.CpuPercent);
    }

    [WindowsFact("Windows UDP owner tables")]
    public Task MeasuresBoundSocketsAndDistinguishesUnavailablePids() => VerifySocketsAsync();

    private static async Task VerifySocketsAsync()
    {
        var ipv4 = new IPEndPoint(IPAddress.Loopback, 0);
        using var v4 = new UdpClient(ipv4);
        var ipv6 = new IPEndPoint(IPAddress.IPv6Loopback, 0);
        using var v6 = Socket.OSSupportsIPv6 ? new UdpClient(ipv6) : null;
        var expected = v6 is null ? 1 : 2;
        var own = Environment.ProcessId;
        var ids = new[] { own, own, int.MaxValue };
        var samples = await GatewayResources.CaptureAsync(ids, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(2, samples.Count);
        var current = samples[0];
        Assert.Equal(own, current.Pid);
        Assert.NotNull(current.StartedUtc);
        Assert.True(current.CpuPercent is >= 0 and <= 100);
        Assert.True(current.IntervalMs > 0);
        Assert.True(current.PrivateBytes > 0);
        Assert.True(current.UdpSockets >= expected);
        var missing = samples[1];
        Assert.Equal(int.MaxValue, missing.Pid);
        Assert.Null(missing.StartedUtc);
        Assert.Null(missing.CpuPercent);
        Assert.Null(missing.PrivateBytes);
        Assert.Null(missing.UdpSockets);
    }
}
