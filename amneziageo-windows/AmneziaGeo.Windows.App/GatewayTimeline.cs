using System.Globalization;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal sealed record GatewaySession(int TunnelPid, int? AppPid, GatewaySnapshot? Gateway);

internal sealed record GatewaySnapshot(
    Guid Session,
    int Pid,
    DateTimeOffset StartedUtc,
    DateTimeOffset ObservedUtc,
    GatewayTrafficSnapshot Traffic,
    long? HopDrops,
    long? GrowthDrops,
    GatewayInterval[] Intervals);

internal sealed record GatewayInterval(
    DateTimeOffset EndUtc,
    long Milliseconds,
    double? CpuCorePercent,
    int Flows,
    long Created,
    long Released,
    long Sent,
    long Received,
    long Repeated);

[Flags]
internal enum GatewayAlert
{
    None = 0,
    Overload = 1,
    Loop = 2,
    GrowthLimited = 4,
    SocketLimit = 8,
    SendDenied = 16,
    RepeatedHop = 32
}

internal sealed class GatewayTimeline
{
    internal const string Prefix = "info gateway counters ";
    internal const int Capacity = 6;
    private const int RepeatedHopThreshold = 64;
    private const long CooldownMs = 60_000;
    private readonly Lock _sync = new();
    private readonly Queue<GatewayInterval> _intervals = new(Capacity);
    private readonly Guid _session = Guid.NewGuid();
    private readonly DateTimeOffset _started = DateTimeOffset.UtcNow;
    private readonly int _pid;
    private readonly GatewayTraffic _traffic;
    private long? _hop;
    private long? _growth;
    private long _lastHop;
    private long _lastGrowth;
    private long _lastTick;
    private double? _lastCpu = 0;
    private GatewayTrafficSnapshot _previous = new();
    private GatewayAlert _saved;
    private long _nextSave;

    /// <summary>
    /// ctor
    /// </summary>
    internal GatewayTimeline(
        int pid,
        GatewayTraffic traffic,
        long now)
    {
        _pid = pid;
        _traffic = traffic;
        _lastTick = now;
    }

    internal void ChildCounters(string line)
    {
        if (!line.StartsWith(Prefix, StringComparison.Ordinal))
        {
            return;
        }

        var values = line.AsSpan(Prefix.Length);
        const string separator = " limit=";
        var split = values.IndexOf(separator, StringComparison.Ordinal);
        if (!values.StartsWith("hop=", StringComparison.Ordinal) || split < 5)
        {
            return;
        }

        var left = values[4..split];
        var right = values[(split + separator.Length)..];
        if (!long.TryParse(left, NumberStyles.None, CultureInfo.InvariantCulture, out var hop)
            || !long.TryParse(right, NumberStyles.None, CultureInfo.InvariantCulture, out var growth))
        {
            return;
        }

        lock (_sync)
        {
            _hop = hop;
            _growth = growth;
        }
    }

    internal GatewaySnapshot Snapshot()
    {
        lock (_sync)
        {
            var traffic = _traffic.Snapshot();
            var intervals = _intervals.ToArray();
            return new GatewaySnapshot(_session, _pid, _started, DateTimeOffset.UtcNow, traffic, _hop, _growth, intervals);
        }
    }

    internal GatewayAlert Observe(
        long now,
        double? cpuMs,
        ProtectionIssue issue)
    {
        lock (_sync)
        {
            var current = _traffic.Snapshot();
            var elapsed = now - _lastTick;
            var alert = issue switch
            {
                ProtectionIssue.GatewayOverload => GatewayAlert.Overload,
                ProtectionIssue.GatewayLoop => GatewayAlert.Loop,
                _ => GatewayAlert.None
            };
            if (_growth > _lastGrowth)
            {
                alert |= GatewayAlert.GrowthLimited;
            }

            if (current.SocketLimits > _previous.SocketLimits)
            {
                alert |= GatewayAlert.SocketLimit;
            }

            if (current.AccessDenied > _previous.AccessDenied)
            {
                alert |= GatewayAlert.SendDenied;
            }

            var own = (_hop ?? 0) - _lastHop + current.OwnAddress - _previous.OwnAddress;
            if (own >= RepeatedHopThreshold && elapsed is > 0 and <= 15_000)
            {
                alert |= GatewayAlert.RepeatedHop;
            }

            if (elapsed > 0)
            {
                var spent = cpuMs - _lastCpu;
                var cpu = spent >= 0 ? 100 * spent / elapsed : null;
                var interval = new GatewayInterval(
                    DateTimeOffset.UtcNow,
                    elapsed,
                    cpu,
                    current.Current,
                    current.Created - _previous.Created,
                    current.Released - _previous.Released,
                    current.SentPackets - _previous.SentPackets,
                    current.ReceivedPackets - _previous.ReceivedPackets,
                    current.RepeatSends - _previous.RepeatSends);
                if (_intervals.Count == Capacity)
                {
                    _intervals.Dequeue();
                }

                _intervals.Enqueue(interval);
                _lastTick = now;
                _lastCpu = cpuMs;
                _previous = current;
                _lastGrowth = _growth ?? 0;
                _lastHop = _hop ?? 0;
            }

            if (alert == GatewayAlert.None || (now < _nextSave && (_saved & alert) == alert))
            {
                return GatewayAlert.None;
            }

            if (now >= _nextSave)
            {
                _saved = GatewayAlert.None;
                _nextSave = now + CooldownMs;
            }

            _saved |= alert;
            return alert;
        }
    }
}
