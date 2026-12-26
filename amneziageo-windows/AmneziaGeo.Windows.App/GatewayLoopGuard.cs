using System.Collections.Concurrent;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class GatewayLoopGuard
{
    private readonly IPAddress _adapter;
    private readonly IPAddress _hop;
    private const int MinimumReturns = 3;
    private const long MinimumSpanMs = 1000;
    private const long MaximumGapMs = 5000;
    private const long RecoveryMs = 10000;
    private readonly object _sync = new();
    private long _first;
    private long _last;
    private int _returns;
    private bool _recurring;
    internal Func<long> Clock { get; init; } = static () => Environment.TickCount64;
    private readonly ILogger _logger;
    private readonly ConcurrentDictionary<(ProtocolType, int), Func<IPEndPoint, bool>> _sockets = new();
    private uint _index;
    private long _nextReport;
    private long _drops;

    /// <summary>
    /// ctor
    /// </summary>
    public GatewayLoopGuard(
        IPAddress adapter,
        IPAddress hop,
        ILogger logger)
    {
        _adapter = adapter;
        _hop = hop;
        _logger = logger;
    }

    public void SetInterface(uint index) => Volatile.Write(ref _index, index);

    public void Reset()
    {
        SetInterface(0);
        _sockets.Clear();
        lock (_sync)
        {
            _returns = 0;
            _recurring = false;
        }
    }

    internal bool IsOwnAddress(IPAddress address)
    {
        var target = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return _adapter.Equals(target) || _hop.Equals(target);
    }

    public bool CanOpen(IPAddress destination, uint pin)
    {
        var address = destination.IsIPv4MappedToIPv6 ? destination.MapToIPv4() : destination;
        if (_hop.Equals(address) || HotspotNames.Covers(address))
        {
            RecordDrop("reserved destination");
            return false;
        }

        if (pin != 0 && pin == Volatile.Read(ref _index))
        {
            RecordDrop("explicit gateway binding");
            return false;
        }

        return true;
    }

    public bool HasRecurringReturns()
    {
        lock (_sync)
        {
            var now = Clock();
            return _recurring && now - _last < RecoveryMs;
        }
    }

    public bool IsReturn(
        ProtocolType protocol,
        IPEndPoint? source,
        IPAddress? address,
        int port)
    {
        if (source is null || address is null || !_adapter.Equals(source.Address))
        {
            return false;
        }

        var key = (protocol, source.Port);
        var destination = new IPEndPoint(address, port);
        lock (_sync)
        {
            if (!_sockets.TryGetValue(key, out var matches) || !matches(destination))
            {
                return false;
            }

            var now = Clock();
            var gap = now - _last;
            if (_returns == 0 || gap >= RecoveryMs || (!_recurring && gap > MaximumGapMs))
            {
                _first = now;
                _returns = 0;
                _recurring = false;
            }

            _last = now;
            if (_returns < MinimumReturns)
            {
                _returns++;
            }

            _recurring |= _returns >= MinimumReturns && now - _first >= MinimumSpanMs;
        }

        RecordDrop("return from live socket");
        return true;
    }

    public IDisposable Track(Socket socket, Func<IPEndPoint, bool> matches)
    {
        var local = (IPEndPoint)socket.LocalEndPoint!;
        var key = (socket.ProtocolType, local.Port);
        _sockets[key] = matches;
        return new Registration(this, key, matches);
    }

    internal void RecordDrop(string reason)
    {
        Interlocked.Increment(ref _drops);
        var now = Environment.TickCount64;
        var next = Interlocked.Read(ref _nextReport);
        var deadline = now + 30_000;
        if (now >= next && Interlocked.CompareExchange(ref _nextReport, deadline, next) == next)
        {
            var count = Interlocked.Exchange(ref _drops, 0);
            _logger.LogWarning("Gateway withheld {Count} requests, last reason: {Reason}", count, reason);
        }
    }

    private sealed class Registration : IDisposable
    {
        private readonly GatewayLoopGuard _guard;
        private readonly KeyValuePair<(ProtocolType, int), Func<IPEndPoint, bool>> _entry;

        /// <summary>
        /// ctor
        /// </summary>
        public Registration(
            GatewayLoopGuard guard,
            (ProtocolType, int) key,
            Func<IPEndPoint, bool> matches)
        {
            _guard = guard;
            _entry = new(key, matches);
        }

        public void Dispose()
        {
            _guard._sockets.TryRemove(_entry);
        }
    }
}
