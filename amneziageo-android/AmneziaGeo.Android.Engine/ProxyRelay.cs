using System.Buffers;
using System.Buffers.Binary;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using System.Threading.Channels;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Android.Engine;

/// <summary>
/// Local relay the tunnel decides its streams in. The engine of this application hands a stream over ahead of its
/// own first bytes, and the stream carries a name, so the destination is decided while the session runs instead of
/// at connect: a blocked name is refused, a direct one leaves on a protected socket, and one no rule names follows
/// the tunnel flag. A decision is held for an idle window, extended by traffic and by every live connection, and
/// dropped once nothing has used it - the next stream decides again. Any process of the device reaches the loopback
/// port, so a connection that is not a hand-over of this application is closed unanswered, whatever it asks.
/// </summary>
internal sealed class ProxyRelay : IProxyOutbound, IDisposable
{
    private const int HeadLimit = 8192;
    private const int FirstBytesMs = 400;
    private const int BufferSize = 65536;

    // What one direction carries before it is counted. Counting every read puts an atomic and a clock read on the
    // byte path; a destination's share stays exact either way, only its rate settles a fraction of a second later.
    private const int CountEvery = 262144;
    private const int ConnectTimeoutMs = 8000;
    private const int MaxEntries = 4096;
    private const int TopHosts = 6;
    private const int SessionRows = SessionReport.MaxRows;
    private const int PumpBuffersKept = 32;

    // Buffers of the streams in flight; no more than this many wait for the next stream.
    private static readonly ArrayPool<byte> _pumpBuffers = ArrayPool<byte>.Create(BufferSize, PumpBuffersKept);

    private readonly NameRules _names;
    private readonly GeoIpRanges _proxyRanges;
    private readonly GeoIpRanges _directRanges;
    private readonly GeoIpRanges _blockRanges;
    private readonly ConcurrentDictionary<string, Entry> _entries = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, byte> _owners = new(StringComparer.Ordinal);
    private readonly HashSet<string> _apps;
    private readonly ConcurrentDictionary<Socket, byte> _open = new();
    private readonly CancellationTokenSource _cts = new();
    private readonly Channel<byte> _sweepWake = Channel.CreateBounded<byte>(1);
    private readonly Func<int, bool> _protect;
    private readonly Action<string> _log;
    private readonly Action<string, Exception> _logError;
    private readonly Func<string, CancellationToken, Task<IPAddress[]>> _resolve;
    private readonly Func<IPEndPoint, IPEndPoint, int> _caller;
    private readonly int _self;
    private readonly Func<IPEndPoint, IPEndPoint, string?>? _owner;
    private readonly Action<IPAddress>? _refuse;
    private readonly RouteVerdict _undecided;
    private readonly string _mode;
    private readonly string _rules;
    private long _idleTtlMs;
    private long _nextSweep = long.MaxValue;
    private Socket? _listener;
    private long _accepted;
    private long _served;
    private long _blocked;
    private long _refused;
    private long _strangers;
    private long _released;
    private long _retired;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public ProxyRelay(
        GeoRoutingPlan plan,
        Func<int, bool> protect,
        Action<string> log,
        Action<string, Exception> logError,
        int self,
        Func<IPEndPoint, IPEndPoint, int> caller,
        Func<IPEndPoint, IPEndPoint, string?>? owner,
        Action<IPAddress>? refuse,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve)
    {
        _names = new NameRules(plan.ProxyDomains, plan.DirectDomains, plan.BlockDomains);
        _proxyRanges = GeoIpRanges.Build(plan.ProxyRoutes);
        _directRanges = GeoIpRanges.Build(plan.DirectRoutes);
        _blockRanges = GeoIpRanges.Build(plan.BlockRoutes);
        _idleTtlMs = Math.Max(1, plan.TtlSeconds) * 1000L;
        _rules = $"{plan.ProxyRoutes.Count + plan.DirectRoutes.Count + plan.BlockRoutes.Count} range(s) and "
            + $"{plan.ProxyDomains.Count + plan.DirectDomains.Count + plan.BlockDomains.Count} name(s)";
        _undecided = plan.FullTunnel ? RouteVerdict.Proxy : RouteVerdict.Direct;
        _mode = plan.FullTunnel
            ? (plan.HasRules || plan.TunnelApps.Count > 0 ? SessionReport.ModeFull : SessionReport.ModeOff)
            : SessionReport.ModeSplit;
        _apps = new HashSet<string>(plan.TunnelApps, StringComparer.Ordinal);
        _protect = protect;
        _log = log;
        _caller = caller;
        _self = self;
        _logError = logError;
        _resolve = resolve;
        _owner = owner;
        _refuse = refuse;
    }

    /// <summary>
    /// Port the proxy listens on; 0 until it binds.
    /// </summary>
    public int Port { get; private set; }

    /// <summary>
    /// Payload carried in both directions so far. Held per destination rather than in one counter: a single total is
    /// a cache line every connection on every core writes to, and the sum is read only when a report is rendered.
    /// </summary>
    public long Bytes
    {
        get
        {
            var total = Interlocked.Read(ref _retired);
            foreach (var pair in _entries)
            {
                total += Volatile.Read(ref pair.Value.Bytes);
            }

            return total;
        }
    }

    /// <summary>
    /// Binds the loopback listener and starts serving; 0 when the port could not be taken.
    /// </summary>
    public int Start()
    {
        try
        {
            var listener = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            listener.Bind(new IPEndPoint(IPAddress.Loopback, 0));
            listener.Listen(128);
            _listener = listener;
            Port = listener.LocalEndPoint is IPEndPoint bound ? bound.Port : 0;
            _ = Task.Run(() => AcceptAsync(listener, _cts.Token));
            _ = Task.Run(() => SweepAsync(_cts.Token));
            return Port;
        }
        catch (SocketException ex)
        {
            _logError("listener did not bind", ex);
            return 0;
        }
    }

    /// <summary>
    /// Opens a destination for the proxy the application offers on its own port: the same rules decide it, and
    /// what it carries is held and counted with everything else.
    /// </summary>
    public async Task<(IProxyLink? Link, ProxyOutcome Outcome)> ConnectAsync(string host, int port, CancellationToken ct)
    {
        var entry = Touch(host);
        if (entry.Verdict == RouteVerdict.Block)
        {
            Release(entry);
            Interlocked.Increment(ref _blocked);
            return (null, ProxyOutcome.Blocked);
        }

        var socket = await ConnectAsync(entry, port, string.Empty, ct).ConfigureAwait(false);
        if (socket is not null)
        {
            Interlocked.Increment(ref _served);
            return (new Lease(this, entry, socket), ProxyOutcome.Ok);
        }

        Release(entry);
        if (entry.Verdict == RouteVerdict.Block)
        {
            Interlocked.Increment(ref _blocked);
            return (null, ProxyOutcome.Blocked);
        }

        Interlocked.Increment(ref _refused);
        return (null, ProxyOutcome.Failed);
    }

    // Lets a destination age again once nothing holds it.
    private void Release(Entry entry)
    {
        lock (entry)
        {
            var now = Environment.TickCount64;
            Volatile.Write(ref entry.LastTouch, now);
            if (Interlocked.Decrement(ref entry.Live) == 0
                && now + Volatile.Read(ref _idleTtlMs) < Volatile.Read(ref _nextSweep))
            {
                _sweepWake.Writer.TryWrite(0);
            }
        }
    }

    /// <summary>
    /// One line of what the relay holds and has carried.
    /// </summary>
    public string Snapshot()
    {
        var top = new List<string>();
        foreach (var entry in _entries.OrderByDescending(pair => pair.Value.Bytes).Take(TopHosts))
        {
            top.Add($"{entry.Key} {Word(entry.Value.Verdict)} {entry.Value.Bytes / 1024}K");
        }

        return $"relay: {Interlocked.Read(ref _served)}/{Interlocked.Read(ref _accepted)} served, "
            + $"{Interlocked.Read(ref _blocked)} blocked, {Interlocked.Read(ref _refused)} refused, "
            + $"{Bytes / 1024} KiB, {_entries.Count} held of {_rules} in the rules, "
            + $"{Interlocked.Read(ref _released)} released"
            + $", apps [{string.Join(' ', _owners.Keys)}]; top: {string.Join(", ", top)}";
    }

    /// <summary>
    /// Connections closed unanswered since the previous call: another process, or no hand-over.
    /// </summary>
    public long TakeStrangers() => Interlocked.Exchange(ref _strangers, 0);

    /// <summary>
    /// What the relay holds right now, busiest first. The head runs in another process, so this is rendered
    /// whole rather than queried, and each rate is what its destination carried since the previous snapshot.
    /// </summary>
    public SessionReport Sessions()
    {
        var now = Environment.TickCount64;
        var all = _entries.Values.ToList();
        var undecided = 0;
        var tunnel = 0;
        var direct = 0;
        var block = 0;
        foreach (var entry in all)
        {
            if (entry.Verdict == RouteVerdict.None)
            {
                undecided++;
            }

            switch (WayOf(entry))
            {
                case LiveSession.PathDirect:
                    direct++;
                    break;
                case LiveSession.PathBlock:
                    block++;
                    break;
                default:
                    tunnel++;
                    break;
            }
        }

        var rows = new List<LiveSession>();
        foreach (var entry in all.OrderByDescending(one => Volatile.Read(ref one.Bytes)).Take(SessionRows))
        {
            rows.Add(Row(entry, now));
        }

        return new SessionReport(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rows, all.Count, undecided, Bytes,
            tunnel, direct, block, _mode);
    }

    // One held destination as the head reads it: the address it goes to, the name that asked for it and why.
    private LiveSession Row(Entry entry, long now)
    {
        var bytes = Volatile.Read(ref entry.Bytes);
        var span = Math.Max(1, now - Volatile.Read(ref entry.ReportedAt));
        var bits = (bytes - Volatile.Read(ref entry.Reported)) * 8000 / span;
        var idle = (int)((now - Volatile.Read(ref entry.LastTouch)) / 1000);
        Volatile.Write(ref entry.Reported, bytes);
        Volatile.Write(ref entry.ReportedAt, now);
        return new LiveSession(
            Where(entry),
            Word(entry.Verdict),
            bytes,
            bits,
            Volatile.Read(ref entry.Live),
            (int)((now - entry.Since) / 1000),
            idle,
            entry.App,
            IPAddress.TryParse(entry.Host, out _) ? string.Empty : entry.Host,
            WayOf(entry),
            ReasonOf(entry),
            (int)Math.Max((Volatile.Read(ref _idleTtlMs) / 1000) - idle, 0));
    }

    // The address the destination is actually opened at; the name stands in until one answered.
    private static string Where(Entry entry)
    {
        var addresses = entry.Addresses;
        if (addresses.Count == 0)
        {
            return entry.Host;
        }

        return addresses[Volatile.Read(ref entry.Preferred) % addresses.Count].ToString();
    }

    // Where the destination goes once the application rules have had their say.
    private string WayOf(Entry entry)
    {
        return Effective(entry.Verdict, entry.App) switch
        {
            RouteVerdict.Direct => LiveSession.PathDirect,
            RouteVerdict.Block => LiveSession.PathBlock,
            _ => LiveSession.PathTunnel,
        };
    }

    // What settled the destination: the application it belongs to first, then a name rule, then a range.
    private string ReasonOf(Entry entry)
    {
        if (entry.App.Length > 0 && _apps.Contains(entry.App))
        {
            return LiveSession.ReasonApp;
        }

        if (ByName(entry.Host) != RouteVerdict.None)
        {
            return LiveSession.ReasonName;
        }

        if (entry.Verdict != RouteVerdict.None)
        {
            return LiveSession.ReasonRange;
        }

        return LiveSession.ReasonNone;
    }

    private static string Word(RouteVerdict verdict)
    {
        return verdict switch
        {
            RouteVerdict.Block => "block",
            RouteVerdict.Direct => "direct",
            RouteVerdict.Proxy => "proxy",
            _ => LiveSession.Undecided,
        };
    }

    // Turns a destination into an action: an application the list names rides the tunnel whatever the rules say of
    // the destination, a rule that decided sends everyone else, and the tunnel flag says where the rest belongs.
    private RouteVerdict Effective(RouteVerdict verdict, string app)
    {
        if (app.Length > 0 && _apps.Contains(app))
        {
            return RouteVerdict.Proxy;
        }

        return verdict != RouteVerdict.None ? verdict : _undecided;
    }

    private async Task AcceptAsync(Socket listener, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                var client = await listener.AcceptAsync(ct).ConfigureAwait(false);
                Hold(client);
                Interlocked.Increment(ref _accepted);
                _ = Task.Run(() => ServeAsync(client, ct), ct);
            }
            catch (System.OperationCanceledException)
            {
                return;
            }
            catch (ObjectDisposedException)
            {
                return;
            }
            catch (SocketException ex)
            {
                _logError("accept failed", ex);
            }
        }
    }

    // Takes the stream the engine hands over, decides the destination, opens it the way the verdict says and passes
    // the bytes both ways.
    private async Task ServeAsync(Socket client, CancellationToken ct)
    {
        var target = default(Socket);
        var entry = default(Entry);
        try
        {
            if (!FromSelf(client))
            {
                Interlocked.Increment(ref _strangers);
                return;
            }

            client.NoDelay = true;
            var request = await ReadRequestAsync(client, ct).ConfigureAwait(false);
            if (request is null)
            {
                Interlocked.Increment(ref _strangers);
                return;
            }

            entry = Touch(request.Host);
            var app = NoteOwner(entry, request);
            if (Effective(entry.Verdict, app) == RouteVerdict.Block)
            {
                Interlocked.Increment(ref _blocked);
                // The stream names the address behind the blocked name, so a datagram to it is refused as well.
                if (!string.Equals(entry.Host, request.Destination.Address.ToString(), StringComparison.Ordinal))
                {
                    _refuse?.Invoke(request.Destination.Address);
                }

                return;
            }

            target = await ConnectAsync(entry, request.Port, app, ct).ConfigureAwait(false);
            if (target is null)
            {
                Interlocked.Increment(ref _refused);
                return;
            }

            Interlocked.Increment(ref _served);
            // The bytes that named the destination belong to the stream and go on to it.
            if (request.Head.Length > 0)
            {
                await target.SendAsync(request.Head, SocketFlags.None, ct).ConfigureAwait(false);
                Count(entry, request.Head.Length);
            }

            await Task.WhenAll(
                PumpAsync(client, target, entry, ct),
                PumpAsync(target, client, entry, ct)).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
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
            _logError("relay failed", ex);
        }
        finally
        {
            if (entry is not null)
            {
                Release(entry);
            }

            Close(target);
            Close(client);
        }
    }

    // Whether the connection comes from this application: its engine is the only one that hands streams over.
    private bool FromSelf(Socket client)
    {
        return client.RemoteEndPoint is IPEndPoint peer
            && client.LocalEndPoint is IPEndPoint end
            && RelayAdmission.FromSelf(_caller(peer, end), _self);
    }

    // Copies one direction until end of stream and half-closes the far side.
    private async Task PumpAsync(Socket from, Socket to, Entry entry, CancellationToken ct)
    {
        try
        {
            await StreamPump.RunAsync(from, to, BufferSize, CountEvery, carried => Count(entry, carried),
                _pumpBuffers, ct).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException)
        {
        }
        catch (SocketException)
        {
        }
        catch (ObjectDisposedException)
        {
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

    private async Task<Socket?> ConnectAsync(
        Entry entry,
        int port,
        string app,
        CancellationToken ct)
    {
        var addresses = entry.Addresses;
        var cached = addresses.Count > 0;
        if (!cached)
        {
            addresses = await ResolveAsync(entry, addresses, ct).ConfigureAwait(false);
        }

        var attempted = Array.Empty<IPAddress>();
        var first = await TryAddressesAsync(entry, port, app, addresses, attempted, ct).ConfigureAwait(false);
        if (!cached || entry.Literal || !first.Exhausted || ct.IsCancellationRequested || _cts.IsCancellationRequested)
        {
            return first.Socket;
        }

        var updated = await ResolveAsync(entry, addresses, ct).ConfigureAwait(false);
        var retry = await TryAddressesAsync(entry, port, app, updated, addresses, ct).ConfigureAwait(false);
        if (retry.Socket is not null)
        {
            _log("relay: connected after refreshing DNS");
        }

        return retry.Socket;
    }

    private async Task<(Socket? Socket, bool Exhausted)> TryAddressesAsync(
        Entry entry,
        int port,
        string app,
        IReadOnlyList<IPAddress> addresses,
        IReadOnlyList<IPAddress> attempted,
        CancellationToken ct)
    {
        var preferred = Volatile.Read(ref entry.Preferred);
        var exhausted = addresses.Count > 0;
        for (var step = 0; step < addresses.Count; step++)
        {
            if (ct.IsCancellationRequested || _cts.IsCancellationRequested)
            {
                return (null, false);
            }

            var index = (preferred + step) % addresses.Count;
            var address = addresses[index];
            if (attempted.Contains(address))
            {
                continue;
            }

            var verdict = Classify(entry.ByName, address);
            var way = Effective(verdict, app);
            if (way == RouteVerdict.Block)
            {
                entry.Verdict = RouteVerdict.Block;
                return (null, false);
            }

            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            Hold(socket);
            if (way == RouteVerdict.Direct)
            {
                var handle = socket.Handle.ToInt32();
                _protect(handle);
            }

            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(ConnectTimeoutMs);
            try
            {
                var endpoint = new IPEndPoint(address, port);
                await socket.ConnectAsync(endpoint, timeout.Token).ConfigureAwait(false);
                if (ReferenceEquals(addresses, entry.Addresses))
                {
                    entry.Verdict = verdict;
                    Volatile.Write(ref entry.Preferred, index);
                }

                return (socket, false);
            }
            catch (SocketException ex)
            {
                exhausted &= ex.SocketErrorCode is SocketError.ConnectionRefused or SocketError.TimedOut
                    or SocketError.HostUnreachable or SocketError.HostDown or SocketError.NetworkUnreachable
                    or SocketError.ConnectionReset or SocketError.ConnectionAborted;
            }
            catch (OperationCanceledException) when (timeout.IsCancellationRequested)
            {
                exhausted &= !ct.IsCancellationRequested;
            }
            catch (Exception ex)
            {
                exhausted = false;
                _logError("connect failed", ex);
            }

            Close(socket);
        }

        return (null, exhausted);
    }

    // Shares a DNS lookup across concurrent connections.
    private async Task<IReadOnlyList<IPAddress>> ResolveAsync(
        Entry entry,
        IReadOnlyList<IPAddress> previous,
        CancellationToken ct)
    {
        try
        {
            await entry.Lookup.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var current = entry.Addresses;
                if (!ReferenceEquals(current, previous))
                {
                    return current;
                }

                var resolved = await _resolve(entry.Host, ct).ConfigureAwait(false);
                var addresses = new List<IPAddress>(resolved.Length);
                foreach (var address in resolved)
                {
                    if (address.AddressFamily == AddressFamily.InterNetwork && !addresses.Contains(address))
                    {
                        addresses.Add(address);
                    }
                }

                entry.Addresses = addresses;
                return addresses;
            }
            finally
            {
                entry.Lookup.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return [];
        }
        catch (Exception ex)
        {
            _logError("name resolution failed", ex);
            return [];
        }
    }

    // A name that already decided keeps its verdict; an address only decides what the name left open, by the one set
    // of the list that holds it.
    private RouteVerdict Classify(RouteVerdict byName, IPAddress address)
    {
        if (byName != RouteVerdict.None)
        {
            return byName;
        }

        if (!GeoIpRanges.TryToNumeric(address, out var value))
        {
            return RouteVerdict.None;
        }

        if (_blockRanges.Contains(value))
        {
            return RouteVerdict.Block;
        }

        if (_directRanges.Contains(value))
        {
            return RouteVerdict.Direct;
        }

        return _proxyRanges.Contains(value) ? RouteVerdict.Proxy : RouteVerdict.None;
    }

    private RouteVerdict ByName(string host) => _names.Verdict(host);

    // Takes the entry a destination holds, deciding it on first contact and extending its life on every later one.
    private Entry Touch(string host)
    {
        while (true)
        {
            var entry = _entries.GetOrAdd(host, static (name, relay) => relay.Decide(name), this);
            lock (entry)
            {
                if (!_entries.TryGetValue(host, out var current) || !ReferenceEquals(entry, current))
                {
                    continue;
                }

                Volatile.Write(ref entry.LastTouch, Environment.TickCount64);
                Interlocked.Increment(ref entry.Live);
                return entry;
            }
        }
    }

    // Decides a destination met for the first time.
    private Entry Decide(string host)
    {
        var started = Environment.TickCount64;
        var byName = ByName(host);
        var fresh = new Entry(host, byName) { LastTouch = started, Since = started, ReportedAt = started };
        _log($"relay: {host} -> {Word(fresh.Verdict)}");
        return fresh;
    }

    private void Count(Entry entry, int bytes)
    {
        if (bytes == 0)
        {
            return;
        }

        Interlocked.Add(ref entry.Bytes, bytes);
        Volatile.Write(ref entry.LastTouch, Environment.TickCount64);
    }

    /// <summary>
    /// Sets the idle window a destination is held for.
    /// </summary>
    public void SetTtl(int seconds)
    {
        Volatile.Write(ref _idleTtlMs, Math.Max(1, seconds) * 1000L);
        _sweepWake.Writer.TryWrite(0);
    }

    // Keeps what a dropped destination carried in the total.
    private void Retire(Entry entry)
    {
        var bytes = Volatile.Read(ref entry.Bytes);
        Interlocked.Add(ref _retired, bytes);
        entry.Lookup.Dispose();
    }

    private async Task SweepAsync(CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                _sweepWake.Reader.TryRead(out _);
                Volatile.Write(ref _nextSweep, long.MaxValue);
                var idleTtlMs = Volatile.Read(ref _idleTtlMs);
                var now = Environment.TickCount64;
                var next = long.MaxValue;
                foreach (var pair in _entries)
                {
                    var entry = pair.Value;
                    lock (entry)
                    {
                        if (entry.Live > 0)
                        {
                            continue;
                        }

                        var expires = Volatile.Read(ref entry.LastTouch) + idleTtlMs;
                        if (expires > now)
                        {
                            next = Math.Min(next, expires);
                        }
                        else if (_entries.TryRemove(pair))
                        {
                            Retire(entry);
                            Interlocked.Increment(ref _released);
                            _log($"relay: {pair.Key} released after {idleTtlMs / 1000} s idle");
                        }
                    }
                }

                TrimEntries();
                Volatile.Write(ref _nextSweep, next);
                if (next == long.MaxValue)
                {
                    await _sweepWake.Reader.ReadAsync(ct).ConfigureAwait(false);
                    continue;
                }

                using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var delay = TimeSpan.FromMilliseconds(Math.Max(0, next - Environment.TickCount64));
                wake.CancelAfter(delay);
                try
                {
                    await _sweepWake.Reader.ReadAsync(wake.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private void TrimEntries()
    {
        var excess = _entries.Count - MaxEntries;
        if (excess <= 0)
        {
            return;
        }

        foreach (var pair in _entries.OrderBy(item => Volatile.Read(ref item.Value.LastTouch)).Take(excess))
        {
            var entry = pair.Value;
            lock (entry)
            {
                if (entry.Live == 0 && _entries.TryRemove(pair))
                {
                    Retire(entry);
                }
            }
        }
    }

    // Names the application behind a loopback connection. While the list names applications the answer places every
    // destination, so it is asked per connection: two applications share a destination and only the owner says which
    // this one is. A list without applications takes the name for the display alone and asks once, because every
    // answer costs two round trips into the system.
    private string NoteOwner(Entry entry, Request request)
    {
        if (_owner is null || (entry.App.Length > 0 && _apps.Count == 0))
        {
            return entry.App;
        }

        var name = _owner(request.Source, request.Destination);
        if (name is null)
        {
            return entry.App;
        }

        if (entry.App.Length == 0)
        {
            entry.App = name;
        }

        if (_owners.TryAdd(name, 0))
        {
            _log($"relay: {name} -> {entry.Host}");
        }

        return name;
    }

    // Keeps the socket where teardown can reach it.
    private void Hold(Socket socket)
    {
        _open.TryAdd(socket, 0);
    }

    // Closes a socket the exchange is done with.
    private void Close(Socket? socket)
    {
        if (socket is null)
        {
            return;
        }

        _open.TryRemove(socket, out _);
        socket.Dispose();
    }

    // Closes what is still open with a reset: a graceful close waits for an acknowledgement the tun no longer carries,
    // and the socket then stays with the kernel for good.
    private void Drop()
    {
        var count = 0;
        foreach (var pair in _open)
        {
            _open.TryRemove(pair.Key, out _);
            try
            {
                pair.Key.LingerState = new LingerOption(true, 0);
            }
            catch (Exception)
            {
            }

            try
            {
                pair.Key.Dispose();
                count++;
            }
            catch (Exception)
            {
            }
        }

        if (count > 0)
        {
            _log($"relay: {count} connection(s) reset on teardown");
        }
    }

    // Reads the stream the engine handed over ahead of its first bytes; null when the connection opens with anything
    // else.
    private static async Task<Request?> ReadRequestAsync(Socket client, CancellationToken ct)
    {
        var head = ArrayPool<byte>.Shared.Rent(HeadLimit);
        try
        {
            var opening = await ReadAtLeastAsync(client, head, RelayAdmission.HeadLength, ct).ConfigureAwait(false);
            return RelayAdmission.HandsOver(head.AsSpan(0, opening))
                ? await ReadStreamAsync(client, head, ct).ConfigureAwait(false)
                : null;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(head);
        }
    }

    // Reads a stream handed over by the tun: the header names the pair it was opened for, the bytes after it usually
    // name the destination as well.
    private static async Task<Request> ReadStreamAsync(Socket client, byte[] head, CancellationToken ct)
    {
        var source = new IPEndPoint(new IPAddress(head[4..8]), BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(8)));
        var destination = new IPEndPoint(new IPAddress(head[10..14]), BinaryPrimitives.ReadUInt16BigEndian(head.AsSpan(14)));
        var first = await ReadFirstAsync(client, head, ct).ConfigureAwait(false);
        var name = StreamName.From(head.AsSpan(0, first)) ?? destination.Address.ToString();
        return new Request(name, destination.Port, first > 0 ? head[..first] : [], source, destination);
    }

    // The bytes the client opens the stream with; one that waits for the server to speak first carries none.
    private static async Task<int> ReadFirstAsync(Socket client, byte[] buffer, CancellationToken ct)
    {
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        wait.CancelAfter(FirstBytesMs);
        try
        {
            var read = await client.ReceiveAsync(buffer.AsMemory(0, HeadLimit), SocketFlags.None, wait.Token).ConfigureAwait(false);
            return Math.Max(read, 0);
        }
        catch (System.OperationCanceledException)
        {
            return 0;
        }
        catch (SocketException)
        {
            return 0;
        }
    }

    // Reads the opening bytes, or fewer when the client stopped sending.
    private static async Task<int> ReadAtLeastAsync(Socket client, byte[] buffer, int size, CancellationToken ct)
    {
        var used = 0;
        while (used < size)
        {
            var read = await client.ReceiveAsync(buffer.AsMemory(used, size - used), SocketFlags.None, ct).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            used += read;
        }

        return used;
    }

    /// <summary>
    /// What one stream handed over asks for: the name it carries and the pair it was opened for.
    /// </summary>
    private sealed record Request(string Host, int Port, byte[] Head, IPEndPoint Source, IPEndPoint Destination);

    /// <summary>
    /// One destination the local proxy holds open, counted against the entry that decided it.
    /// </summary>
    private sealed class Lease(ProxyRelay relay, Entry entry, Socket socket) : IProxyLink
    {
        /// <inheritdoc/>
        public Socket Socket { get; } = socket;
        private int _disposed;

        /// <inheritdoc/>
        public void Count(int bytes)
        {
            relay.Count(entry, bytes);
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                relay.Release(entry);
                relay.Close(Socket);
            }
        }
    }

    /// <summary>
    /// What one destination decided and when it was last used.
    /// </summary>
    private sealed class Entry
    {
        /// <summary>
        /// ctor
        /// </summary>
        public Entry(string host, RouteVerdict byName)
        {
            Host = host;
            ByName = byName;
            Verdict = byName;
            if (IPAddress.TryParse(host, out var address))
            {
                Literal = true;
                Addresses = [address];
            }
        }

        public string Host { get; }
        public RouteVerdict ByName { get; }
        public bool Literal { get; }
        public SemaphoreSlim Lookup { get; } = new(1, 1);

        public RouteVerdict Verdict;
        public long LastTouch;
        public long Since;
        public long Bytes;
        public long Reported;
        public long ReportedAt;
        public int Live;
        public int Preferred;
        public string App = string.Empty;
        public volatile IReadOnlyList<IPAddress> Addresses = [];
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _listener?.Dispose();
        Drop();
        _cts.Dispose();
    }
}
