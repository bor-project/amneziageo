using System.Net;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class DomainTracker
{
    private const int ExpiryRetryMs = 5_000;
    private const int ZeroTtlWindowMs = 5_000;

    private readonly record struct Expiry(long At, string? Domain, string Ip) : IComparable<Expiry>
    {
        public int CompareTo(Expiry other)
        {
            var order = At.CompareTo(other.At);
            if (order != 0)
            {
                return order;
            }

            order = StringComparer.Ordinal.Compare(Domain, other.Domain);
            return order != 0 ? order : StringComparer.Ordinal.Compare(Ip, other.Ip);
        }
    }

    private readonly SemaphoreSlim _expiryChanged = new(0, 1);
    private readonly SortedSet<Expiry> _expiries = [];
    private readonly Dictionary<(string? Domain, string Ip), long> _expiryByAddress = [];

    /// <summary>
    /// Updates the idle window for routes already installed.
    /// </summary>
    public void SetTtl(int seconds)
    {
        var next = Math.Max(seconds, 0) * 1000L;
        lock (_lock)
        {
            if (_idleTtlMs == next)
            {
                return;
            }

            Volatile.Write(ref _idleTtlMs, next);
            ResetExpirationsLocked();
        }
    }

    private void ResetExpirationsLocked()
    {
        _expiries.Clear();
        _expiryByAddress.Clear();
        foreach (var (domain, addresses) in _current)
        {
            foreach (var (ip, time) in addresses)
            {
                var at = ExpiresAtLocked(time.Touched, app: false);
                AddExpiryLocked(new Expiry(at, domain, ip));
            }
        }

        foreach (var (ip, touched) in _appIps)
        {
            var at = ExpiresAtLocked(touched, app: true);
            AddExpiryLocked(new Expiry(at, null, ip));
        }

        SignalExpiryLocked();
    }

    // Keeps a zero-TTL route available for the first connection.
    private long ExpiresAtLocked(long touched, bool app)
    {
        var window = _idleTtlMs == 0 ? ZeroTtlWindowMs : _idleTtlMs;
        return touched + window + (app ? 1 : 0);
    }

    private long NextExpiryLocked()
    {
        return _expiries.Count == 0 ? long.MaxValue : _expiries.Min.At;
    }

    private void AddExpiryLocked(Expiry expiry)
    {
        _expiries.Add(expiry);
        _expiryByAddress.Add((expiry.Domain, expiry.Ip), expiry.At);
    }

    private void TouchExpiryLocked(string? domain, string ip, long touched)
    {
        var at = ExpiresAtLocked(touched, app: domain is null);
        var key = (domain, ip);
        var known = _expiryByAddress.TryGetValue(key, out var previous);
        if (known && previous >= at)
        {
            return;
        }

        var earliest = NextExpiryLocked();
        if (known)
        {
            DropExpiryLocked(new Expiry(previous, domain, ip));
        }

        AddExpiryLocked(new Expiry(at, domain, ip));
        if (NextExpiryLocked() != earliest)
        {
            SignalExpiryLocked();
        }
    }

    private void RemoveExpiryLocked(string? domain, string ip)
    {
        if (!_expiryByAddress.TryGetValue((domain, ip), out var at))
        {
            return;
        }

        var earliest = NextExpiryLocked();
        DropExpiryLocked(new Expiry(at, domain, ip));
        if (NextExpiryLocked() != earliest)
        {
            SignalExpiryLocked();
        }
    }

    private void DropExpiryLocked(Expiry expiry)
    {
        _expiries.Remove(expiry);
        _expiryByAddress.Remove((expiry.Domain, expiry.Ip));
    }

    private void SignalExpiryLocked()
    {
        if (_expiryChanged.CurrentCount == 0)
        {
            _expiryChanged.Release();
        }
    }

    private async Task FollowExpirationsAsync(CancellationToken ct)
    {
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var delay = Timeout.Infinite;
            lock (_lock)
            {
                var next = NextExpiryLocked();
                if (next != long.MaxValue)
                {
                    delay = (int)Math.Clamp(next - Environment.TickCount64, 0L, int.MaxValue);
                }
            }

            if (delay != 0)
            {
                await _expiryChanged.WaitAsync(delay, ct).ConfigureAwait(false);
                continue;
            }

            try
            {
                EvictIdle();
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "domain eviction failed for {Tunnel}", tunnelName);
                await _expiryChanged.WaitAsync(ExpiryRetryMs, ct).ConfigureAwait(false);
            }
        }
    }

    // Releases idle routes and allowed IPs.
    internal void EvictIdle()
    {
        var domains = 0;
        var apps = 0;
        var released = default(HashSet<string>);
        var stale = default(List<IPAddress>);
        lock (_lock)
        {
            var now = Environment.TickCount64;
            while (_expiries.Count > 0 && _expiries.Min.At <= now)
            {
                var entry = _expiries.Min;
                var (_, domain, ip) = entry;
                var app = domain is null;
                var touched = app ? _appIps[ip] : _current[domain!][ip].Touched;
                var last = LastTrafficLocked(ip, touched);
                var next = ExpiresAtLocked(last, app);
                if (next <= now && app && Remembered(ip))
                {
                    // Rechecks addresses retained by app memory.
                    next = now + Math.Clamp(_idleTtlMs / 5, ExpiryRetryMs, 30_000);
                }

                DropExpiryLocked(entry);
                if (next > now)
                {
                    AddExpiryLocked(entry with { At = next });
                    continue;
                }

                if (domain is null)
                {
                    _appIps.Remove(ip);
                    _udpIps.Remove(ip);
                    apps++;
                }
                else
                {
                    var addresses = _current[domain];
                    addresses.Remove(ip);
                    if (addresses.Count == 0)
                    {
                        _current.Remove(domain);
                        domains++;
                    }
                }

                (released ??= new HashSet<string>(StringComparer.Ordinal)).Add(ip);
            }

            if (released is not null)
            {
                foreach (var ip in released)
                {
                    if (!IsStillReferenced(ip, string.Empty))
                    {
                        (stale ??= []).Add(IPAddress.Parse(ip));
                    }
                }
            }
        }

        if (stale is null)
        {
            return;
        }

        WithdrawHosts(stale);
        logger.LogInformation("{Domains} domain(s) and {Apps} app destination(s) went unused; {Routes} route(s) removed, they return to the tunnel when used again",
            domains, apps, stale.Count);
    }
}