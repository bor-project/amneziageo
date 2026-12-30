using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Globalization;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Routing;

/// <summary>
/// Proxy the application offers on a fixed port. Both ports take either protocol - the first byte a client sends
/// tells SOCKS5 from HTTP - and every destination is opened by the outbound the platform supplies, so what leaves
/// through the tunnel is decided in one place for the whole application. This machine and the private addresses
/// of its network reach it, under the accounts the settings name or without one where they allow it.
/// </summary>
public sealed class LocalProxyServer : IDisposable
{
    private const int HeadLimit = 8192;
    private const int BufferSize = 16384;
    private const int Backlog = 128;
    private const int AcceptRetryMs = 250;
    private const int AcceptRetries = 5;
    private const byte Version5 = 0x05;
    private const byte SourceMark = (byte)'A';
    private const int SourceRest = 15;
    private const byte Version4 = 0x04;
    private const byte NoAuth = 0x00;
    private const byte UserPass = 0x02;
    private const byte NoMethod = 0xFF;
    private const byte CommandConnect = 0x01;
    private const byte CommandAssociate = 0x03;
    private const int DatagramLimit = 65535;
    private const byte AddressIpV4 = 0x01;
    private const byte AddressName = 0x03;
    private const byte AddressIpV6 = 0x04;
    private const byte ReplyOk = 0x00;
    private const byte ReplyFailure = 0x01;
    private const byte ReplyDenied = 0x02;
    private const byte ReplyNoCommand = 0x07;
    private const int MissedEveryMs = 60_000;
    private const int MissedAMinute = 20;

    // Link names android gives to what carries an address of somebody else's network: a tunnel, a modem.
    private static readonly string[] ForeignLinks =
        ["tun", "ppp", "sit", "ip6tnl", "dummy", "ipsec", "rmnet", "r_rmnet", "ccmni", "wwan", "pdp", "seth"];

    private readonly IProxyOutbound _outbound;
    private readonly IDatagramOutbound? _datagrams;
    private readonly Action<string> _log;
    private readonly Func<Socket, CancellationToken, ValueTask<Socket>> _accept;
    private readonly Func<int, CancellationToken, Task> _waitForRetry;
    private readonly ConcurrentDictionary<Socket, byte> _open = new();
    private readonly ConcurrentDictionary<Socket, ProxyPeer> _clients = new();
    private readonly HashSet<string> _missed = new(StringComparer.Ordinal);
    private readonly object _sync = new();
    private readonly List<Socket> _listeners = [];
    private CancellationTokenSource? _cts;
    private volatile Admission _admission = Admission.Of(new LocalProxyOptions());
    private long _accepted;
    private long _served;
    private long _refused;
    private long _blocked;
    private long _bytes;
    private long _missedSince;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public LocalProxyServer(IProxyOutbound outbound, Action<string> log, IDatagramOutbound? datagrams = null)
        : this(outbound, log, static (socket, ct) => socket.AcceptAsync(ct), datagrams)
    {
    }

    /// <summary>
    /// ctor
    /// </summary>
    internal LocalProxyServer(
        IProxyOutbound outbound,
        Action<string> log,
        Func<Socket, CancellationToken, ValueTask<Socket>> accept,
        IDatagramOutbound? datagrams = null,
        Func<int, CancellationToken, Task>? waitForRetry = null)
    {
        _datagrams = datagrams;
        _outbound = outbound;
        _log = log;
        _accept = accept;
        _waitForRetry = waitForRetry ?? Task.Delay;
    }

    /// <summary>
    /// Keeps listening through extended network interruptions.
    /// </summary>
    public bool RetryTransientAcceptErrors { get; init; }

    /// <summary>
    /// Whether the listener is up.
    /// </summary>
    public bool Running { get; private set; }

    /// <summary>
    /// Why the last start failed; empty while it holds.
    /// </summary>
    public string Error { get; private set; } = string.Empty;

    /// <summary>
    /// Reports an unexpected failure that stopped the listeners.
    /// </summary>
    public event Action<LocalProxyServer>? ListenerFailed;

    /// <summary>
    /// Payload carried in both directions so far.
    /// </summary>
    public long Bytes => Interlocked.Read(ref _bytes);

    /// <summary>
    /// Takes the settings: starts, restarts or stops the listener to match them.
    /// </summary>
    public bool Apply(LocalProxyOptions options)
    {
        lock (_sync)
        {
            Halt();
            _admission = Admission.Of(options);
            if (!options.Enabled || _disposed)
            {
                Error = string.Empty;
                return true;
            }

            if (!options.IsValid())
            {
                Error = "port out of range";
                return false;
            }

            var cts = new CancellationTokenSource();
            _cts = cts;
            foreach (var port in options.Ports)
            {
                if (!Bind(IPAddress.Any, port, cts.Token))
                {
                    Halt();
                    return false;
                }
            }

            Running = true;
            Error = string.Empty;
            _log($"proxy: listening on :{string.Join(", :", options.Ports)}"
                + $" for {_admission.Accounts.Count + _admission.IpAccounts.Count} account(s)"
                + (_admission.Anonymous ? " and without a password" : string.Empty));
            return true;
        }
    }

    /// <summary>
    /// Takes the listener down and drops what it holds.
    /// </summary>
    public void Stop()
    {
        lock (_sync)
        {
            Halt();
        }
    }

    /// <summary>
    /// One adapter as the address pick reads it.
    /// </summary>
    /// <param name="Type">What the link is.</param>
    /// <param name="HasGateway">Whether the link has a gateway.</param>
    /// <param name="Addresses">The addresses it carries.</param>
    /// <param name="Name">What the system calls it.</param>
    public sealed record AdapterView(NetworkInterfaceType Type, bool HasGateway, IReadOnlyList<IPAddress> Addresses,
        string Name = "");

    /// <summary>
    /// What a link the system names is to the neighbours of the device.
    /// </summary>
    public enum LinkPlace
    {
        /// <summary>
        /// A network the device joined.
        /// </summary>
        Joined,

        /// <summary>
        /// A network the device serves itself, as its hotspot is.
        /// </summary>
        Served,

        /// <summary>
        /// A link no neighbour dials: a tunnel, a mobile network.
        /// </summary>
        Apart,
    }

    /// <summary>
    /// One link as the system of the device names it.
    /// </summary>
    /// <param name="Name">What the system calls the interface.</param>
    /// <param name="Place">What the link is to the neighbours.</param>
    /// <param name="Addresses">The addresses it carries.</param>
    /// <param name="Wifi">Whether the link is a Wi-Fi radio.</param>
    public sealed record NamedLink(string Name, LinkPlace Place, IReadOnlyList<IPAddress> Addresses, bool Wifi = false);

    /// <summary>
    /// The addresses a device is reached at and the links they were picked from.
    /// </summary>
    /// <param name="Addresses">What a neighbour dials.</param>
    /// <param name="Links">The links read, as one line of a log.</param>
    /// <param name="Places">What the network of each address is, in the same order.</param>
    public sealed record Reach(IReadOnlyList<string> Addresses, string Links, IReadOnlyList<string> Places);

    /// <summary>
    /// Addresses of this machine a client elsewhere can point at. Only a link of this machine's own is taken:
    /// an address handed out by a tunnel or a dial-up answers to nobody here, which is what makes it
    /// unreachable for the neighbour asked to use it.
    /// </summary>
    public static IReadOnlyList<string> UsableAddresses()
    {
        return Usable(Adapters());
    }

    /// <summary>
    /// The adapters of this machine that are up and carry an IPv4 address.
    /// </summary>
    public static IReadOnlyList<AdapterView> Adapters()
    {
        var adapters = new List<AdapterView>();
        foreach (var adapter in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (!IsUp(adapter))
            {
                continue;
            }

            var properties = adapter.GetIPProperties();
            var addresses = properties.UnicastAddresses
                .Select(a => a.Address)
                .Where(a => a.AddressFamily == AddressFamily.InterNetwork)
                .ToList();
            if (addresses.Count == 0)
            {
                continue;
            }

            adapters.Add(new AdapterView(Kind(adapter), HasGateway(properties), addresses, adapter.Name));
        }

        return adapters;
    }

    /// <summary>
    /// Picks the reachable addresses out of the adapters given: those on a routed link, and the rest only where
    /// no link is routed. A gateway is what tells the network this machine shares with its neighbours from the
    /// virtual switches a host keeps to itself, which carry an address nobody outside this machine dials.
    /// IPv4 alone goes out - the listener binds nothing else, so an address of another family answers nobody.
    /// </summary>
    public static IReadOnlyList<string> Usable(IEnumerable<AdapterView> adapters)
    {
        var routed = new List<string>();
        var rest = new List<string>();
        foreach (var adapter in adapters)
        {
            if (!IsOwnLink(adapter.Type))
            {
                continue;
            }

            foreach (var address in adapter.Addresses)
            {
                if (address.AddressFamily != AddressFamily.InterNetwork || !IsPrivate(address))
                {
                    continue;
                }

                (adapter.HasGateway ? routed : rest).Add(address.ToString());
            }
        }

        // Where the gateway of every link is out of reach, as it is for an application on Android, the whole
        // list goes out rather than nothing at all.
        var offered = routed.Count > 0 ? routed : rest;
        return [.. offered.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// Picks the reachable addresses of a device whose system names its links: those of the networks the device
    /// serves, then those of the networks it joined. An interface the device reads itself and the system does not
    /// name counts as a network it serves; a link set apart gives no address under any name.
    /// </summary>
    public static Reach Reachable(IEnumerable<NamedLink> named, IEnumerable<AdapterView> read)
    {
        var links = named.ToList();
        var names = links.Select(link => link.Name).ToHashSet(StringComparer.Ordinal);
        var taken = links.SelectMany(link => link.Addresses).ToHashSet();
        var served = links.Where(link => link.Place == LinkPlace.Served)
            .SelectMany(link => link.Addresses.Select(address => (Address: address, Place: ProxyPlaces.Served)))
            .ToList();
        var seen = new List<string>();
        foreach (var adapter in read)
        {
            var own = adapter.Addresses
                .Where(address => IsOwnLink(adapter.Type) && !names.Contains(adapter.Name)
                    && Offered(address) && !taken.Contains(address))
                .ToList();
            served.AddRange(own.Select(address => (Address: address, Place: ProxyPlaces.Served)));
            seen.Add(Told(adapter.Name, own));
        }

        var joined = links.Where(link => link.Place == LinkPlace.Joined)
            .SelectMany(link => link.Addresses.Select(address => (Address: address, Place: link.Wifi ? ProxyPlaces.Wifi : ProxyPlaces.Unnamed)));
        var said = links.Select(link => Told($"{link.Name} {Word(link.Place)}",
            link.Addresses.Where(address => link.Place != LinkPlace.Apart && Offered(address))));
        var picked = served.Concat(joined)
            .Where(pair => Offered(pair.Address))
            .DistinctBy(pair => pair.Address.ToString(), StringComparer.Ordinal)
            .ToList();
        return new Reach(
            [.. picked.Select(pair => pair.Address.ToString())],
            $"named {Listed(said)}; read {Listed(seen)}",
            [.. picked.Select(pair => pair.Place)]);
    }

    /// <summary>
    /// Clients holding a connection right now, one entry per connection.
    /// </summary>
    public IReadOnlyList<ProxyPeer> Peers()
    {
        return [.. _clients.Values];
    }

    /// <summary>
    /// One line of what the proxy has carried.
    /// </summary>
    public string Snapshot()
    {
        return $"proxy: {Interlocked.Read(ref _served)}/{Interlocked.Read(ref _accepted)} served, "
            + $"{Interlocked.Read(ref _blocked)} blocked, {Interlocked.Read(ref _refused)} refused, {Bytes / 1024} KiB";
    }

    private bool Bind(IPAddress address, int port, CancellationToken ct)
    {
        var listener = default(Socket);
        try
        {
            listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            var endpoint = new IPEndPoint(address, port);
            listener.Bind(endpoint);
            listener.Listen(Backlog);
            _listeners.Add(listener);
            _ = Task.Run(() => AcceptAsync(listener, port, ct), CancellationToken.None);
            return true;
        }
        catch (SocketException ex)
        {
            listener?.Dispose();
            Error = ex.SocketErrorCode == SocketError.AddressAlreadyInUse
                ? $"port {port} is taken"
                : $"port {port}: {ex.SocketErrorCode}";
            _log($"proxy: {Error}");
            return false;
        }
    }

    // Stops the listeners and resets the live connections; the caller holds the lock.
    private void Halt()
    {
        Running = false;
        _cts?.Cancel();
        foreach (var listener in _listeners)
        {
            listener.Dispose();
        }

        _listeners.Clear();
        _cts?.Dispose();
        _cts = null;
        Drop();
    }

    private async Task AcceptAsync(Socket listener, int port, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var client = await AcceptWithRetryAsync(listener, port, ct).ConfigureAwait(false);
            if (client is null)
            {
                return;
            }

            lock (_sync)
            {
                if (ct.IsCancellationRequested)
                {
                    client.Dispose();
                    return;
                }

                _open.TryAdd(client, 0);
                Track(client);
            }

            Interlocked.Increment(ref _accepted);
            _ = Task.Run(() => ServeAsync(client, ct), CancellationToken.None);
        }
    }

    private bool CanRetryAccept(int failures, SocketError error)
    {
        if (failures < AcceptRetries)
        {
            return true;
        }

        return RetryTransientAcceptErrors && error is SocketError.NetworkDown or SocketError.NetworkReset
            or SocketError.NetworkUnreachable or SocketError.ConnectionAborted or SocketError.ConnectionReset
            or SocketError.Interrupted or SocketError.TimedOut or SocketError.HostDown or SocketError.HostUnreachable;
    }

    private async Task<Socket?> AcceptWithRetryAsync(Socket listener, int port, CancellationToken ct)
    {
        var failures = 0;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                try
                {
                    return await _accept(listener, ct).ConfigureAwait(false);
                }
                catch (SocketException ex) when (!ct.IsCancellationRequested && CanRetryAccept(failures, ex.SocketErrorCode))
                {
                    if (failures == 0)
                    {
                        _log($"proxy: accepting connections on port {port} failed ({ex.SocketErrorCode}); retrying: {ex}");
                    }

                    var retry = Math.Min(failures, AcceptRetries - 1);
                    var delayMs = AcceptRetryMs << retry;
                    failures = retry + 1;
                    await _waitForRetry(delayMs, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (SocketException ex)
        {
            var reason = ex.SocketErrorCode.ToString();
            FailListener(port, reason, ex, ct);
        }
        catch (ObjectDisposedException ex)
        {
            FailListener(port, "listener closed", ex, ct);
        }

        return null;
    }

    private void FailListener(int port, string reason, Exception exception, CancellationToken ct)
    {
        lock (_sync)
        {
            if (ct.IsCancellationRequested)
            {
                return;
            }

            Error = $"port {port}: could not accept connections ({reason})";
            Halt();
        }

        _log($"proxy: stopped accepting connections on port {port} ({reason}): {exception}");
        ListenerFailed?.Invoke(this);
    }

    // Takes a session whose pair was named ahead of the greeting: the pair says which program opened it, which the
    // greeting alone never says.
    private async Task ServeNamedAsync(Socket client, CancellationToken ct)
    {
        var head = new byte[SourceRest];
        if (!await ReadExactAsync(client, head, ct).ConfigureAwait(false)
            || head[0] != (byte)'G' || head[1] != (byte)'S' || head[2] != (byte)'R')
        {
            Interlocked.Increment(ref _refused);
            return;
        }

        var source = new IPEndPoint(new IPAddress(head.AsSpan(3, 4).ToArray()), BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(7)));
        if (await ReadByteAsync(client, ct).ConfigureAwait(false) != Version5)
        {
            Interlocked.Increment(ref _refused);
            return;
        }

        await ServeSocksAsync(client, source, ct).ConfigureAwait(false);
    }

    // Takes one client: names the protocol by its first byte and hands what it asks for to the outbound.
    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        try
        {
            client.NoDelay = true;
            if (!Allowed(client.RemoteEndPoint as IPEndPoint))
            {
                Interlocked.Increment(ref _refused);
                return;
            }

            var first = await ReadByteAsync(client, ct).ConfigureAwait(false);
            if (first < 0)
            {
                Interlocked.Increment(ref _refused);
                return;
            }

            if (first == SourceMark)
            {
                await ServeNamedAsync(client, ct).ConfigureAwait(false);
                return;
            }

            if (first == Version5)
            {
                await ServeSocksAsync(client, null, ct).ConfigureAwait(false);
                return;
            }

            if (first == Version4)
            {
                // SOCKS4 carries no name and no password; a client that speaks it also speaks HTTP.
                Interlocked.Increment(ref _refused);
                return;
            }

            await ServeHttpAsync(client, (byte)first, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            _log("proxy: session failed: " + ex.Message);
        }
        finally
        {
            Close(client);
        }
    }

    // RFC 1928 with the user/password of RFC 1929; only CONNECT is served, so a client asking for UDP is told so
    // instead of being left waiting.
    private async Task ServeSocksAsync(Socket client, IPEndPoint? source, CancellationToken ct)
    {
        var count = await ReadByteAsync(client, ct).ConfigureAwait(false);
        if (count <= 0)
        {
            return;
        }

        var methods = new byte[count];
        if (!await ReadExactAsync(client, methods, ct).ConfigureAwait(false))
        {
            return;
        }

        var admission = _admission;
        var peer = client.RemoteEndPoint as IPEndPoint;
        var addressPassword = admission.PasswordFor(peer);
        var wanted = admission.Method(methods, addressPassword);
        if (wanted == NoMethod)
        {
            await SendAsync(client, [Version5, NoMethod], ct).ConfigureAwait(false);
            Interlocked.Increment(ref _refused);
            return;
        }

        await SendAsync(client, [Version5, wanted], ct).ConfigureAwait(false);
        if (wanted == UserPass && !await AuthenticateAsync(client, admission, addressPassword, ct).ConfigureAwait(false))
        {
            Interlocked.Increment(ref _refused);
            return;
        }

        var head = new byte[4];
        if (!await ReadExactAsync(client, head, ct).ConfigureAwait(false) || head[0] != Version5)
        {
            return;
        }

        if (head[1] == CommandAssociate && _datagrams is not null)
        {
            // The client names an address of its own here, and it is of no use: what it sends from is what answers
            // it, and that is only known once a datagram arrives.
            await ReadAddressAsync(client, head[3], ct).ConfigureAwait(false);
            await ReadPortAsync(client, ct).ConfigureAwait(false);
            await ServeDatagramsAsync(client, source, ct).ConfigureAwait(false);
            return;
        }

        if (head[1] != CommandConnect)
        {
            await SendAsync(client, Reply(ReplyNoCommand), ct).ConfigureAwait(false);
            Interlocked.Increment(ref _refused);
            return;
        }

        var host = await ReadAddressAsync(client, head[3], ct).ConfigureAwait(false);
        var port = await ReadPortAsync(client, ct).ConfigureAwait(false);
        if (host is null || port <= 0)
        {
            await SendAsync(client, Reply(ReplyFailure), ct).ConfigureAwait(false);
            return;
        }

        var asked = Environment.TickCount64;
        var (link, outcome) = await _outbound.ConnectAsync(host, port, source, ct).ConfigureAwait(false);
        if (link is null)
        {
            Count(outcome);
            if (source is null)
            {
                Missed(client, host, port, outcome, asked);
            }

            await SendAsync(client, Reply(outcome == ProxyOutcome.Blocked ? ReplyDenied : ReplyFailure), ct)
                .ConfigureAwait(false);
            return;
        }

        using (new ActiveDestination(this, link))
        {
            await SendAsync(client, Reply(ReplyOk), ct).ConfigureAwait(false);
            await ExchangeAsync(client, link, ct).ConfigureAwait(false);
        }
    }

    // Carries the datagrams of one association. The client keeps the stream open for as long as it wants them
    // carried, so the flows live and die with it. Each destination gets a socket of its own, which is what lets a
    // rule decide them apart, and answers go back the way they came.
    private async Task ServeDatagramsAsync(Socket client, IPEndPoint? source, CancellationToken ct)
    {
        var outbound = _datagrams;
        if (outbound is null)
        {
            await SendAsync(client, Reply(ReplyNoCommand), ct).ConfigureAwait(false);
            return;
        }

        using var relay = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        relay.Bind(new IPEndPoint(IPAddress.Loopback, 0));
        var bound = (IPEndPoint)relay.LocalEndPoint!;
        await SendAsync(client, Bound(bound), ct).ConfigureAwait(false);
        Interlocked.Increment(ref _served);

        using var life = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var flows = new ConcurrentDictionary<IPEndPoint, Socket>();
        try
        {
            // The association ends with the stream that asked for it; nothing else says when the flows are done.
            var watching = WatchAsync(client, life);
            await PumpDatagramsAsync(relay, flows, outbound, source, life.Token).ConfigureAwait(false);
            await watching.ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        finally
        {
            foreach (var pair in flows)
            {
                pair.Value.Dispose();
            }
        }
    }

    // Takes what the client sends and hands each datagram to the flow of its destination.
    private async Task PumpDatagramsAsync(
        Socket relay,
        ConcurrentDictionary<IPEndPoint, Socket> flows,
        IDatagramOutbound outbound,
        IPEndPoint? source,
        CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(DatagramLimit);
        var client = new IPEndPoint(IPAddress.Loopback, 0);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var got = await relay.ReceiveFromAsync(buffer.AsMemory(0, DatagramLimit), SocketFlags.None, client, ct).ConfigureAwait(false);
                var payload = Payload(buffer.AsSpan(0, got.ReceivedBytes), out var destination).ToArray();
                if (destination is null || payload.Length == 0)
                {
                    continue;
                }

                var flow = flows.GetOrAdd(destination, key => Flow(relay, outbound, source, key, (IPEndPoint)got.RemoteEndPoint, ct)!);
                if (flow is null)
                {
                    flows.TryRemove(destination, out _);
                    Interlocked.Increment(ref _blocked);
                    continue;
                }

                await flow.SendToAsync(payload, SocketFlags.None, destination, ct).ConfigureAwait(false);
                Interlocked.Add(ref _bytes, payload.Length);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Opens one flow and starts carrying its answers back to the client.
    private Socket? Flow(
        Socket relay,
        IDatagramOutbound outbound,
        IPEndPoint? source,
        IPEndPoint destination,
        IPEndPoint client,
        CancellationToken ct)
    {
        var socket = outbound.Open(source, destination);
        if (socket is null)
        {
            return null;
        }

        _ = Task.Run(() => AnswerAsync(relay, socket, destination, client, ct), CancellationToken.None);
        return socket;
    }

    // Sends back what the destination answers, wrapped the way the client expects it.
    private async Task AnswerAsync(Socket relay, Socket flow, IPEndPoint destination, IPEndPoint client, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(DatagramLimit);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var got = await flow.ReceiveFromAsync(buffer.AsMemory(0, DatagramLimit), SocketFlags.None, destination, ct).ConfigureAwait(false);
                var answer = Wrapped(buffer.AsSpan(0, got.ReceivedBytes), (IPEndPoint)got.RemoteEndPoint);
                await relay.SendToAsync(answer, SocketFlags.None, client, ct).ConfigureAwait(false);
                Interlocked.Add(ref _bytes, got.ReceivedBytes);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Ends the association when the stream that asked for it goes away.
    private static async Task WatchAsync(Socket client, CancellationTokenSource life)
    {
        var idle = new byte[1];
        try
        {
            while (await client.ReceiveAsync(idle, SocketFlags.None, life.Token).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (Exception)
        {
        }

        await life.CancelAsync().ConfigureAwait(false);
    }

    // The destination and the payload of one datagram; null where the head is not one this proxy carries.
    private static ReadOnlySpan<byte> Payload(ReadOnlySpan<byte> datagram, out IPEndPoint? destination)
    {
        destination = null;
        // reserved, reserved, fragment, kind
        if (datagram.Length < 10 || datagram[2] != 0)
        {
            return default;
        }

        if (datagram[3] != AddressIpV4)
        {
            return default;
        }

        var address = new IPAddress(datagram.Slice(4, 4).ToArray());
        var port = (datagram[8] << 8) | datagram[9];
        destination = new IPEndPoint(address, port);
        return datagram[10..];
    }

    // One answer, wrapped with the address it came from.
    private static byte[] Wrapped(ReadOnlySpan<byte> payload, IPEndPoint from)
    {
        var octets = from.Address.GetAddressBytes();
        var answer = new byte[10 + payload.Length];
        answer[3] = AddressIpV4;
        octets.CopyTo(answer, 4);
        answer[8] = (byte)(from.Port >> 8);
        answer[9] = (byte)(from.Port & 0xFF);
        payload.CopyTo(answer.AsSpan(10));
        return answer;
    }

    // The reply that names where the datagrams are taken.
    private static byte[] Bound(IPEndPoint at)
    {
        var octets = at.Address.GetAddressBytes();
        var reply = new byte[10];
        reply[0] = Version5;
        reply[1] = ReplyOk;
        reply[3] = AddressIpV4;
        octets.CopyTo(reply, 4);
        reply[8] = (byte)(at.Port >> 8);
        reply[9] = (byte)(at.Port & 0xFF);
        return reply;
    }
    // RFC 1929: the pair is compared whole against every account the settings name.
    private static async Task<bool> AuthenticateAsync(
        Socket client,
        Admission admission,
        string? addressPassword,
        CancellationToken ct)
    {
        var version = await ReadByteAsync(client, ct).ConfigureAwait(false);
        var user = await ReadStringAsync(client, ct).ConfigureAwait(false);
        var password = await ReadStringAsync(client, ct).ConfigureAwait(false);
        var ok = version == 0x01 && user is not null && password is not null
            && (addressPassword is { Length: > 0 }
                ? string.Equals(password, addressPassword, StringComparison.Ordinal)
                : admission.Accounts.Any(account => string.Equals(user, account.User, StringComparison.Ordinal)
                    && string.Equals(password, account.Password, StringComparison.Ordinal)));
        await SendAsync(client, [0x01, ok ? ReplyOk : ReplyFailure], ct).ConfigureAwait(false);
        return ok;
    }

    // The head names the destination: CONNECT carries an authority, everything else an absolute URL that is
    // rewritten to the origin form the destination expects.
    private async Task ServeHttpAsync(Socket client, byte first, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(HeadLimit);
        try
        {
            buffer[0] = first;
            var used = await ReadHeadAsync(client, buffer, ct).ConfigureAwait(false);
            var end = HeadEnd(buffer, used);
            if (end <= 0)
            {
                Interlocked.Increment(ref _refused);
                return;
            }

            // What arrived with the head is the start of the body and goes on with it.
            var tail = buffer[end..used];
            var text = Encoding.ASCII.GetString(buffer, 0, end);
            var admission = _admission;
            var peer = client.RemoteEndPoint as IPEndPoint;
            var addressPassword = admission.PasswordFor(peer);
            if (!admission.AllowsAnonymous(addressPassword) && !Authorized(text, admission, addressPassword))
            {
                await SendTextAsync(client, "HTTP/1.1 407 Proxy Authentication Required\r\n"
                    + "Proxy-Authenticate: Basic realm=\"AmneziaGeo\"\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
                Interlocked.Increment(ref _refused);
                return;
            }

            var request = ParseHttp(text);
            if (request is null)
            {
                await SendTextAsync(client, "HTTP/1.1 400 Bad Request\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
                Interlocked.Increment(ref _refused);
                return;
            }

            var asked = Environment.TickCount64;
            var (link, outcome) = await _outbound.ConnectAsync(request.Host, request.Port, ct).ConfigureAwait(false);
            if (link is null)
            {
                Count(outcome);
                Missed(client, request.Host, request.Port, outcome, asked);
                await SendTextAsync(client, outcome == ProxyOutcome.Blocked
                    ? "HTTP/1.1 403 Forbidden\r\nConnection: close\r\n\r\n"
                    : "HTTP/1.1 502 Bad Gateway\r\nConnection: close\r\n\r\n", ct).ConfigureAwait(false);
                return;
            }

            using (new ActiveDestination(this, link))
            {
                if (request.Connect)
                {
                    await SendTextAsync(client, "HTTP/1.1 200 Connection established\r\n\r\n", ct).ConfigureAwait(false);
                }
                else
                {
                    var head = Encoding.ASCII.GetBytes(request.Head);
                    await link.Socket.SendAsync(head, SocketFlags.None, ct).ConfigureAwait(false);
                    Count(link, head.Length);
                }

                if (tail.Length > 0)
                {
                    await link.Socket.SendAsync(tail, SocketFlags.None, ct).ConfigureAwait(false);
                    Count(link, tail.Length);
                }

                await ExchangeAsync(client, link, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    // Tracks the destination for the lifetime of its link.
    private readonly struct ActiveDestination : IDisposable
    {
        private readonly LocalProxyServer _server;
        private readonly IProxyLink _link;

        /// <summary>
        /// ctor
        /// </summary>
        public ActiveDestination(LocalProxyServer server, IProxyLink link)
        {
            _server = server;
            _link = link;
            _server._open.TryAdd(link.Socket, 0);
            Interlocked.Increment(ref _server._served);
        }

        public void Dispose()
        {
            _server._open.TryRemove(_link.Socket, out _);
            _link.Dispose();
        }
    }

    // Passes the bytes both ways until either side is done.
    private async Task ExchangeAsync(Socket client, IProxyLink link, CancellationToken ct)
    {
        await Task.WhenAll(
            PumpAsync(client, link.Socket, link, ct),
            PumpAsync(link.Socket, client, link, ct)).ConfigureAwait(false);
    }

    // Copies one direction until end of stream and half-closes the far side.
    private async Task PumpAsync(Socket from, Socket to, IProxyLink link, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(BufferSize);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var read = await from.ReceiveAsync(buffer.AsMemory(0, BufferSize), SocketFlags.None, ct).ConfigureAwait(false);
                if (read <= 0)
                {
                    break;
                }

                await to.SendAsync(buffer.AsMemory(0, read), SocketFlags.None, ct).ConfigureAwait(false);
                Count(link, read);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }

        try
        {
            to.Shutdown(SocketShutdown.Send);
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    private bool Allowed(IPEndPoint? peer)
    {
        if (peer is null)
        {
            return false;
        }

        var address = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
        if (IPAddress.IsLoopback(address))
        {
            return true;
        }

        return IsPrivate(address);
    }

    /// <summary>
    /// Holds the credentials and source-address rules used by both proxy protocols.
    /// </summary>
    private sealed record Admission(
        IReadOnlyList<ProxyAccount> Accounts,
        HashSet<string> Basic,
        IReadOnlyDictionary<IPAddress, ProxyIpAccount> IpAccounts,
        bool Anonymous)
    {
        public string? PasswordFor(IPEndPoint? peer)
        {
            if (peer is null)
            {
                return null;
            }

            var address = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
            return IpAccounts.TryGetValue(address, out var account) ? account.Password : null;
        }

        public bool AllowsAnonymous(string? addressPassword)
        {
            return addressPassword is null ? Anonymous : addressPassword.Length == 0;
        }

        public byte Method(byte[] offered, string? addressPassword)
        {
            if (AllowsAnonymous(addressPassword) && Array.IndexOf(offered, NoAuth) >= 0)
            {
                return NoAuth;
            }

            var hasPassword = addressPassword is { Length: > 0 } || Accounts.Count > 0;
            return hasPassword && Array.IndexOf(offered, UserPass) >= 0 ? UserPass : NoMethod;
        }

        public static Admission Of(LocalProxyOptions options)
        {
            var accounts = options.Accounts();
            var basic = accounts
                .Select(account => Convert.ToBase64String(Encoding.UTF8.GetBytes($"{account.User}:{account.Password}")))
                .ToHashSet(StringComparer.Ordinal);
            var byAddress = ProxyCredentials.ParseIpAccounts(options.Credentials);
            return new Admission(accounts, basic, byAddress, options.AllowAnonymous);
        }
    }

    // Whether the link declares an IPv4 gateway - android declares none and refuses the question instead of
    // answering it with an empty list.
    private static bool HasGateway(IPInterfaceProperties properties)
    {
        try
        {
            return properties.GatewayAddresses
                .Any(g => g.Address.AddressFamily == AddressFamily.InterNetwork && !g.Address.Equals(IPAddress.Any));
        }
        catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
        {
            return false;
        }
    }

    // Whether the link carries traffic - android does not answer for the state of a link.
    private static bool IsUp(NetworkInterface adapter)
    {
        return OperatingSystem.IsAndroid() || adapter.OperationalStatus == OperationalStatus.Up;
    }

    // What the link is - android names no kind either, so the name tells a tunnel from a radio.
    private static NetworkInterfaceType Kind(NetworkInterface adapter)
    {
        return OperatingSystem.IsAndroid() ? KindOf(adapter.Name) : adapter.NetworkInterfaceType;
    }

    // What a link of android is by its name.
    internal static NetworkInterfaceType KindOf(string name)
    {
        return ForeignLinks.Any(prefix => name.StartsWith(prefix, StringComparison.Ordinal))
            ? NetworkInterfaceType.Tunnel
            : NetworkInterfaceType.Ethernet;
    }

    // A link of this machine: a wire or a radio it is itself attached to. A tunnel, a dial-up and the virtual
    // links a VPN raises are left out - their address belongs to the far end's network, not to this one.
    private static bool IsOwnLink(NetworkInterfaceType type)
    {
        return type is NetworkInterfaceType.Ethernet
            or NetworkInterfaceType.Ethernet3Megabit
            or NetworkInterfaceType.FastEthernetT
            or NetworkInterfaceType.FastEthernetFx
            or NetworkInterfaceType.GigabitEthernet
            or NetworkInterfaceType.Wireless80211
            or NetworkInterfaceType.Wman
            or NetworkInterfaceType.Wwanpp
            or NetworkInterfaceType.Wwanpp2;
    }

    // An address a neighbour is given: IPv4 of a private range.
    private static bool Offered(IPAddress address)
    {
        return address.AddressFamily == AddressFamily.InterNetwork && IsPrivate(address);
    }

    // One link of the log line: what it is called and the addresses taken from it.
    private static string Told(string name, IEnumerable<IPAddress> addresses)
    {
        var text = string.Join(" ", addresses.Select(address => address.ToString()));
        return text.Length > 0 ? $"{name} {text}" : name;
    }

    // The links of one kind as the log line names them.
    private static string Listed(IEnumerable<string> links)
    {
        var text = string.Join(", ", links);
        return text.Length > 0 ? text : "nothing";
    }

    // The place of a link as the log line names it.
    private static string Word(LinkPlace place)
    {
        return place switch
        {
            LinkPlace.Joined => "joined",
            LinkPlace.Served => "served",
            _ => "apart",
        };
    }

    // Only the private ranges are let in: on a public network an open port is an open proxy.
    private static bool IsPrivate(IPAddress address)
    {
        var bytes = address.GetAddressBytes();
        if (address.AddressFamily == AddressFamily.InterNetwork)
        {
            return bytes[0] == 10
                || (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31)
                || (bytes[0] == 192 && bytes[1] == 168);
        }

        return address.AddressFamily == AddressFamily.InterNetworkV6 && (bytes[0] & 0xFE) == 0xFC;
    }

    private static bool Authorized(string head, Admission admission, string? addressPassword)
    {
        foreach (var line in head.Split("\r\n"))
        {
            if (!line.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var value = line["Proxy-Authorization:".Length..].Trim();
            if (!value.StartsWith("Basic ", StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            var credential = value["Basic ".Length..].Trim();
            return addressPassword is { Length: > 0 }
                ? MatchesAddressPassword(credential, addressPassword)
                : admission.Basic.Contains(credential);
        }

        return false;
    }

    private static bool MatchesAddressPassword(string credential, string password)
    {
        var buffer = new byte[credential.Length];
        if (!Convert.TryFromBase64String(credential, buffer, out var length))
        {
            return false;
        }

        var decoded = buffer.AsSpan(0, length);
        var separator = decoded.IndexOf((byte)':');
        var expected = Encoding.UTF8.GetBytes(password);
        return separator >= 0 && decoded[(separator + 1)..].SequenceEqual(expected);
    }

    private void Count(IProxyLink link, int bytes)
    {
        Interlocked.Add(ref _bytes, bytes);
        link.Count(bytes);
    }

    private void Count(ProxyOutcome outcome)
    {
        if (outcome == ProxyOutcome.Blocked)
        {
            Interlocked.Increment(ref _blocked);
            return;
        }

        Interlocked.Increment(ref _refused);
    }

    // Tells the journal which client asked for a destination that did not open, each pair once a minute.
    private void Missed(Socket client, string host, int port, ProxyOutcome outcome, long asked)
    {
        if (outcome != ProxyOutcome.Failed)
        {
            return;
        }

        var now = Environment.TickCount64;
        var who = _clients.TryGetValue(client, out var peer) ? peer.Address : "a client";
        var target = host.Contains(':', StringComparison.Ordinal) ? $"[{host}]:{port}" : $"{host}:{port}";
        lock (_missed)
        {
            if (now - _missedSince >= MissedEveryMs)
            {
                _missedSince = now;
                _missed.Clear();
            }

            if (_missed.Count >= MissedAMinute || !_missed.Add($"{who} {target}"))
            {
                return;
            }
        }

        _log($"proxy: {who} asked for {target}, which did not open in {now - asked} ms");
    }

    private static byte[] Reply(byte code)
    {
        return [Version5, code, 0x00, AddressIpV4, 0, 0, 0, 0, 0, 0];
    }

    private static async Task<int> ReadByteAsync(Socket socket, CancellationToken ct)
    {
        var one = new byte[1];
        return await ReadExactAsync(socket, one, ct).ConfigureAwait(false) ? one[0] : -1;
    }

    private static async Task<bool> ReadExactAsync(Socket socket, Memory<byte> buffer, CancellationToken ct)
    {
        var used = 0;
        while (used < buffer.Length)
        {
            var read = await socket.ReceiveAsync(buffer[used..], SocketFlags.None, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return false;
            }

            used += read;
        }

        return true;
    }

    // A length-prefixed string of the SOCKS5 handshake.
    private static async Task<string?> ReadStringAsync(Socket socket, CancellationToken ct)
    {
        var length = await ReadByteAsync(socket, ct).ConfigureAwait(false);
        if (length < 0)
        {
            return null;
        }

        if (length == 0)
        {
            return string.Empty;
        }

        var raw = new byte[length];
        return await ReadExactAsync(socket, raw, ct).ConfigureAwait(false) ? Encoding.UTF8.GetString(raw) : null;
    }

    private static async Task<string?> ReadAddressAsync(Socket socket, byte kind, CancellationToken ct)
    {
        switch (kind)
        {
            case AddressIpV4:
            {
                var raw = new byte[4];
                return await ReadExactAsync(socket, raw, ct).ConfigureAwait(false) ? new IPAddress(raw).ToString() : null;
            }

            case AddressIpV6:
            {
                var raw = new byte[16];
                return await ReadExactAsync(socket, raw, ct).ConfigureAwait(false) ? new IPAddress(raw).ToString() : null;
            }

            case AddressName:
                return await ReadStringAsync(socket, ct).ConfigureAwait(false);

            default:
                return null;
        }
    }

    private static async Task<int> ReadPortAsync(Socket socket, CancellationToken ct)
    {
        var raw = new byte[2];
        return await ReadExactAsync(socket, raw, ct).ConfigureAwait(false) ? (raw[0] << 8) | raw[1] : 0;
    }

    // Reads the head, keeping the byte the protocol check already took.
    private static async Task<int> ReadHeadAsync(Socket client, byte[] buffer, CancellationToken ct)
    {
        var used = 1;
        while (used < HeadLimit)
        {
            if (HeadEnd(buffer, used) > 0)
            {
                return used;
            }

            var read = await client.ReceiveAsync(buffer.AsMemory(used, HeadLimit - used), SocketFlags.None, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                return 0;
            }

            used += read;
        }

        return 0;
    }

    private static int HeadEnd(byte[] buffer, int length)
    {
        for (var i = 3; i < length; i++)
        {
            if (buffer[i] == (byte)'\n' && buffer[i - 1] == (byte)'\r' && buffer[i - 2] == (byte)'\n' && buffer[i - 3] == (byte)'\r')
            {
                return i + 1;
            }
        }

        return 0;
    }

    /// <summary>
    /// What one proxied request asks for; the head is what goes to the destination.
    /// </summary>
    private sealed record HttpRequest(string Host, int Port, bool Connect, string Head);

    // Splits the request head: an authority for CONNECT, an absolute URL otherwise.
    private static HttpRequest? ParseHttp(string head)
    {
        var lines = head.Split("\r\n");
        var parts = lines[0].Split(' ');
        if (parts.Length < 3)
        {
            return null;
        }

        if (string.Equals(parts[0], "CONNECT", StringComparison.Ordinal))
        {
            var (name, port) = SplitAuthority(parts[1], 443);
            return name is null ? null : new HttpRequest(name, port, true, string.Empty);
        }

        if (!parts[1].StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var rest = parts[1]["http://".Length..];
        var slash = rest.IndexOf('/');
        var (host, tcpPort) = SplitAuthority(slash < 0 ? rest : rest[..slash], 80);
        if (host is null)
        {
            return null;
        }

        // The head goes on with the destination in origin form and without the headers of this hop; the response
        // ends the connection, so the next request is decided on its own.
        var text = new StringBuilder($"{parts[0]} {(slash < 0 ? "/" : rest[slash..])} {parts[2]}\r\n");
        for (var i = 1; i < lines.Length; i++)
        {
            if (lines[i].Length > 0 && !Hop(lines[i]))
            {
                text.Append(lines[i]).Append("\r\n");
            }
        }

        text.Append("Connection: close\r\n\r\n");
        return new HttpRequest(host, tcpPort, false, text.ToString());
    }

    private static bool Hop(string header)
    {
        return header.StartsWith("Connection:", StringComparison.OrdinalIgnoreCase)
            || header.StartsWith("Proxy-Connection:", StringComparison.OrdinalIgnoreCase)
            || header.StartsWith("Proxy-Authorization:", StringComparison.OrdinalIgnoreCase)
            || header.StartsWith("Keep-Alive:", StringComparison.OrdinalIgnoreCase);
    }

    private static (string? Host, int Port) SplitAuthority(string authority, int fallback)
    {
        if (string.IsNullOrWhiteSpace(authority))
        {
            return (null, fallback);
        }

        var colon = authority.LastIndexOf(':');
        if (colon <= 0 || authority.IndexOf(']') > colon)
        {
            return (authority, fallback);
        }

        return int.TryParse(authority[(colon + 1)..], NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            ? (authority[..colon], port)
            : (authority, fallback);
    }

    private static async Task SendAsync(Socket socket, byte[] payload, CancellationToken ct)
    {
        await socket.SendAsync(payload, SocketFlags.None, ct).ConfigureAwait(false);
    }

    private static async Task SendTextAsync(Socket socket, string text, CancellationToken ct)
    {
        await socket.SendAsync(Encoding.ASCII.GetBytes(text), SocketFlags.None, ct).ConfigureAwait(false);
    }

    // Notes who the connection came from, so the count can be broken down by client.
    private void Track(Socket client)
    {
        if (client.RemoteEndPoint is not IPEndPoint peer)
        {
            return;
        }

        var address = peer.Address.IsIPv4MappedToIPv6 ? peer.Address.MapToIPv4() : peer.Address;
        _clients.TryAdd(client, new ProxyPeer(address.ToString(), peer.Port, DateTimeOffset.UtcNow));
    }

    private void Close(Socket socket)
    {
        _open.TryRemove(socket, out _);
        _clients.TryRemove(socket, out _);
        socket.Dispose();
    }

    // Resets what is still open: a graceful close waits for an acknowledgement a torn tunnel no longer carries.
    private void Drop()
    {
        _clients.Clear();
        foreach (var pair in _open)
        {
            _open.TryRemove(pair.Key, out _);
            try
            {
                pair.Key.LingerState = new LingerOption(true, 0);
                pair.Key.Dispose();
            }
            catch (Exception)
            {
            }
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        lock (_sync)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            Halt();
        }
    }
}
