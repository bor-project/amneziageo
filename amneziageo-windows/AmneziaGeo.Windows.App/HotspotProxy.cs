using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Text;
using System.Threading.Channels;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Proxy the gateway hands every connection of the access point's clients to. It turns a stand-in address back
/// into the name it was handed out for and opens that name as an ordinary socket of this machine, so the routing
/// table decides whether it rides the tunnel - the same decision this machine's own traffic gets. It listens on
/// the loopback and asks for no account, so nothing off this machine reaches it.
/// </summary>
internal sealed class HotspotProxy : IDisposable
{
    private const byte Version5 = 0x05;
    private const byte NoAuth = 0x00;
    private const byte NoMethod = 0xFF;
    private const byte CommandConnect = 0x01;
    private const byte CommandAssociate = 0x03;
    private const byte AddressIpV4 = 0x01;
    private const byte AddressName = 0x03;
    private const byte AddressIpV6 = 0x04;
    private const byte ReplyOk = 0x00;
    private const byte ReplyBlocked = 0x02;
    private const byte ReplyRefused = 0x05;
    private const byte ReplyNoCommand = 0x07;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int GreetTimeoutMs = 10_000;
    private const int ResolveTimeoutMs = 5000;
    // How long a program is given to send its first flight before a connection is opened without a name.
    private const int FirstFlightWaitMs = 1000;
    private const int RelayBuffer = 65535;
    private const int Backlog = 128;
    // The port is taken out of a window of its own instead of letting Windows pick. A listener on a port of the
    // dynamic range collides with the source port the gateway's own connection is given, and Windows refuses
    // that connection as an address already in use.
    private const int FirstPort = 45123;
    private const int PortWindow = 100;
    // A flow of datagrams nothing has passed through for this long is dropped with its socket.
    private const int FlowIdleMs = 120_000;
    private const int SweepIntervalMs = 30_000;

    private readonly HotspotNames _names;
    private readonly IProxyOutbound _outbound;
    private readonly ILogger _logger;
    private readonly Action<IPAddress>? _note;
    private readonly SubstitutedAddresses? _substituted;
    private readonly GatewayLoopGuard? _guard;
    private readonly object _sync = new();
    private long _nextRelayTrace;
    private long _nextSocketWarning;
    private int _sendDenied;
    private Socket? _listener;
    private CancellationTokenSource? _life;

    /// <summary>
    /// ctor
    /// </summary>
    public HotspotProxy(
        HotspotNames names,
        IProxyOutbound outbound,
        ILogger logger,
        Action<IPAddress>? note = null,
        SubstitutedAddresses? substituted = null,
        GatewayLoopGuard? guard = null)
    {
        _names = names;
        _outbound = outbound;
        _logger = logger;
        _note = note;
        _substituted = substituted;
        _guard = guard;
    }

    /// <summary>
    /// Loopback port the gateway reaches the proxy at; zero while it is not listening.
    /// </summary>
    public int Port { get; private set; }

    internal GatewayTraffic Traffic { get; } = new();

    internal int UdpFlows => Traffic.Current;

    internal Func<Socket> DatagramFactory { get; init; } = BindDatagram;

    internal bool TakeSendDenial() => Interlocked.Exchange(ref _sendDenied, 0) != 0;

    internal void NoteSendDenial(SocketException error)
    {
        if (error.SocketErrorCode != SocketError.AccessDenied)
        {
            return;
        }

        Traffic.SendFailed(denied: true);
        if (Interlocked.Exchange(ref _sendDenied, 1) == 0)
        {
            _logger.LogDebug(error, "Windows denied a gateway UDP send");
        }
    }

    private void TraceFailure(Exception ex)
    {
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextRelayTrace);
        var deadline = now + 30_000;
        if (now >= next && Interlocked.CompareExchange(ref _nextRelayTrace, deadline, next) == next)
        {
            _logger.LogTrace(ex, "Gateway UDP relay failed");
        }
    }

    /// <summary>
    /// Takes a loopback port and starts serving; false when no port could be taken.
    /// </summary>
    public bool Start()
    {
        lock (_sync)
        {
            if (_listener is not null)
            {
                return true;
            }

            try
            {
                var listener = Bind();
                _listener = listener;
                _life = new CancellationTokenSource();
                Port = ((IPEndPoint)listener.LocalEndPoint!).Port;
                _ = AcceptAsync(listener, _life.Token);
                return true;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "the clients of the access point have nowhere to be carried: the proxy the gateway hands them to did not start");
                return false;
            }
        }
    }

    // Takes the first free port of the window; a window taken whole leaves the choice to Windows.
    private static Socket Bind()
    {
        for (var port = FirstPort; port < FirstPort + PortWindow; port++)
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            try
            {
                listener.Bind(new IPEndPoint(IPAddress.Loopback, port));
                listener.Listen(Backlog);
                return listener;
            }
            catch (SocketException)
            {
                listener.Dispose();
            }
        }

        var any = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        any.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        any.Listen(Backlog);
        return any;
    }

    /// <summary>
    /// Stops serving and drops the port.
    /// </summary>
    public void Stop()
    {
        lock (_sync)
        {
            _life?.Cancel();
            _life?.Dispose();
            _life = null;
            _listener?.Dispose();
            _listener = null;
            Port = 0;
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Stop();
    }

    private async Task AcceptAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            Socket client;
            try
            {
                client = await listener.AcceptAsync(ct).ConfigureAwait(false);
            }
            catch (Exception)
            {
                return;
            }

            _ = ServeAsync(client, ct);
        }
    }

    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            using var greeting = CancellationTokenSource.CreateLinkedTokenSource(ct);
            greeting.CancelAfter(GreetTimeoutMs);
            var (accepted, source, destination) = await GreetAsync(client, greeting.Token).ConfigureAwait(false);
            if (!accepted)
            {
                client.Dispose();
                return;
            }

            var head = new byte[3];
            await ReadAsync(client, head, greeting.Token).ConfigureAwait(false);
            var request = await ReadAddressAsync(client, greeting.Token).ConfigureAwait(false);
            switch (head[1])
            {
                case CommandConnect:
                    if (destination is not null
                        && (destination.Port != request.Port || !destination.Address.Equals(request.Literal)))
                    {
                        source = null;
                    }

                    await ConnectAsync(client, source, request, ct).ConfigureAwait(false);
                    return;
                case CommandAssociate:
                    await AssociateAsync(client, ct).ConfigureAwait(false);
                    return;
                default:
                    await ReplyAsync(client, ReplyNoCommand, null, ct).ConfigureAwait(false);
                    client.Dispose();
                    return;
            }
        }
        catch (Exception)
        {
            client.Dispose();
        }
    }

    // Opens one destination and carries the connection until either end goes quiet.
    private async Task ConnectAsync(
        Socket client,
        IPEndPoint? source,
        Request request,
        CancellationToken ct)
    {
        var target = Target(request);
        if (target is null || _guard?.IsReturn(ProtocolType.Tcp, source, request.Literal, request.Port) == true)
        {
            await ReplyAsync(client, ReplyBlocked, null, ct).ConfigureAwait(false);
            client.Dispose();
            return;
        }

        if (request.Literal is not null && _substituted?.Contains(request.Literal) == true)
        {
            await ReopenAsync(client, request, ct).ConfigureAwait(false);
            return;
        }

        Route(request);
        _logger.LogDebug("a client of the access point is opening {Target}:{Port}", target, request.Port);
        var (link, outcome) = await _outbound.ConnectAsync(target, request.Port, ct).ConfigureAwait(false);
        var reply = outcome switch
        {
            ProxyOutcome.Ok => ReplyOk,
            ProxyOutcome.Blocked => ReplyBlocked,
            _ => ReplyRefused,
        };
        try
        {
            await ReplyAsync(client, reply, null, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            link?.Dispose();
            _logger.LogDebug(ex, "Gateway TCP reply failed");
            throw;
        }

        if (link is null)
        {
            client.Dispose();
            return;
        }

        await RelayAsync(client, link, [], ct).ConfigureAwait(false);
    }

    // Opens a connection the system aimed at an address it got in place of a real one by the name the connection
    // carries: the gateway is answered at once, so the program sends its first flight, and the name read from it is
    // opened instead of the address.
    private async Task ReopenAsync(Socket client, Request request, CancellationToken ct)
    {
        await ReplyAsync(client, ReplyOk, null, ct).ConfigureAwait(false);
        var (name, head) = await FirstFlightAsync(client, ct).ConfigureAwait(false);
        var target = name ?? request.Host;
        _logger.LogDebug("a connection to {Address}:{Port} is opened again as {Target}", request.Host, request.Port, target);
        var (link, _) = await _outbound.ConnectAsync(target, request.Port, ct).ConfigureAwait(false);
        if (link is null)
        {
            client.Dispose();
            return;
        }

        await RelayAsync(client, link, head, ct).ConfigureAwait(false);
    }

    // Reads what the program sends first until it names the site or the wait is over; answers with the name and every
    // byte read.
    private static async Task<(string? Name, byte[] Head)> FirstFlightAsync(Socket client, CancellationToken ct)
    {
        var head = new byte[SiteName.Limit];
        var filled = 0;
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(FirstFlightWaitMs);
        try
        {
            while (filled < head.Length)
            {
                var read = await client.ReceiveAsync(head.AsMemory(filled), SocketFlags.None, wait.Token).ConfigureAwait(false);
                if (read == 0)
                {
                    break;
                }

                filled += read;
                if (SiteName.Read(head.AsSpan(0, filled), out var name) != SiteName.Reading.More)
                {
                    return (name, head[..filled]);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }

        return (null, head[..filled]);
    }

    // Carries a connection until either end goes quiet, handing on first what was read from the program already.
    private static async Task RelayAsync(Socket client, IProxyLink link, byte[] head, CancellationToken ct)
    {
        try
        {
            using (link)
            using (client)
            {
                await using var near = new NetworkStream(client, ownsSocket: false);
                await using var far = new NetworkStream(link.Socket, ownsSocket: false);
                if (head.Length > 0)
                {
                    await far.WriteAsync(head, ct).ConfigureAwait(false);
                }

                var up = CarryAsync(near, far, ct);
                var down = CarryAsync(far, near, ct);
                await Task.WhenAny(up, down).ConfigureAwait(false);
            }
        }
        catch (Exception)
        {
        }
    }

    // One direction of a connection, until it goes quiet.
    private static async Task CarryAsync(Stream from, Stream to, CancellationToken ct)
    {
        try
        {
            await from.CopyToAsync(to, RelayBuffer, ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
        }
    }

    internal static Socket BindDatagram()
    {
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var ready = false;
        try
        {
            var option = new byte[4];
            socket.IOControl(SioUdpConnReset, option, null);
            var local = new IPEndPoint(IPAddress.Any, 0);
            socket.Bind(local);
            ready = true;
            return socket;
        }
        finally
        {
            if (!ready)
            {
                socket.Dispose();
            }
        }
    }

    private UdpClient? BindRelay()
    {
        var socket = default(UdpClient);
        try
        {
            var local = new IPEndPoint(IPAddress.Loopback, 0);
            socket = new UdpClient(local);
            var option = new byte[4];
            socket.Client.IOControl(SioUdpConnReset, option, null);
            return socket;
        }
        catch (SocketException ex)
        {
            socket?.Dispose();
            NoteOpenFailure(ex);
            return null;
        }
    }

    private void NoteOpenFailure(SocketException ex)
    {
        Traffic.OpenFailed(ex.SocketErrorCode);
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextSocketWarning);
        var deadline = now + 30_000;
        if (now >= next && Interlocked.CompareExchange(ref _nextSocketWarning, deadline, next) == next)
        {
            _logger.LogWarning(ex, "Gateway could not open a UDP socket");
        }
    }

    // Holds a datagram relay for as long as the connection that asked for it stands.
    private async Task AssociateAsync(Socket control, CancellationToken ct)
    {
        using var relay = BindRelay();
        if (relay is null)
        {
            control.Dispose();
            return;
        }

        var bound = (IPEndPoint)relay.Client.LocalEndPoint!;
        await ReplyAsync(control, ReplyOk, bound, ct).ConfigureAwait(false);

        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flows = new ConcurrentDictionary<FlowKey, Flow>();
        var flowOpened = Channel.CreateBounded<byte>(1);
        var pump = PumpAsync(relay, flows, flowOpened.Writer, life.Token);
        var sweep = SweepAsync(flows, flowOpened.Reader, life.Token);
        var closed = WaitForCloseAsync(control, life.Token);
        await Task.WhenAny(pump, sweep, closed).ConfigureAwait(false);
        if (pump.IsFaulted && !ct.IsCancellationRequested)
        {
            Traffic.RelayFailed();
        }

        life.Cancel();
        control.Dispose();
        try
        {
            await Task.WhenAll(pump, sweep, closed).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (life.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            TraceFailure(ex);
        }

        foreach (var flow in flows.Values)
        {
            flow.Dispose();
            Traffic.Released();
        }
    }

    private static async Task WaitForCloseAsync(Socket control, CancellationToken ct)
    {
        var idle = new byte[1];
        while (await control.ReceiveAsync(idle, SocketFlags.None, ct).ConfigureAwait(false) > 0)
        {
        }
    }

    // Drops the flows nothing passes through any more, so a client that opens many of them leaves no sockets
    // behind.
    private async Task SweepAsync(
        ConcurrentDictionary<FlowKey, Flow> flows,
        ChannelReader<byte> flowOpened,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                while (flows.IsEmpty)
                {
                    await flowOpened.ReadAsync(ct).ConfigureAwait(false);
                }

                await Task.Delay(SweepIntervalMs, ct).ConfigureAwait(false);
                foreach (var pair in flows)
                {
                    if (!pair.Value.Idle)
                    {
                        continue;
                    }

                    if (flows.TryRemove(pair))
                    {
                        pair.Value.Dispose();
                        Traffic.Released();
                    }
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    // Carries out what the gateway sends. Every destination of one client flow rides one socket, so this machine
    // is seen at the same address whoever the client talks to - what a call needs for the other side to answer.
    private async Task PumpAsync(
        UdpClient relay,
        ConcurrentDictionary<FlowKey, Flow> flows,
        ChannelWriter<byte> flowOpened,
        CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var received = await relay.ReceiveAsync(ct).ConfigureAwait(false);

            if (!TryUnpack(received.Buffer, out var source, out var request, out var wrapper, out var payload))
            {
                Traffic.Malformed();
                continue;
            }

            if (request.Literal is not null && _guard?.IsOwnAddress(request.Literal) == true)
            {
                Traffic.OwnAddress();
            }

            // A datagram aimed at an address the system got in place of a real one names nothing to open again by;
            // it is dropped, and the program falls back to a connection.
            if (request.Literal is not null && _substituted?.Contains(request.Literal) == true)
            {
                Traffic.Substituted();
                continue;
            }

            var target = Target(request);
            if (target is null)
            {
                Traffic.Unassigned();
                continue;
            }

            if (_guard?.IsReturn(ProtocolType.Udp, source, request.Literal, request.Port) == true)
            {
                Traffic.Returned();
                continue;
            }

            Route(request);
            var key = new FlowKey(received.RemoteEndPoint, source);
            if (!flows.TryGetValue(key, out var flow))
            {
                if (request.Literal is { } address && !HotspotNames.Covers(address) && _guard?.CanOpen(address, 0) == false)
                {
                    Traffic.Blocked();
                    continue;
                }

                try
                {
                    flow = Opened(flows, relay, key, flowOpened, ct);
                }
                catch (SocketException ex)
                {
                    NoteOpenFailure(ex);
                    continue;
                }
            }

            var named = request.Literal is null || target != request.Host;
            flow?.Carry(wrapper, target, request.Port, named, payload, ct);
        }
    }

    // The flow this port's datagrams ride, opened the first time the port is seen.
    private Flow? Opened(
        ConcurrentDictionary<FlowKey, Flow> flows,
        UdpClient relay,
        FlowKey key,
        ChannelWriter<byte> flowOpened,
        CancellationToken ct)
    {
        var opened = new Flow(relay, key.Relay, this);
        if (!flows.TryAdd(key, opened))
        {
            opened.Dispose();
            return null;
        }

        Traffic.Opened();
        opened.Start(ct);
        flowOpened.TryWrite(0);
        return opened;
    }

    // Puts an address the client named under the rules before anything is opened to it. A name is decided by the
    // resolver on the way in; an address nobody looked up is decided nowhere else, and its first packet would leave
    // before the route it needs exists.
    private void Route(Request request)
    {
        if (request.Literal is null || HotspotNames.Covers(request.Literal))
        {
            return;
        }

        _note?.Invoke(request.Literal);
    }

    // The name a stand-in address was handed out for, or what the client named as it is.
    private string? Target(Request request)
    {
        if (request.Literal is null || !HotspotNames.Covers(request.Literal))
        {
            return request.Host;
        }

        var name = _names.Name(request.Literal);
        if (name is null)
        {
            _guard?.RecordDrop("unassigned gateway address");
        }

        return name;
    }

    private static IPEndPoint ReadSource(ReadOnlySpan<byte> pair)
    {
        var octets = pair[..4];
        var address = new IPAddress(octets);
        var bytes = pair[4..6];
        var port = BinaryPrimitives.ReadUInt16BigEndian(bytes);
        return new IPEndPoint(address, port);
    }

    private static async Task<(bool Accepted, IPEndPoint? Source, IPEndPoint? Destination)> GreetAsync(
        Socket client,
        CancellationToken ct)
    {
        var source = default(IPEndPoint);
        var destination = default(IPEndPoint);
        var head = new byte[2];
        await ReadAsync(client, head, ct).ConfigureAwait(false);
        if (head[0] == 'A' && head[1] == 'G')
        {
            var rest = new byte[14];
            await ReadAsync(client, rest, ct).ConfigureAwait(false);
            if (rest[0] != 'S' || rest[1] != 'R')
            {
                return (false, null, null);
            }

            var pair = rest.AsSpan(2, 6);
            source = ReadSource(pair);
            var target = rest.AsSpan(8, 6);
            destination = ReadSource(target);
            await ReadAsync(client, head, ct).ConfigureAwait(false);
        }

        if (head[0] != Version5)
        {
            return (false, null, null);
        }

        var methods = new byte[head[1]];
        if (methods.Length > 0)
        {
            await ReadAsync(client, methods, ct).ConfigureAwait(false);
        }

        var offered = Array.IndexOf(methods, NoAuth) >= 0;
        var reply = new byte[] { Version5, offered ? NoAuth : NoMethod };
        await client.SendAsync(reply, SocketFlags.None, ct).ConfigureAwait(false);
        return (offered, source, destination);
    }

    private static async Task ReplyAsync(Socket client, byte reply, IPEndPoint? bound, CancellationToken ct)
    {
        var address = bound?.Address.GetAddressBytes() ?? new byte[4];
        var answer = new byte[6 + address.Length];
        answer[0] = Version5;
        answer[1] = reply;
        answer[3] = address.Length == 4 ? AddressIpV4 : AddressIpV6;
        address.CopyTo(answer, 4);
        BinaryPrimitives.WriteUInt16BigEndian(answer.AsSpan(4 + address.Length), (ushort)(bound?.Port ?? 0));
        await client.SendAsync(answer, SocketFlags.None, ct).ConfigureAwait(false);
    }

    private static async Task<Request> ReadAddressAsync(Socket client, CancellationToken ct)
    {
        var kind = new byte[1];
        await ReadAsync(client, kind, ct).ConfigureAwait(false);
        var length = kind[0] switch
        {
            AddressIpV4 => 4,
            AddressIpV6 => 16,
            AddressName => await NameLengthAsync(client, ct).ConfigureAwait(false),
            _ => throw new InvalidOperationException("the gateway named an address of a kind this proxy does not read"),
        };
        var body = new byte[length + 2];
        await ReadAsync(client, body, ct).ConfigureAwait(false);
        return Parse(kind[0], body);
    }

    private static async Task<int> NameLengthAsync(Socket client, CancellationToken ct)
    {
        var size = new byte[1];
        await ReadAsync(client, size, ct).ConfigureAwait(false);
        return size[0];
    }

    // One address followed by its port.
    private static Request Parse(byte kind, ReadOnlySpan<byte> body)
    {
        var port = BinaryPrimitives.ReadUInt16BigEndian(body[^2..]);
        var value = body[..^2];
        if (kind == AddressName)
        {
            return new Request(Encoding.ASCII.GetString(value), null, port);
        }

        var address = new IPAddress(value);
        return new Request(address.ToString(), address, port);
    }

    // Reads the destination and the payload out of one wrapped datagram, keeping the wrapper for the answers.
    private static bool TryUnpack(
        ReadOnlySpan<byte> datagram,
        out IPEndPoint? source,
        out Request request,
        out byte[] wrapper,
        out byte[] payload)
    {
        source = null;
        request = default;
        wrapper = [];
        payload = [];
        if (datagram.Length >= 10 && datagram.StartsWith("AGSR"u8))
        {
            var pair = datagram[4..10];
            source = ReadSource(pair);
            datagram = datagram[10..];
        }

        if (datagram.Length < 7 || datagram[0] != 0 || datagram[1] != 0 || datagram[2] != 0)
        {
            return false;
        }

        var body = datagram[3] switch
        {
            AddressIpV4 => 4,
            AddressIpV6 => 16,
            AddressName => datagram[4],
            _ => 0,
        };
        if (body == 0)
        {
            return false;
        }

        var start = datagram[3] == AddressName ? 5 : 4;
        var length = start + body + 2;
        if (datagram.Length < length)
        {
            return false;
        }

        var endpoint = datagram[start..length];
        request = Parse(datagram[3], endpoint);
        wrapper = datagram[..length].ToArray();
        payload = datagram[length..].ToArray();
        return true;
    }

    private static async Task ReadAsync(Socket client, byte[] buffer, CancellationToken ct)
    {
        var filled = 0;
        while (filled < buffer.Length)
        {
            var read = await client.ReceiveAsync(buffer.AsMemory(filled), SocketFlags.None, ct).ConfigureAwait(false);
            if (read == 0)
            {
                throw new IOException("the gateway closed the connection before the request was whole");
            }

            filled += read;
        }
    }

    /// <summary>
    /// One flow of one client: every destination it reaches rides a single socket, so this machine is seen at one
    /// address whoever it talks to. Each answer carries back the wrapper naming the address the client wrote to.
    /// </summary>
    private sealed class Flow : IDisposable
    {
        private readonly UdpClient _relay;
        private readonly IPEndPoint _gateway;
        private readonly HotspotProxy _owner;
        private readonly Socket _socket;
        private readonly IDisposable? _registration;
        private readonly ConcurrentDictionary<string, IPEndPoint> _peers = new(StringComparer.Ordinal);
        private readonly ConcurrentDictionary<IPEndPoint, byte[]> _wrappers = new();
        private long _touched = Environment.TickCount64;
        private volatile bool _disposed;

        /// <summary>
        /// ctor
        /// </summary>
        public Flow(UdpClient relay, IPEndPoint gateway, HotspotProxy owner)
        {
            _relay = relay;
            _gateway = gateway;
            _owner = owner;
            _socket = owner.DatagramFactory();
            _registration = owner._guard?.Track(_socket, _wrappers.ContainsKey);
        }

        /// <summary>
        /// Whether nothing has passed through for the whole idle span.
        /// </summary>
        public bool Idle => Environment.TickCount64 - Interlocked.Read(ref _touched) > FlowIdleMs;

        /// <summary>
        /// Starts carrying answers back.
        /// </summary>
        public void Start(CancellationToken ct)
        {
            _ = ReadAsync(ct);
        }

        /// <summary>
        /// Sends one datagram to the destination it names, opening that destination the first time it is seen.
        /// </summary>
        public void Carry(
            byte[] wrapper,
            string target,
            int port,
            bool named,
            byte[] payload,
            CancellationToken ct)
        {
            Interlocked.Exchange(ref _touched, Environment.TickCount64);
            var key = string.Concat(target, ":", port.ToString(System.Globalization.CultureInfo.InvariantCulture));
            if (_peers.TryGetValue(key, out var peer))
            {
                if (named && _owner._guard?.IsOwnAddress(peer.Address) == true)
                {
                    _owner.Traffic.OwnAddress();
                }

                _ = SendAsync(peer, payload, repeat: true, ct);
                return;
            }

            // Resolving off the pump keeps one slow name from holding up every other flow of the association.
            // What arrives for this destination meanwhile is dropped and the client sends it again.
            _ = OpenAsync(key, wrapper, target, port, payload, ct);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _disposed = true;
            _registration?.Dispose();
            _socket.Dispose();
        }

        // Resolves a destination and remembers both where it is and how the client named it.
        private async Task OpenAsync(
            string key,
            byte[] wrapper,
            string target,
            int port,
            byte[] payload,
            CancellationToken ct)
        {
            try
            {
                using var resolving = CancellationTokenSource.CreateLinkedTokenSource(ct);
                resolving.CancelAfter(ResolveTimeoutMs);
                var addresses = IPAddress.TryParse(target, out var literal)
                    ? [literal]
                    : await Dns.GetHostAddressesAsync(target, AddressFamily.InterNetwork, resolving.Token).ConfigureAwait(false);
                if (addresses.Length == 0)
                {
                    _owner.Traffic.ResolveFailed();
                    return;
                }

                var address = addresses[0];
                if (literal is null && _owner._guard?.IsOwnAddress(address) == true)
                {
                    _owner.Traffic.OwnAddress();
                }

                if (_owner._guard?.CanOpen(address, 0) == false)
                {
                    _owner.Traffic.Blocked();
                    return;
                }

                var peer = new IPEndPoint(address, port);
                _wrappers[peer] = wrapper;
                _peers[key] = peer;
                await SendAsync(peer, payload, repeat: false, ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                if (!_disposed && !ct.IsCancellationRequested)
                {
                    _owner.Traffic.ResolveFailed();
                    _owner.TraceFailure(ex);
                }
            }
        }

        private async Task SendAsync(
            IPEndPoint peer,
            byte[] payload,
            bool repeat,
            CancellationToken ct)
        {
            Interlocked.Exchange(ref _touched, Environment.TickCount64);
            try
            {
                var sent = await _socket.SendToAsync(payload, peer, ct).ConfigureAwait(false);
                _owner.Traffic.Sent(sent, repeat);
            }
            catch (SocketException ex) when (ex.SocketErrorCode == SocketError.AccessDenied)
            {
                _owner.NoteSendDenial(ex);
            }
            catch (Exception ex)
            {
                if (!_disposed && !ct.IsCancellationRequested)
                {
                    _owner.Traffic.SendFailed(denied: false);
                    _owner.TraceFailure(ex);
                }
            }
        }

        // Carries answers back to the gateway, each stamped with the address the client wrote to, so what it reads
        // comes from where it sent.
        private async Task ReadAsync(CancellationToken ct)
        {
            var buffer = new byte[RelayBuffer];
            var any = new IPEndPoint(IPAddress.Any, 0);
            while (!ct.IsCancellationRequested)
            {
                var reading = true;
                try
                {
                    var received = await _socket.ReceiveFromAsync(buffer, SocketFlags.None, any, ct).ConfigureAwait(false);
                    reading = false;
                    Interlocked.Exchange(ref _touched, Environment.TickCount64);
                    var from = (IPEndPoint)received.RemoteEndPoint;
                    var wrapper = _wrappers.TryGetValue(from, out var written) ? written : Wrap(from);
                    var answer = new byte[wrapper.Length + received.ReceivedBytes];
                    wrapper.CopyTo(answer, 0);
                    buffer.AsSpan(0, received.ReceivedBytes).CopyTo(answer.AsSpan(wrapper.Length));
                    await _relay.SendAsync(answer, _gateway, ct).ConfigureAwait(false);
                    _owner.Traffic.Received(received.ReceivedBytes);
                }
                catch (Exception ex)
                {
                    if (!_disposed && !ct.IsCancellationRequested)
                    {
                        if (reading)
                        {
                            _owner.Traffic.ReadFailed();
                        }
                        else
                        {
                            _owner.Traffic.ReplyFailed();
                        }

                        _owner.TraceFailure(ex);
                    }

                    return;
                }
            }
        }

        // Header naming where a datagram came from, for an answer off an address the client never wrote to.
        private static byte[] Wrap(IPEndPoint from)
        {
            var octets = from.Address.GetAddressBytes();
            var header = new byte[6 + octets.Length];
            header[3] = octets.Length == 4 ? AddressIpV4 : AddressIpV6;
            octets.CopyTo(header, 4);
            header[^2] = (byte)(from.Port >> 8);
            header[^1] = (byte)(from.Port & 0xFF);
            return header;
        }
    }

    /// <summary>
    /// One destination as the client named it.
    /// </summary>
    private readonly record struct Request(string Host, IPAddress? Literal, int Port);

    private readonly record struct FlowKey(IPEndPoint Relay, IPEndPoint? Source);
}
