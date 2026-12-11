using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ConnectionReachabilityTests
{
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task AnyReplyFromAnAOrAaaaRecordIsEnough(bool ipv4Answers, bool ipv6Answers)
    {
        var probed = new List<IPAddress>();
        var reachable = await ConnectionReachability.IsReachableAsync(
            "vpn.example", (_, _) => Task.FromResult(new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }),
            (address, _) =>
            {
                probed.Add(address);
                return Task.FromResult(address.AddressFamily == AddressFamily.InterNetwork ? ipv4Answers : ipv6Answers);
            },
            CancellationToken.None).ConfigureAwait(true);

        Assert.Equal(ipv4Answers || ipv6Answers, reachable);
        Assert.Equal(new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }, probed);
    }

    [Fact]
    public async Task SlowIpv4ProbeDoesNotDelayIpv6Reply()
    {
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reachable = await ConnectionReachability.IsReachableAsync(
            "vpn.example", (_, _) => Task.FromResult(new[] { IPAddress.Loopback, IPAddress.IPv6Loopback }),
            ProbeAsync, CancellationToken.None).ConfigureAwait(true);

        Assert.True(reachable);
        await cancelled.Task.WaitAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(true);

        async Task<bool> ProbeAsync(IPAddress address, CancellationToken ct)
        {
            if (address.AddressFamily == AddressFamily.InterNetworkV6)
            {
                return true;
            }

            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                return false;
            }
            finally
            {
                cancelled.SetResult();
            }
        }
    }

    [Theory]
    [InlineData("127.0.0.1", "127.0.0.1")]
    [InlineData("[::1]", "::1")]
    public async Task LiteralEndpointsDoNotUseDns(string host, string expected)
    {
        var reachable = await ConnectionReachability.IsReachableAsync(
            host, (_, _) => throw new InvalidOperationException("Unexpected DNS lookup."),
            (address, _) => Task.FromResult(address.Equals(IPAddress.Parse(expected))),
            CancellationToken.None).ConfigureAwait(true);

        Assert.True(reachable);
    }

    [Fact]
    public async Task ProxyReachabilityTracksItsTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var openPort = ((IPEndPoint)listener.LocalEndpoint).Port;
        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        closed.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var closedPort = ((IPEndPoint)closed.LocalEndPoint!).Port;

        Assert.True(await ConnectionReachability.IsReachableAsync("127.0.0.1", openPort, CancellationToken.None).ConfigureAwait(true));
        Assert.False(await ConnectionReachability.IsReachableAsync("127.0.0.1", closedPort, CancellationToken.None).ConfigureAwait(true));
    }

    [Fact]
    public async Task CancellingABlockedProbeDoesNotReportAnUnreachableServer()
    {
        using var cancelled = new CancellationTokenSource();
        var probe = ConnectionReachability.IsReachableAsync(
            "::1", (_, _) => throw new InvalidOperationException("Unexpected DNS lookup."),
            async (_, ct) =>
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                return false;
            },
            cancelled.Token);
        cancelled.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => probe).ConfigureAwait(true);
    }
}
