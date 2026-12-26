using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class HotspotLoopTests : IDisposable
{
    private const uint GatewayIndex = 42;
    private static readonly IPAddress Hop = IPAddress.Parse("172.31.72.2");
    private static readonly IPAddress Device = IPAddress.Parse("192.0.2.10");
    private static readonly IPEndPoint Source = new(Device, 50273);
    private readonly CancellationTokenSource _deadline = new(5000);
    private readonly GatewayLoopGuard _guard;
    private readonly UdpClient _echo = Bind();
    private readonly HotspotProxy _proxy;
    private long _now;
    private int _failBind;

    /// <summary>
    /// ctor
    /// </summary>
    public HotspotLoopTests()
    {
        var guard = new GatewayLoopGuard(IPAddress.Loopback, Hop, NullLogger.Instance)
        {
            Clock = () => Volatile.Read(ref _now)
        };
        _guard = guard;
        guard.SetInterface(GatewayIndex);
        var names = new HotspotNames();
        var domains = Array.Empty<GeoDomain>();
        var pool = Array.Empty<IPAddress>();
        var local = Array.Empty<string>();
        var resolver = new DnsProxy(domains, domains, IPAddress.Loopback, IPAddress.Loopback, null, pool,
            false, local, domains, null, NullLogger<DnsProxy>.Instance, stripV6: false, listen: false);
        var substituted = new SubstitutedAddresses();
        var outbound = new NamedProxyOutbound(resolver, substituted, () => null, () => 0u, NullLogger.Instance, guard);
        _proxy = new HotspotProxy(names, outbound, NullLogger.Instance, guard: guard)
        {
            DatagramFactory = () =>
            {
                if (Interlocked.Exchange(ref _failBind, 0) != 0)
                {
                    var error = (int)SocketError.NoBufferSpaceAvailable;
                    throw new SocketException(error);
                }

                return HotspotProxy.BindDatagram();
            }
        };
        var started = _proxy.Start();
        Assert.True(started);
    }

    [WindowsFact("SIO_UDP_CONNRESET")]
    public async Task CachedPeerDropsOnlyReturnsAndRecoversWhileDnsRetriesContinue()
    {
        using var control = new TcpClient(AddressFamily.InterNetwork);
        var relay = await AssociateAsync(control).ConfigureAwait(false);
        using var sender = Bind();
        var query = new byte[] { 0x17, 0x4A, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 97, 0, 0, 1, 0, 1 };
        var first = await ExchangeAsync(sender, relay, Source, query).ConfigureAwait(false);
        var second = await ExchangeAsync(sender, relay, Source, query).ConfigureAwait(false);
        Assert.Equal(first, second);

        var rejected = "reflection"u8.ToArray();
        foreach (var now in new long[] { 0, 10, 49, 1000 })
        {
            Volatile.Write(ref _now, now);
            await SendAsync(sender, relay, first, Destination, rejected).ConfigureAwait(false);
            var after = await ExchangeAsync(sender, relay, Source, query).ConfigureAwait(false);
            var warning = _guard.HasRecurringReturns();
            var expected = now == 1000;
            Assert.Equal(first, after);
            Assert.Equal(expected, warning);
            Assert.Equal(1, _proxy.UdpFlows);
        }

        Volatile.Write(ref _now, 10999);
        var active = _guard.HasRecurringReturns();
        Volatile.Write(ref _now, 11000);
        var cleared = _guard.HasRecurringReturns();
        Assert.True(active);
        Assert.False(cleared);
    }

    [WindowsFact("SIO_UDP_CONNRESET")]
    public async Task IdenticalDnsAndQuicRetriesDoNotRaiseWarnings()
    {
        using var control = new TcpClient(AddressFamily.InterNetwork);
        var relay = await AssociateAsync(control).ConfigureAwait(false);
        using var sender = Bind();
        var dns = new byte[] { 0x17, 0x4A, 1, 0, 0, 1, 0, 0, 0, 0, 0, 0, 1, 97, 0, 0, 1, 0, 1 };
        var quic = new byte[1200];
        quic[0] = 0xC0;
        var first = await ExchangeAsync(sender, relay, Source, dns).ConfigureAwait(false);
        for (var index = 0; index < 1000; index++)
        {
            var now = index * 10L;
            Volatile.Write(ref _now, now);
            var payload = index < 500 ? dns : quic;
            var echoed = await ExchangeAsync(sender, relay, Source, payload).ConfigureAwait(false);
            Assert.Equal(first, echoed);
        }

        var warning = _guard.HasRecurringReturns();
        Assert.False(warning);
        Assert.Equal(1, _proxy.UdpFlows);
    }

    [WindowsFact("SIO_UDP_CONNRESET")]
    public async Task ReturnedSocketPairIsBlockedAcrossAssociationsButAnotherDeviceCanUseItsPort()
    {
        using var firstControl = new TcpClient(AddressFamily.InterNetwork);
        using var secondControl = new TcpClient(AddressFamily.InterNetwork);
        var first = await AssociateAsync(firstControl).ConfigureAwait(false);
        var second = await AssociateAsync(secondControl).ConfigureAwait(false);
        using var sender = Bind();
        using var reflection = Bind();
        using var other = Bind();
        var payload = "original"u8.ToArray();
        var seen = await ExchangeAsync(sender, first, Source, payload).ConfigureAwait(false);
        Assert.Equal(IPAddress.Loopback, seen.Address);
        Assert.Equal(1, _proxy.UdpFlows);

        await SendAsync(reflection, second, seen, Destination, payload).ConfigureAwait(false);
        var device = IPAddress.Parse("192.0.2.11");
        var separate = new IPEndPoint(device, seen.Port);
        var allowed = "another device"u8.ToArray();
        await ExchangeAsync(other, second, separate, allowed).ConfigureAwait(false);
        Assert.Equal(2, _proxy.UdpFlows);
    }

    [WindowsFact("SIO_UDP_CONNRESET")]
    public async Task ServiceHopAndUnknownStandInLeaveOnlyTheLegacySenderWithAFlow()
    {
        using var control = new TcpClient(AddressFamily.InterNetwork);
        var relay = await AssociateAsync(control).ConfigureAwait(false);
        using var sender = Bind();
        using var legacy = Bind();
        var hop = new IPEndPoint(Hop, 53);
        var unknown = IPAddress.Parse("198.18.6.7");
        var standIn = new IPEndPoint(unknown, 53);
        var query = "discard"u8.ToArray();
        await SendAsync(sender, relay, Source, hop, query).ConfigureAwait(false);
        await SendAsync(sender, relay, Source, standIn, query).ConfigureAwait(false);

        var marker = "legacy"u8.ToArray();
        await ExchangeAsync(legacy, relay, null, marker).ConfigureAwait(false);
        Assert.Equal(1, _proxy.UdpFlows);
    }

    [WindowsFact("Windows gateway TCP relay")]
    public async Task FramedTcpConnectCarriesDataAndRefusesTheReservedHop()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var target = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var reply = await CommandAsync(client, 1, target, Source).ConfigureAwait(false);
        Assert.Equal(0, reply[1]);

        var ct = _deadline.Token;
        using var site = await listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
        var stream = client.GetStream();
        var upstream = site.GetStream();
        var ping = "ping"u8.ToArray();
        var received = new byte[ping.Length];
        await stream.WriteAsync(ping, ct).ConfigureAwait(false);
        await upstream.ReadExactlyAsync(received, ct).ConfigureAwait(false);
        Assert.Equal(ping, received);
        await upstream.WriteAsync(received, ct).ConfigureAwait(false);
        var echoed = new byte[ping.Length];
        await stream.ReadExactlyAsync(echoed, ct).ConfigureAwait(false);
        Assert.Equal(ping, echoed);

        using var retry = new TcpClient(AddressFamily.InterNetwork);
        var reserved = new IPEndPoint(Hop, target.Port);
        var refused = await CommandAsync(retry, 1, reserved, Source).ConfigureAwait(false);
        Assert.Equal(2, refused[1]);
        var pending = listener.Pending();
        Assert.False(pending);
    }

    [WindowsFact("Gateway source matching on a live Windows socket")]
    public async Task TcpReturnIsRejectedOnlyForTheLiveSocketAndItsPeer()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var target = (IPEndPoint)listener.LocalEndpoint;
        using var client = new TcpClient(AddressFamily.InterNetwork);
        var reply = await CommandAsync(client, 1, target, Source).ConfigureAwait(false);
        Assert.Equal(0, reply[1]);
        using var site = await listener.AcceptTcpClientAsync(_deadline.Token).ConfigureAwait(false);
        var actual = (IPEndPoint)site.Client.RemoteEndPoint!;

        using var returned = new TcpClient(AddressFamily.InterNetwork);
        var denied = await CommandAsync(returned, 1, target, actual).ConfigureAwait(false);
        Assert.Equal(2, denied[1]);
        var waiting = listener.Pending();
        Assert.False(waiting);

        using var mismatched = new TcpClient(AddressFamily.InterNetwork);
        var announced = new IPEndPoint(Device, target.Port);
        var different = await CommandAsync(mismatched, 1, target, actual, announced).ConfigureAwait(false);
        Assert.Equal(0, different[1]);
        using var distinct = await listener.AcceptTcpClientAsync(_deadline.Token).ConfigureAwait(false);

        using var other = new TcpClient(AddressFamily.InterNetwork);
        var device = new IPEndPoint(Device, actual.Port);
        var second = await CommandAsync(other, 1, target, device).ConfigureAwait(false);
        Assert.Equal(0, second[1]);
        using var accepted = await listener.AcceptTcpClientAsync(_deadline.Token).ConfigureAwait(false);
        var message = "ok"u8.ToArray();
        await site.GetStream().WriteAsync(message, _deadline.Token).ConfigureAwait(false);
        var received = new byte[message.Length];
        await client.GetStream().ReadExactlyAsync(received, _deadline.Token).ConfigureAwait(false);
        Assert.Equal(message, received);
    }

    [Fact]
    public void ReturnDoesNotFollowAClosedSocketOrAnotherProtocol()
    {
        var guard = new GatewayLoopGuard(IPAddress.Loopback, Hop, NullLogger.Instance);
        var socket = _echo.Client;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        var target = new IPEndPoint(Device, 443);
        using (guard.Track(socket, target.Equals))
        {
            var match = guard.IsReturn(ProtocolType.Udp, local, Device, 443);
            var otherPort = guard.IsReturn(ProtocolType.Udp, local, Device, 8443);
            var otherTarget = guard.IsReturn(ProtocolType.Udp, local, Hop, 443);
            var otherProtocol = guard.IsReturn(ProtocolType.Tcp, local, Device, 443);
            Assert.True(match);
            Assert.False(otherPort);
            Assert.False(otherTarget);
            Assert.False(otherProtocol);
        }

        var after = guard.IsReturn(ProtocolType.Udp, local, Device, 443);
        Assert.False(after);
    }

    [Fact]
    public void AdapterChangeTakesEffectImmediatelyAndDoesNotOverrideExplicitRoutes()
    {
        var guard = new GatewayLoopGuard(IPAddress.Loopback, Hop, NullLogger.Instance);
        var before = guard.CanOpen(Device, GatewayIndex);
        guard.SetInterface(GatewayIndex);
        var ordinary = guard.CanOpen(Device, 0);
        var pinned = guard.CanOpen(Device, 7);
        var pinnedBack = guard.CanOpen(Device, GatewayIndex);
        guard.SetInterface(49);
        var changed = guard.CanOpen(Device, GatewayIndex);
        var reserved = guard.CanOpen(Hop, 0);
        var mapped = Hop.MapToIPv6();
        var alias = guard.CanOpen(mapped, 0);
        var unknown = IPAddress.Parse("198.18.6.7");
        var standIn = guard.CanOpen(unknown, 0);
        var serverAlias = IPAddress.Parse("198.19.0.5");
        var server = guard.CanOpen(serverAlias, 0);
        var warning = guard.HasRecurringReturns();
        Assert.True(before);
        Assert.True(ordinary);
        Assert.True(pinned);
        Assert.False(pinnedBack);
        Assert.True(changed);
        Assert.False(reserved);
        Assert.False(alias);
        Assert.False(standIn);
        Assert.True(server);
        Assert.False(warning);
    }

    [Fact]
    public void PortReuseAndUnrelatedOrWidelySpacedReturnsDoNotRaiseWarnings()
    {
        var socket = _echo.Client;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        var old = new IPEndPoint(Device, 443);
        var current = new IPEndPoint(Device, 8443);
        var first = _guard.Track(socket, old.Equals);
        using var second = _guard.Track(socket, current.Equals);
        first.Dispose();
        var other = new GatewayLoopGuard(IPAddress.Loopback, Hop, NullLogger.Instance);
        for (var index = 0; index < 5; index++)
        {
            var now = index * 5001L;
            Volatile.Write(ref _now, now);
            var original = _guard.IsReturn(ProtocolType.Udp, local, Device, 443);
            var missing = _guard.IsReturn(ProtocolType.Udp, null, Device, 8443);
            var separate = other.IsReturn(ProtocolType.Udp, local, Device, 8443);
            var returned = _guard.IsReturn(ProtocolType.Udp, local, Device, 8443);
            var warning = _guard.HasRecurringReturns();
            Assert.False(original);
            Assert.False(missing);
            Assert.False(separate);
            Assert.True(returned);
            Assert.False(warning);
        }
    }

    [Fact]
    public void ResetClearsWarningsAndLiveRegistrations()
    {
        var socket = _echo.Client;
        var local = (IPEndPoint)socket.LocalEndPoint!;
        var target = new IPEndPoint(Device, 443);
        using var registration = _guard.Track(socket, target.Equals);
        foreach (var now in new long[] { 0, 999, 1000 })
        {
            Volatile.Write(ref _now, now);
            var returned = _guard.IsReturn(ProtocolType.Udp, local, Device, 443);
            var warning = _guard.HasRecurringReturns();
            var expected = now == 1000;
            Assert.True(returned);
            Assert.Equal(expected, warning);
        }

        _guard.Reset();
        var after = _guard.HasRecurringReturns();
        var stale = _guard.IsReturn(ProtocolType.Udp, local, Device, 443);
        Assert.False(after);
        Assert.False(stale);
    }

    [Fact]
    public async Task TunnelDnsUsesThePinnedRouteAndBlockNeverOpensAnAlternatePath()
    {
        var blocked = new GeoDomain(GeoDomainKind.Domain, "denied.test");
        var carried = new GeoDomain(GeoDomainKind.Domain, "carried.test");
        var domains = new[] { blocked, carried };
        var banned = new[] { blocked };
        var pool = Array.Empty<IPAddress>();
        var local = Array.Empty<string>();
        var answers = new[] { "127.0.0.1" };
        var queries = 0;
        var upstream = new NameUpstream(DnsTransports.Plain, (query, _) =>
        {
            queries++;
            var answer = DnsMessage.BuildAAnswer(query, answers, 30);
            return Task.FromResult(answer);
        });
        var dns = new DnsProxy(domains, banned, IPAddress.Loopback, IPAddress.Loopback,
            null, pool, false, local, banned, null, NullLogger<DnsProxy>.Instance, stripV6: false, listen: false,
            dnsTransport: DnsTransports.Plain, tunnelResolver: upstream);
        var pins = new List<string>();
        var addresses = new SubstitutedAddresses();
        var outbound = new NamedProxyOutbound(dns, addresses, Tunnel, Physical, NullLogger.Instance, _guard);
        var ct = _deadline.Token;
        var blockedResult = await outbound.ConnectAsync("denied.test", 443, ct).ConfigureAwait(false);
        Assert.Equal(ProxyOutcome.Blocked, blockedResult.Outcome);
        Assert.Empty(pins);
        Assert.Equal(0, queries);
        var refused = await outbound.ConnectAsync("carried.test", 443, ct).ConfigureAwait(false);
        Assert.Equal(ProxyOutcome.Blocked, refused.Outcome);
        Assert.Equal(1, queries);
        Assert.Equal(["tunnel"], pins);

        var stub = IPAddress.Parse("188.186.154.88");
        var added = addresses.Add(stub);
        Assert.True(added);
        var canceled = new CancellationToken(canceled: true);
        var substituted = await outbound.ConnectAsync("188.186.154.88", 443, canceled).ConfigureAwait(false);
        Assert.Equal(ProxyOutcome.Blocked, substituted.Outcome);
        Assert.Equal(["tunnel", "physical"], pins);
        var warning = _guard.HasRecurringReturns();
        Assert.False(warning);

        uint? Tunnel()
        {
            pins.Add("tunnel");
            return GatewayIndex;
        }

        uint Physical()
        {
            pins.Add("physical");
            return GatewayIndex;
        }
    }

    [WindowsFact("UDP relay and fixed interface")]
    public async Task QuicSizedRetriesKeepTheSocketAcrossDifferentDestinations()
    {
        using var control = new TcpClient(AddressFamily.InterNetwork);
        var relay = await AssociateAsync(control).ConfigureAwait(false);
        using var sender = Bind();
        var payload = new byte[1200];
        payload[0] = 0xC0;
        var first = await ExchangeAsync(sender, relay, Source, payload).ConfigureAwait(false);
        using var other = Bind();
        var peer = (IPEndPoint)other.Client.LocalEndPoint!;
        await SendAsync(sender, relay, Source, peer, payload).ConfigureAwait(false);
        var packet = await other.ReceiveAsync(_deadline.Token).ConfigureAwait(false);
        Assert.Equal(first, packet.RemoteEndPoint);
        Assert.Equal(payload, packet.Buffer);
        var last = await ExchangeAsync(sender, relay, Source, payload).ConfigureAwait(false);
        Assert.Equal(first, last);
        Assert.Equal(1, _proxy.UdpFlows);
    }

    [WindowsFact("SIO_UDP_CONNRESET")]
    public async Task OneFailedBindDoesNotDisableTheSharedRelay()
    {
        using var control = new TcpClient(AddressFamily.InterNetwork);
        var relay = await AssociateAsync(control).ConfigureAwait(false);
        using var first = Bind();
        using var second = Bind();
        var original = "first"u8.ToArray();
        var before = await ExchangeAsync(first, relay, Source, original).ConfigureAwait(false);
        Volatile.Write(ref _failBind, 1);
        var other = new IPEndPoint(Device, 50274);
        var discarded = "no socket"u8.ToArray();
        await SendAsync(second, relay, other, Destination, discarded).ConfigureAwait(false);
        var resume = "recovered"u8.ToArray();
        await ExchangeAsync(second, relay, other, resume).ConfigureAwait(false);
        var after = await ExchangeAsync(first, relay, Source, original).ConfigureAwait(false);
        Assert.Equal(before, after);
        Assert.Equal(2, _proxy.UdpFlows);
    }

    private IPEndPoint Destination => (IPEndPoint)_echo.Client.LocalEndPoint!;

    private static UdpClient Bind()
    {
        var local = new IPEndPoint(IPAddress.Loopback, 0);
        return new UdpClient(local);
    }

    private async Task<IPEndPoint> AssociateAsync(TcpClient control)
    {
        var empty = new IPEndPoint(IPAddress.Any, 0);
        var reply = await CommandAsync(control, 3, empty).ConfigureAwait(false);
        Assert.Equal(0, reply[1]);
        var bytes = reply[4..8];
        var address = new IPAddress(bytes);
        Assert.Equal(IPAddress.Loopback, address);
        var port = (reply[8] << 8) | reply[9];
        return new IPEndPoint(address, port);
    }

    private async Task<byte[]> CommandAsync(
        TcpClient client,
        byte command,
        IPEndPoint target,
        IPEndPoint? source = null,
        IPEndPoint? announced = null)
    {
        var ct = _deadline.Token;
        await client.ConnectAsync(IPAddress.Loopback, _proxy.Port, ct).ConfigureAwait(false);
        var stream = client.GetStream();
        var greeting = new byte[] { 5, 1, 0 };
        if (source is not null)
        {
            var declared = announced ?? target;
            var destination = Address(declared);
            greeting = [.. destination, .. greeting];
            greeting = Prefix(source, greeting);
        }

        await stream.WriteAsync(greeting, ct).ConfigureAwait(false);
        var accepted = new byte[2];
        await stream.ReadExactlyAsync(accepted, ct).ConfigureAwait(false);
        Assert.Equal([5, 0], accepted);
        var empty = Array.Empty<byte>();
        var request = Frame(target, empty);
        request[0] = 5;
        request[1] = command;
        await stream.WriteAsync(request, ct).ConfigureAwait(false);
        var reply = new byte[10];
        await stream.ReadExactlyAsync(reply, ct).ConfigureAwait(false);
        Assert.Equal(5, reply[0]);
        return reply;
    }

    private async Task<IPEndPoint> ExchangeAsync(
        UdpClient sender,
        IPEndPoint relay,
        IPEndPoint? source,
        byte[] payload)
    {
        var ct = _deadline.Token;
        var wrapped = await SendAsync(sender, relay, source, Destination, payload).ConfigureAwait(false);
        var packet = await _echo.ReceiveAsync(ct).ConfigureAwait(false);
        Assert.Equal(payload, packet.Buffer);
        await _echo.SendAsync(packet.Buffer, packet.RemoteEndPoint, ct).ConfigureAwait(false);
        var response = await sender.ReceiveAsync(ct).ConfigureAwait(false);
        Assert.Equal(relay, response.RemoteEndPoint);
        Assert.Equal(wrapped, response.Buffer);
        return packet.RemoteEndPoint;
    }

    private async Task<byte[]> SendAsync(
        UdpClient sender,
        IPEndPoint relay,
        IPEndPoint? source,
        IPEndPoint destination,
        byte[] payload)
    {
        var wrapped = Frame(destination, payload);
        var datagram = source is null ? wrapped : Prefix(source, wrapped);
        await sender.SendAsync(datagram, relay, _deadline.Token).ConfigureAwait(false);
        return wrapped;
    }

    private static byte[] Frame(IPEndPoint destination, byte[] payload)
    {
        var target = Address(destination);
        return [0, 0, 0, 1, .. target, .. payload];
    }

    private static byte[] Prefix(IPEndPoint source, byte[] data)
    {
        var origin = Address(source);
        return [.. "AGSR"u8, .. origin, .. data];
    }

    private static byte[] Address(IPEndPoint endpoint)
    {
        var octets = endpoint.Address.GetAddressBytes();
        return [.. octets, (byte)(endpoint.Port >> 8), (byte)endpoint.Port];
    }

    public void Dispose()
    {
        _proxy.Dispose();
        _echo.Dispose();
        _deadline.Dispose();
    }
}
