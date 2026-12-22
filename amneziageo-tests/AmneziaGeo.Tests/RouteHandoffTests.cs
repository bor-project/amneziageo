using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class RouteHandoffTests
{
    [Theory]
    [InlineData(TcpState.SynSent, true, 2)]
    [InlineData(TcpState.Established, true, 2)]
    [InlineData(TcpState.TimeWait, true, 1)]
    [InlineData(TcpState.Established, false, 1)]
    public async Task WaitsOnlyForLiveConnectionsToMovedHost(
        TcpState state,
        bool matches,
        int expected)
    {
        var target = IPAddress.Parse("192.0.2.55");
        var address = matches ? target : IPAddress.Loopback;
        var row = new Connection(address, state);
        var calls = 0;
        await TunnelRunner.DrainAsync([target], Read, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(expected, calls);

        TcpConnectionInformation[] Read()
        {
            calls++;
            return calls == 1 ? [row] : [];
        }
    }

    [Fact]
    public async Task ShortTransferCompletesBeforeRouteWithdrawal()
    {
        var host = IPAddress.Loopback;
        using var listener = new TcpListener(host, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient();
        using var deadline = new CancellationTokenSource(5000);
        var ct = deadline.Token;
        await client.ConnectAsync(endpoint, ct).ConfigureAwait(false);
        using var server = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        var network = IPGlobalProperties.GetIPGlobalProperties();
        var drain = TunnelRunner.DrainAsync([host], Read, ct);
        Assert.False(drain.IsCompleted);

        var request = new byte[] { 42 };
        var reply = new byte[1];
        var output = server.GetStream();
        var input = client.GetStream();
        await output.WriteAsync(request, ct).ConfigureAwait(false);
        await input.ReadExactlyAsync(reply, ct).ConfigureAwait(false);
        Assert.Equal(request, reply);
        client.Close();
        server.Close();
        await drain.ConfigureAwait(false);
        var remaining = Read();
        Assert.DoesNotContain(remaining, row => row.State == TcpState.Established);

        TcpConnectionInformation[] Read()
        {
            var connections = network.GetActiveTcpConnections();
            return connections.Where(row => row.RemoteEndPoint.Equals(endpoint)).ToArray();
        }
    }

    [Fact]
    public async Task ACancelledChangeDoesNotResumeTheHandoff()
    {
        using var source = new CancellationTokenSource();
        var ct = source.Token;
        var host = IPAddress.Loopback;
        var socket = new Connection(host, TcpState.Established);
        var transfer = TunnelRunner.DrainAsync([host], () => [socket], ct);
        source.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => transfer).ConfigureAwait(false);
    }

    private sealed class Connection : TcpConnectionInformation
    {
        /// <summary>
        /// ctor
        /// </summary>
        public Connection(
            IPAddress address,
            TcpState state)
        {
            RemoteEndPoint = new IPEndPoint(address, 443);
            State = state;
        }

        public override IPEndPoint RemoteEndPoint { get; }
        public override IPEndPoint LocalEndPoint { get; } = new(IPAddress.Loopback, 12345);
        public override TcpState State { get; }
    }
}
