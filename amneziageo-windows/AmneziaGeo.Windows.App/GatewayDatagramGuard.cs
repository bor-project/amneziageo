using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class GatewayDatagramGuard
{
    internal const uint Hop = 0xac1f4802;
    private const int PendingLimit = 128;
    private const int SlowLimit = 512;
    private const int Burst = 64;
    private readonly Lock _gate = new();
    private readonly Dictionary<(uint Source, GatewayAdapter.Endpoint Destination), Growth> _flows = [];
    private readonly ILogger _logger;
    private long _hopDrops;
    private long _growthDrops;
    private long _nextReport;
    private long _reportedDrops;

    /// <summary>
    /// ctor
    /// </summary>
    public GatewayDatagramGuard(ILogger logger)
    {
        _logger = logger;
    }

    internal (long Hop, long Growth) Counters => (Interlocked.Read(ref _hopDrops), Interlocked.Read(ref _growthDrops));

    internal bool DropHop(uint destination)
    {
        if (destination != Hop)
        {
            return false;
        }

        Interlocked.Increment(ref _hopDrops);
        return true;
    }

    internal bool TryAdmit(uint source, GatewayAdapter.Endpoint destination)
    {
        var now = Environment.TickCount64;
        return TryAdmit(source, destination, now);
    }

    internal bool TryAdmit(uint source, GatewayAdapter.Endpoint destination, long now)
    {
        var key = (source, destination);
        var pending = 0;
        var dropped = 0L;
        lock (_gate)
        {
            if (!_flows.TryGetValue(key, out var growth))
            {
                growth = new Growth();
                _flows.Add(key, growth);
            }

            var elapsed = now - growth.Recent[growth.Next];
            growth.Recent[growth.Next] = now;
            growth.Next = (growth.Next + 1) % Burst;
            if ((growth.Pending < PendingLimit || elapsed >= 1000)
                && (growth.Pending < SlowLimit || elapsed >= 10_000))
            {
                growth.Pending++;
                return true;
            }

            var count = Interlocked.Increment(ref _growthDrops);
            if (now >= _nextReport)
            {
                pending = growth.Pending;
                dropped = count - _reportedDrops;
                _reportedDrops = count;
                _nextReport = now + 30_000;
            }
        }

        if (dropped != 0)
        {
            _logger.LogWarning("Gateway limited UDP growth with {Pending} pending flows and {Dropped} rejected flows", pending, dropped);
        }

        return false;
    }

    internal void Release(uint source, GatewayAdapter.Endpoint destination)
    {
        var key = (source, destination);
        lock (_gate)
        {
            if (_flows.TryGetValue(key, out var growth) && --growth.Pending == 0)
            {
                _flows.Remove(key);
            }
        }
    }

    private sealed class Growth
    {
        internal readonly long[] Recent = new long[Burst];
        internal int Pending;
        internal int Next;
    }
}
