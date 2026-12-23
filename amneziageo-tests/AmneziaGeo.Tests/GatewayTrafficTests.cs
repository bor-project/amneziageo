using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayTrafficTests
{
    [Fact]
    public void ConcurrentFlowLifetimesKeepTotalsAndPeakAcrossSamples()
    {
        var traffic = new GatewayTraffic();
        Parallel.For(0, 256, _ =>
        {
            traffic.Opened();
            traffic.Sent(7, repeat: false);
            traffic.Sent(2, repeat: true);
            traffic.Received(3);
        });

        var active = traffic.Snapshot();
        Parallel.For(0, 256, _ => traffic.Released());
        var stopped = traffic.Snapshot();

        Assert.Equal(256, active.Current);
        Assert.Equal(0, active.Released);
        Assert.Equal(256, stopped.Created);
        Assert.Equal(256, stopped.Released);
        Assert.Equal(256, stopped.Peak);
        Assert.Equal(0, stopped.Current);
        Assert.Equal(512, stopped.SentPackets);
        Assert.Equal(2304, stopped.SentBytes);
        Assert.Equal(256, stopped.RepeatSends);
        Assert.Equal(256, stopped.ReceivedPackets);
        Assert.Equal(768, stopped.ReceivedBytes);
        Assert.Equal(0, stopped.Returns);
        Assert.Equal(0, stopped.SocketLimits);
    }

    [Fact]
    public void FailuresDoNotAllIndicateResourceExhaustionOrAccessDenial()
    {
        var traffic = new GatewayTraffic();
        traffic.OpenFailed(SocketError.NoBufferSpaceAvailable);
        traffic.OpenFailed(SocketError.TooManyOpenSockets);
        traffic.OpenFailed(SocketError.AccessDenied);
        traffic.SendFailed(denied: true);
        traffic.SendFailed(denied: false);
        var sample = traffic.Snapshot();

        Assert.Equal(3, sample.OpenFailures);
        Assert.Equal(2, sample.SocketLimits);
        Assert.Equal(2, sample.SendFailures);
        Assert.Equal(1, sample.AccessDenied);
        Assert.Equal(0, sample.SentPackets);
    }

    [WindowsFact("SIO_UDP_CONNRESET")]
    public Task RelayReportsDropsThenRecoversAndCountsOnlyPayloadBytes() => ExerciseRelayAsync();

    private static async Task ExerciseRelayAsync()
    {
        var logger = NullLogger.Instance;
        var guard = HotspotGateway.CreateGuard(logger);
        var names = new HotspotNames();
        var outbound = new DirectProxyOutbound();
        var fail = true;
        using var relay = new HotspotProxy(names, outbound, logger, guard: guard)
        {
            DatagramFactory = () =>
            {
                if (fail)
                {
                    fail = false;
                    var error = (int)SocketError.NoBufferSpaceAvailable;
                    throw new SocketException(error);
                }

                return HotspotProxy.BindDatagram();
            }
        };
        var started = relay.Start();
        Assert.True(started);

        using var timeout = new CancellationTokenSource(10000);
        var ct = timeout.Token;
        using var control = new TcpClient(AddressFamily.InterNetwork);
        var endpoint = await AssociateAsync(control, relay.Port, ct).ConfigureAwait(false);
        var local = new IPEndPoint(IPAddress.Loopback, 0);
        using var sender = new UdpClient(local);
        using var peer = new UdpClient(local);
        var malformed = new byte[] { 1 };
        var service = new byte[] { 0, 0, 0, 1, 172, 31, 72, 2, 0, 53, 1 };
        var unassigned = new byte[] { 0, 0, 0, 1, 198, 18, 1, 2, 0, 53, 1 };
        await sender.SendAsync(malformed, endpoint, ct).ConfigureAwait(false);
        await sender.SendAsync(service, endpoint, ct).ConfigureAwait(false);
        await sender.SendAsync(unassigned, endpoint, ct).ConfigureAwait(false);

        var destination = (IPEndPoint)peer.Client.LocalEndPoint!;
        var high = (byte)(destination.Port >> 8);
        var low = (byte)destination.Port;
        var packet = new byte[] { 0, 0, 0, 1, 127, 0, 0, 1, high, low, 1, 2, 3 };
        await sender.SendAsync(packet, endpoint, ct).ConfigureAwait(false);
        for (var index = 0; index < 2; index++)
        {
            await sender.SendAsync(packet, endpoint, ct).ConfigureAwait(false);
            var received = await peer.ReceiveAsync(ct).ConfigureAwait(false);
            await peer.SendAsync(received.Buffer, received.RemoteEndPoint, ct).ConfigureAwait(false);
            var answer = await sender.ReceiveAsync(ct).ConfigureAwait(false);
            Assert.Equal(packet, answer.Buffer);
        }

        control.Close();
        while (relay.UdpFlows != 0)
        {
            await Task.Delay(10, ct).ConfigureAwait(false);
        }

        var sample = relay.Traffic.Snapshot();
        Assert.Equal(1, sample.Malformed);
        Assert.Equal(1, sample.Unassigned);
        Assert.Equal(1, sample.OwnAddress);
        Assert.Equal(1, sample.Blocked);
        Assert.Equal(1, sample.OpenFailures);
        Assert.Equal(1, sample.SocketLimits);
        Assert.Equal(1, sample.Created);
        Assert.Equal(1, sample.Released);
        Assert.Equal(1, sample.Peak);
        Assert.Equal(2, sample.SentPackets);
        Assert.Equal(2, sample.ReceivedPackets);
        Assert.Equal(6, sample.SentBytes);
        Assert.Equal(6, sample.ReceivedBytes);
        Assert.Equal(1, sample.RepeatSends);
        Assert.Equal(0, sample.ReadFailures);
        Assert.Equal(0, sample.ReplyFailures);
        Assert.Equal(0, sample.RelayFailures);
    }

    private static async Task<IPEndPoint> AssociateAsync(
        TcpClient control,
        int port,
        CancellationToken ct)
    {
        await control.ConnectAsync(IPAddress.Loopback, port, ct).ConfigureAwait(false);
        var stream = control.GetStream();
        var greeting = new byte[] { 5, 1, 0 };
        var accepted = new byte[2];
        await stream.WriteAsync(greeting, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(accepted, ct).ConfigureAwait(false);
        Assert.Equal([5, 0], accepted);
        var associate = new byte[] { 5, 3, 0, 1, 0, 0, 0, 0, 0, 0 };
        var reply = new byte[10];
        await stream.WriteAsync(associate, ct).ConfigureAwait(false);
        await stream.ReadExactlyAsync(reply, ct).ConfigureAwait(false);
        Assert.Equal(0, reply[1]);
        var relayPort = (reply[8] << 8) | reply[9];
        return new IPEndPoint(IPAddress.Loopback, relayPort);
    }
}
