using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Tracks routes and allowed IPs for names in the active rules.
/// </summary>
internal sealed partial class DomainTracker(
    IStateStore store,
    ITunnelRoutes routes,
    ITunnelAllowedIps uapi,
    ILogger<DomainTracker> logger,
    string tunnelName,
    string peerPublicKey,
    IReadOnlyList<string> staticRoutes,
    IReadOnlyList<string> listRoutes,
    int routeTtlSeconds,
    bool stripV6,
    RoutingCache? routing = null,
    SynSentReset? synReset = null)
{
    private readonly object _lock = new();
    private IReadOnlyList<string> _services = [];

    private readonly record struct AddressTime(
        DateTimeOffset ResolvedAt,
        long Touched,
        DateTimeOffset? LastUsedAt = null);

    private readonly Dictionary<string, Dictionary<string, AddressTime>> _current = [];

    // App-discovered remote IPs, unioned into allowed-ips so the watcher and DNS path share one authority. Each
    // carries its last contact and ages on the same idle window as a name: an address nobody talks to is reclaimed
    // whatever put it here.
    private readonly Dictionary<string, long> _appIps = [];

    // The app-discovered addresses the all-UDP mode brought; the rest came with a matched app.
    private readonly HashSet<string> _udpIps = [];

    // App-promotion hint cache (non-authoritative): learned name->IPs and its reverse index, plus the set of
    // app-promoted domains. Feeds route-before-answer for a matched app's repeat domains; stale entries are
    // harmless (at worst one dead /32), so these are NOT mirrored on Add/Replace/Remove eviction.
    private readonly Dictionary<string, HashSet<string>> _nameToIps = [];
    private readonly Dictionary<string, HashSet<string>> _ipToNames = [];
    private readonly HashSet<string> _promotedApps = new(StringComparer.Ordinal);
    private const int MaxLearnedIps = 8192;

    // All static geoip CIDRs advertised in allowed-ips: list ranges + connect infrastructure (tunnel-DNS /32s).
    private readonly HashSet<string> _staticRoutes = new(staticRoutes, StringComparer.Ordinal);

    // The reconcilable subset: ranges that came from the routing list. Only these are removed when a list drops
    // them - infrastructure routes (in _staticRoutes but not here, e.g. the tunnel resolver /32s) are never touched.
    private readonly HashSet<string> _listRoutes = new(stripV6 ? listRoutes.Where(c => !c.Contains(':')) : listRoutes, StringComparer.Ordinal);

    private long _idleTtlMs = Math.Max(routeTtlSeconds, 0) * 1000L;
    // Sweep cadence follows the window: a short lifetime is checked more often so it is actually honoured.
    private int _evictIntervalMs = EvictInterval(routeTtlSeconds);

    private static int EvictInterval(int seconds)
    {
        return (int)Math.Clamp(Math.Max(seconds, 0) * 1000L / 5, 5_000, 30_000);
    }

    /// <summary>
    /// Applies an idle window to the domains already tracked; the next sweep drops whatever it now covers.
    /// </summary>
    public void SetTtl(int seconds)
    {
        Volatile.Write(ref _idleTtlMs, Math.Max(seconds, 0) * 1000L);
        Volatile.Write(ref _evictIntervalMs, EvictInterval(seconds));
    }

    private bool _listApplied;
    private uint? _interfaceIndex;

    // The routing list currently projected onto this tunnel; tags persisted rows so a list's cached resolutions
    // are cleaned when the list is removed (domain_ips.list_id). Read/written under _lock. 0 = none/unknown.
    private long _activeListId;

    // Serialises this tunnel's resolution writes so a later change never lands in the DB before an earlier one.
    private readonly object _persistLock = new();
    private Task _persistTail = Task.CompletedTask;

    private readonly TaskCompletionSource _warmStart = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Signals the end of the initial route restore.
    /// </summary>
    public Task WarmStartCompleted => _warmStart.Task;

    /// <summary>
    /// Whether any tracked domain still holds this address.
    /// </summary>
    public bool Holds(IPAddress address)
    {
        var text = address.ToString();
        lock (_lock)
        {
            foreach (var pair in _current)
            {
                if (pair.Value.ContainsKey(text))
                {
                    return true;
                }
            }

            return false;
        }
    }

    /// <summary>
    /// Domains tracked right now, each with the addresses whose routes are installed for it.
    /// </summary>
    public IReadOnlyList<(string Domain, IReadOnlyList<string> Ips, int IdleSeconds, int TtlSeconds)> Snapshot()
    {
        var now = Environment.TickCount64;
        var ttl = (int)(Volatile.Read(ref _idleTtlMs) / 1000);
        lock (_lock)
        {
            var result = new List<(string, IReadOnlyList<string>, int, int)>(_current.Count);
            foreach (var pair in _current)
            {
                var addresses = pair.Value;
                var touched = addresses.Values.Max(time => time.Touched);
                var contact = routing?.LastContact(addresses.Keys) ?? touched;
                var last = Math.Max(touched, contact);
                var seconds = (now - last) / 1000;
                var idle = (int)Math.Clamp(seconds, 0, ttl);
                result.Add((pair.Key, [.. addresses.Keys], idle, ttl));
            }

            return result;
        }
    }

    private void PersistLocked(string host, long listId)
    {
        var addresses = _current[host].Select(pair => (pair.Key, pair.Value.ResolvedAt)).ToArray();
        EnqueuePersist(() => store.SaveRoutingAnswersAsync(tunnelName, host, addresses, listId));
    }

    /// <summary>
    /// True when a domain's resolution is already known.
    /// </summary>
    public bool IsTracked(string domain)
    {
        var key = domain.TrimEnd('.').ToLowerInvariant();
        lock (_lock)
        {
            return _current.ContainsKey(key);
        }
    }

    /// <summary>
    /// Returns the IPv4 routes held for this domain.
    /// </summary>
    public IReadOnlyList<string>? KnownIps(string domain)
    {
        var key = domain.TrimEnd('.').ToLowerInvariant();
        lock (_lock)
        {
            if (!_current.TryGetValue(key, out var set))
            {
                return null;
            }

            var v4 = set.Keys.Where(ip => !ip.Contains(':')).ToList();
            var now = Environment.TickCount64;
            var usedAt = DateTimeOffset.UtcNow;
            foreach (var ip in v4)
            {
                set[ip] = set[ip] with { Touched = now, LastUsedAt = usedAt };
            }

            return v4.Count > 0 ? v4 : null;
        }
    }

    /// <summary>
    /// Applies a domain's freshly resolved IPs additively (first resolution and accumulation of a domain's
    /// multiple live IPs): unions them with the cache and routes only the new ones. A previously routed IP is
    /// never dropped here, so a partial or transient answer cannot blackhole a working address. Eviction of a
    /// stale IP happens only via <see cref="Replace"/> (re-resolve) or <see cref="Remove"/> (left the lists).
    /// With <paramref name="late"/> the connections that left before the new routes are reset.
    /// </summary>
    public void Add(string domain, IReadOnlyList<string> ips, bool late = false)
    {
        var addedCidrs = new List<string>();
        lock (_lock)
        {
            var index = EnsureIndex();
            if (index is null)
            {
                logger.LogDebug("{Domain}: the tunnel adapter is not ready, so its addresses were left outside the tunnel", domain);
                return;
            }

            var key = domain.TrimEnd('.').ToLowerInvariant();
            // IPv4-only tunnel: never route IPv6 (no transit).
            var effective = stripV6 ? ips.Where(ip => !ip.Contains(':')) : ips;
            _current.TryGetValue(key, out var tracked);
            tracked ??= [];

            var added = new HashSet<string>();
            foreach (var ip in effective)
            {
                if (tracked.ContainsKey(ip) || added.Contains(ip))
                {
                    continue;
                }

                var parsed = IPAddress.Parse(ip);
                if (KeptOffTunnel(parsed))
                {
                    continue;
                }

                // Record the IP only once its /32 route is actually installed, so routes, allowed-ips and
                // _current never drift - a failed route must not leave a routeless allowed-ip behind.
                if (routes.AddTunnelRoute(parsed, index.Value))
                {
                    added.Add(ip);
                    addedCidrs.Add(Cidr(parsed));
                }
                else
                {
                    logger.LogDebug("{Domain}: no route could be added for {Ip}, so that address stays outside the tunnel", domain, ip);
                }
            }

            if (added.Count == 0)
            {
                logger.LogTrace("{Domain}: already in the tunnel, nothing new to add", domain);
                return;
            }

            var time = new AddressTime(DateTimeOffset.UtcNow, Environment.TickCount64);
            foreach (var ip in ips)
            {
                if (added.Contains(ip) || (!late && tracked.ContainsKey(ip)))
                {
                    tracked[ip] = time;
                }
            }

            _current[key] = tracked;
            var union = tracked.Keys;

            logger.LogInformation("{Domain}: {Added} new address(es) now go through the tunnel, {Total} in total ({Ips})",
                key, added.Count, union.Count, Brief(union));
            if (RouteLog.Enabled)
            {
                RouteLog.Note($"resolve {key} -> [{string.Join(",", union)}] (+{addedCidrs.Count} route(s))");
            }

            PersistLocked(key, _activeListId);
        }

        // Advertise off-lock: the UAPI pipe round-trip must not block concurrent resolves.
        // Route-before-answer still holds - the caller waits here before serving, just not while holding _lock.
        uapi.AddAllowedIps(tunnelName, peerPublicKey, addedCidrs);
        Adopt(addedCidrs);
        if (late)
        {
            Reset(addedCidrs, established: true);
        }
    }

    // Hands the routed addresses to the cache as its own, so the two never install or reclaim the same address.
    private void Adopt(IReadOnlyList<string> cidrs)
    {
        if (routing is not null && Hosts(cidrs) is { Count: > 0 } addresses)
        {
            routing.Adopt(addresses);
        }
    }

    // Returns evicted addresses to the cache and to the flow tracker, so a later contact decides and routes them
    // again instead of being skipped as already handled.
    private void Forget(IReadOnlyList<string> cidrs)
    {
        if (Hosts(cidrs) is not { Count: > 0 } addresses)
        {
            return;
        }

        routing?.Forget(addresses);
        if (_onForgotten is { } sink)
        {
            sink([.. addresses.Select(address => address.ToString())]);
        }
    }

    // Drops the flow tracker's record of a destination it already handled.
    private volatile Action<IReadOnlyList<string>>? _onForgotten;

    // Reports destinations a matched app reached, so they are remembered and routed before it asks again.
    private volatile Action<IReadOnlyList<string>>? _onAppDestinations;

    // Tells whether an address is one the app memory holds; such an address is never reclaimed for being idle.
    private volatile Func<string, bool>? _remembered;

    // Aborts the half-open connections that left before these routes existed: their source address was chosen
    // without the route and cannot be changed, so the app has to open them again.
    private void Reset(IReadOnlyList<string> cidrs, bool established = false)
    {
        if (synReset is not null && Hosts(cidrs) is { Count: > 0 } addresses)
        {
            synReset.Abort(addresses, established);
        }
    }

    /// <summary>
    /// Attaches the sink told which destinations a matched app reached.
    /// </summary>
    public void SetAppDestinationSink(Action<IReadOnlyList<string>> sink)
    {
        _onAppDestinations = sink;
    }

    /// <summary>
    /// Attaches the sink told which destinations were released, so their dedupe records go with them.
    /// </summary>
    public void SetForgetSink(Action<IReadOnlyList<string>> sink)
    {
        _onForgotten = sink;
    }

    /// <summary>
    /// Attaches the test that says whether an app destination is remembered; without it such an address ages on the
    /// ordinary idle clock like any other.
    /// </summary>
    public void SetAppMemoryCheck(Func<string, bool> check)
    {
        _remembered = check;
    }

    private static List<IPAddress> Hosts(IReadOnlyList<string> cidrs)
    {
        var addresses = new List<IPAddress>(cidrs.Count);
        foreach (var cidr in cidrs)
        {
            var slash = cidr.IndexOf('/');
            if (slash > 0 && IPAddress.TryParse(cidr[..slash], out var parsed))
            {
                addresses.Add(parsed);
            }
        }

        return addresses;
    }

    /// <summary>
    /// Replaces routes for address families present in the new DNS answer.
    /// </summary>
    public void Replace(string domain, IReadOnlyList<string> ips)
    {
        var addedCidrs = new List<string>();
        var staleCidrs = new List<string>();
        lock (_lock)
        {
            var index = EnsureIndex();
            if (index is null)
            {
                return;
            }

            var key = domain.TrimEnd('.').ToLowerInvariant();
            var effective = new HashSet<string>(stripV6 ? ips.Where(ip => !ip.Contains(':')) : ips);
            if (effective.Count == 0)
            {
                return; // a failed/empty re-resolve must not blank a live domain
            }

            _current.TryGetValue(key, out var old);
            old ??= [];

            // Only families present in the fresh answer are eligible for eviction.
            var answerHasV4 = effective.Any(ip => !ip.Contains(':'));
            var answerHasV6 = effective.Any(ip => ip.Contains(':'));

            // Install routes for genuinely new IPs; keep only those whose /32 actually installed. Collect the
            // added CIDRs so the engine gets only the delta, not a rebuild of the whole set.
            var next = new Dictionary<string, AddressTime>(StringComparer.Ordinal);
            var time = new AddressTime(DateTimeOffset.UtcNow, Environment.TickCount64);
            foreach (var ip in effective)
            {
                if (old.ContainsKey(ip))
                {
                    next[ip] = time;
                    continue;
                }

                var parsed = IPAddress.Parse(ip);
                if (KeptOffTunnel(parsed))
                {
                    continue;
                }

                if (routes.AddTunnelRoute(parsed, index.Value))
                {
                    next[ip] = time;
                    addedCidrs.Add(Cidr(parsed));
                }
            }

            // Carry over old IPs of a family the answer did not cover, so a v4-only refresh keeps v6 routes.
            foreach (var (ip, previous) in old)
            {
                var isV6 = ip.Contains(':');
                if ((isV6 && !answerHasV6) || (!isV6 && !answerHasV4))
                {
                    next[ip] = previous;
                }
            }

            if (next.Count == 0)
            {
                return;
            }

            _current[key] = next;
            PersistLocked(key, _activeListId);
            if (addedCidrs.Count == 0 && next.Count == old.Count)
            {
                return;
            }

            // Evict old IPs that dropped out and are no longer referenced by any other domain or the app set.
            List<IPAddress>? stale = null;
            foreach (var ip in old.Keys)
            {
                if (next.ContainsKey(ip))
                {
                    continue;
                }

                if (!IsStillReferenced(ip, key))
                {
                    (stale ??= []).Add(IPAddress.Parse(ip));
                }
            }

            if (stale is not null)
            {
                routes.RemoveTunnelRoutes(stale, index.Value);
                staleCidrs.AddRange(stale.Select(Cidr));
            }

            logger.LogDebug("{Domain}: refreshed, {Total} address(es) in the tunnel, {Evicted} old one(s) dropped ({Ips})",
                key, next.Count, stale?.Count ?? 0, Brief(next.Keys));
            if (RouteLog.Enabled)
            {
                RouteLog.Note($"re-resolve {key} -> [{string.Join(",", next.Keys)}] (evicted {stale?.Count ?? 0})");
            }
        }

        // Advertise the delta off-lock (O(new)); evictions already dropped their OS routes, and the pipe round-trip
        // must not block concurrent resolves.
        uapi.AddAllowedIps(tunnelName, peerPublicKey, addedCidrs);
        // Withdraw the evicted ones too: their routes are gone, and an allowed-ip left behind keeps accepting
        // inbound packets from that address for the rest of the session.
        uapi.QueueRemoveAllowedIps(tunnelName, peerPublicKey, staleCidrs);
        Adopt(addedCidrs);
        Forget(staleCidrs);
    }

    /// <summary>
    /// Snapshot of the currently tracked domain keys (used by list-update reconciliation to find
    /// domains that no longer match any routing rule).
    /// </summary>
    public IReadOnlyList<string> TrackedHosts()
    {
        lock (_lock)
        {
            return [.. _current.Keys];
        }
    }

    /// <summary>
    /// Drops a domain that left the routing lists: removes its /32 routes and allowed-ips (keeping IPs
    /// still referenced by another domain or the app set) and forgets its cached resolution.
    /// </summary>
    public void Remove(string domain)
    {
        var staleCidrs = new List<string>();
        lock (_lock)
        {
            var key = domain.TrimEnd('.').ToLowerInvariant();
            if (!_current.TryGetValue(key, out var ips))
            {
                return;
            }

            // Compute stale before dropping the key; IsStillReferenced already excludes this domain.
            List<IPAddress>? stale = null;
            foreach (var ip in ips.Keys)
            {
                if (!IsStillReferenced(ip, key))
                {
                    (stale ??= []).Add(IPAddress.Parse(ip));
                }
            }

            _current.Remove(key);

            // Forget the persisted resolution too (domain left the routing lists).
            EnqueuePersist(() => store.DeleteDomainResolutionAsync(tunnelName, key));

            var index = EnsureIndex();
            if (index is not null && stale is not null)
            {
                routes.RemoveTunnelRoutes(stale, index.Value);
                staleCidrs.AddRange(stale.Select(Cidr));
            }

            logger.LogInformation("{Domain}: removed {Count} route(s) from this tunnel", key, stale?.Count ?? 0);
            if (RouteLog.Enabled)
            {
                RouteLog.Note($"untrack {key} (-{stale?.Count ?? 0} route(s))");
            }
        }

        // Off-lock, and withdrawn from the engine too: a name that left the lists must not keep an advertisement.
        uapi.QueueRemoveAllowedIps(tunnelName, peerPublicKey, staleCidrs);
        Forget(staleCidrs);
    }

    internal Task PendingWrites()
    {
        lock (_persistLock)
        {
            return _persistTail;
        }
    }

    private void EnqueuePersist(Func<Task> op)
    {
        lock (_persistLock)
        {
            _persistTail = _persistTail.ContinueWith(
                async _ =>
                {
                    try
                    {
                        await op().ConfigureAwait(false);
                    }
                    catch (Exception ex)
                    {
                        logger.LogDebug(ex, "persist domain resolution failed for {Tunnel}", tunnelName);
                    }
                },
                CancellationToken.None,
                TaskContinuationOptions.None,
                TaskScheduler.Default).Unwrap();
        }
    }

    /// <summary>
    /// Restores current domain routes and expires idle entries.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        try
        {
            while (routes.FindTunnelIndex(tunnelName) is null)
            {
                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            try
            {
                var listId = await store.GetActiveRoutingListIdAsync(tunnelName, ct).ConfigureAwait(false) ?? 0;
                lock (_lock)
                {
                    if (!_listApplied)
                    {
                        _activeListId = listId;
                    }
                }

                await RestoreNamesAsync(listId, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Unable to restore known addresses for {Tunnel}", tunnelName);
            }

            _warmStart.TrySetResult();
            while (true)
            {
                var interval = Volatile.Read(ref _evictIntervalMs);
                await Task.Delay(interval, ct).ConfigureAwait(false);
                try
                {
                    EvictIdle();
                }
                catch (Exception ex)
                {
                    logger.LogDebug(ex, "domain eviction failed for {Tunnel}", tunnelName);
                }
            }
        }
        catch (OperationCanceledException)
        {
            // Release the warm-start waiter so any awaiter never hangs.
            _warmStart.TrySetResult();
        }
        catch (Exception ex)
        {
            _warmStart.TrySetResult();
            logger.LogError(ex, "domain tracker for {Tunnel} stopped", tunnelName);
        }
    }

    // Releases idle routes and allowed IPs.
    internal void EvictIdle()
    {
        var now = Environment.TickCount64;
        var idleTtlMs = Volatile.Read(ref _idleTtlMs);
        var domains = new List<string>();
        var apps = new List<string>();
        var released = new HashSet<string>(StringComparer.Ordinal);
        List<IPAddress>? stale = null;
        lock (_lock)
        {
            foreach (var (domain, addresses) in _current)
            {
                foreach (var (ip, time) in addresses)
                {
                    if (now - time.Touched < idleTtlMs)
                    {
                        continue;
                    }

                    var last = LastTrafficLocked(ip, time.Touched);
                    if (now - last >= idleTtlMs)
                    {
                        addresses.Remove(ip);
                        released.Add(ip);
                    }
                }

                if (addresses.Count == 0)
                {
                    domains.Add(domain);
                }
            }

            foreach (var domain in domains)
            {
                _current.Remove(domain);
            }

            // An app destination ages like a name: its clock is the traffic to it, whatever routed it here. A
            // remembered one is exempt - the app dials it by address, so the attempt that would earn the route back
            // is the very attempt that loses its answer.
            foreach (var pair in _appIps)
            {
                if (now - LastTrafficLocked(pair.Key, pair.Value) > idleTtlMs && !Remembered(pair.Key))
                {
                    apps.Add(pair.Key);
                }
            }

            foreach (var ip in apps)
            {
                _appIps.Remove(ip);
                _udpIps.Remove(ip);
                released.Add(ip);
            }

            foreach (var ip in released)
            {
                if (!IsStillReferenced(ip, string.Empty))
                {
                    (stale ??= []).Add(IPAddress.Parse(ip));
                }
            }
        }

        if (stale is null)
        {
            return;
        }

        WithdrawHosts(stale);
        logger.LogInformation("{Domains} domain(s) and {Apps} app destination(s) went unused; {Routes} route(s) removed, they return to the tunnel when used again",
            domains.Count, apps.Count, stale.Count);
    }

    internal bool IsLocal(IPAddress address)
    {
        return routing?.IsLocal(address) == true;
    }

    internal void ReleaseLocalAppIps()
    {
        if (routing is null)
        {
            return;
        }

        var stale = new List<IPAddress>();
        lock (_lock)
        {
            foreach (var ip in _appIps.Keys)
            {
                if (!IPAddress.TryParse(ip, out var address) || !routing.IsLocal(address))
                {
                    continue;
                }

                _appIps.Remove(ip);
                _udpIps.Remove(ip);
                var cidr = Cidr(address);
                if (!_staticRoutes.Contains(cidr) && !IsStillReferenced(ip, string.Empty))
                {
                    stale.Add(address);
                }
            }
        }

        if (stale.Count > 0)
        {
            WithdrawHosts(stale);
        }
    }

    private void WithdrawHosts(List<IPAddress> stale)
    {
        var index = EnsureIndex();
        if (index is not null)
        {
            routes.RemoveTunnelRoutes(stale, index.Value);
        }

        var staleCidrs = stale.Select(Cidr).ToList();
        uapi.QueueRemoveAllowedIps(tunnelName, peerPublicKey, staleCidrs);
        Forget(staleCidrs);
    }

    // Last traffic to a single address, as the routing cache saw it; without it an app destination would age on the
    // moment it was routed and leave in the middle of a live transfer.
    private long LastTrafficLocked(string ip, long routed)
    {
        return routing?.LastContact([ip]) is { } contact ? Math.Max(routed, contact) : routed;
    }

    // Whether the app memory holds this address.
    private bool Remembered(string ip)
    {
        if (_remembered is not { } check)
        {
            return false;
        }

        try
        {
            return check(ip);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "the remembered app destinations could not be consulted for {Ip}", ip);
            return false;
        }
    }

    /// <summary>
    /// Updates the static routes and the active list.
    /// </summary>
    public void ApplyList(ActiveRoutingListMaterialization current, IReadOnlyList<string>? standing)
    {
        lock (_lock)
        {
            if (standing is not null)
            {
                ReconcileStaticRoutes(standing);
            }

            if (_activeListId != current.ListId)
            {
                _learned.Clear();
                _ipToNames.Clear();
                _nameToIps.Clear();
            }

            _activeListId = current.ListId;
            _listApplied = true;
        }
    }

    /// <summary>
    /// Addresses routed into the tunnel for a matched app or for all-UDP: whether the mode brought each, and the
    /// seconds since its last contact.
    /// </summary>
    public Dictionary<string, (bool Datagrams, int IdleSeconds)> AppRoutes()
    {
        var now = Environment.TickCount64;
        lock (_lock)
        {
            var routes = new Dictionary<string, (bool Datagrams, int IdleSeconds)>(_appIps.Count, StringComparer.Ordinal);
            foreach (var pair in _appIps)
            {
                routes[pair.Key] = (_udpIps.Contains(pair.Key), (int)Math.Max((now - pair.Value) / 1000, 0));
            }

            return routes;
        }
    }

    /// <summary>
    /// Routes per-app discovered remote IPs through the tunnel; only newly seen IPs install a route. Datagrams
    /// marks the ones the all-UDP mode brought.
    /// </summary>
    public bool UpdateAppIps(IReadOnlyList<string> ips, bool datagrams = false)
    {
        List<string> addedCidrs;
        bool allHandled;
        lock (_lock)
        {
            (allHandled, addedCidrs) = RouteAppIpsLocked(ips, datagrams);
        }

        // Advertise off-lock so the pipe round-trip never blocks the DNS resolver on _lock.
        uapi.AddAllowedIps(tunnelName, peerPublicKey, addedCidrs);
        Adopt(addedCidrs);
        Reset(addedCidrs);
        return allHandled;
    }

    // Installs /32(/128) routes for app IPs; assumes _lock held. Returns the CIDRs whose routes were installed so
    // the caller advertises them to the engine OFF-lock, plus whether every input IP was handled (else caller retries).
    private (bool AllHandled, List<string> AddedCidrs) RouteAppIpsLocked(
        IEnumerable<string> ips,
        bool datagrams = false,
        List<string>? remotes = null)
    {
        var addedCidrs = new List<string>();
        var index = EnsureIndex();
        if (index is null)
        {
            return (false, addedCidrs); // adapter not up; caller retries
        }

        var allHandled = true;
        var now = Environment.TickCount64;
        foreach (var ip in ips)
        {
            // v4-only tunnel: never route IPv6.
            if (stripV6 && ip.Contains(':'))
            {
                continue;
            }

            if (_appIps.ContainsKey(ip))
            {
                remotes?.Add(ip);
                _appIps[ip] = now;
                if (!datagrams)
                {
                    _udpIps.Remove(ip);
                }

                continue;
            }

            var parsed = IPAddress.Parse(ip);
            if (IsLocal(parsed))
            {
                continue;
            }

            remotes?.Add(ip);
            // Bound the set so a chatty app cannot grow it without limit.
            if (_appIps.Count >= 8192)
            {
                allHandled = false; // not recorded; caller retries
                break;
            }

            if (KeptOffTunnel(parsed))
            {
                continue;
            }

            var ok = routes.AddTunnelRoute(parsed, index.Value);
            if (ok)
            {
                _appIps[ip] = now;
                if (datagrams)
                {
                    _udpIps.Add(ip);
                }

                addedCidrs.Add(Cidr(parsed));
                logger.LogTrace("{Ip}: routed into the tunnel for a matched app", ip);
            }
            else
            {
                allHandled = false; // route add failed; caller retries
                logger.LogDebug("{Ip}: no route could be added for a matched app; this connection leaves directly, will retry", ip);
            }
        }

        return (allHandled, addedCidrs);
    }

    public void ClearAppPromotions()
    {
        lock (_lock)
        {
            _promotedApps.Clear();
        }
    }

    /// <summary>
    /// Records a real DNS resolution into the app-promotion hint cache (name->IPs + reverse index). When the
    /// name is already app-promoted, its IPs are routed immediately so a promoted app domain's fresh sibling
    /// CDN IPs are born tunnel-side (route-before-answer).
    /// </summary>
    public void NoteResolution(string name, IReadOnlyList<string> ips)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        var addedCidrs = new List<string>();
        lock (_lock)
        {
            // Bound the hint cache; wholesale clear mirrors the DNS cache eviction pattern.
            if (_ipToNames.Count >= MaxLearnedIps)
            {
                _ipToNames.Clear();
                _nameToIps.Clear();
                _learned.Clear();
                _promotedApps.Clear();
            }

            RememberAnswer(key, ips);
            var fwd = _nameToIps.TryGetValue(key, out var f) ? f : (_nameToIps[key] = new(StringComparer.Ordinal));
            foreach (var ip in ips)
            {
                fwd.Add(ip);
                var rev = _ipToNames.TryGetValue(ip, out var r) ? r : (_ipToNames[ip] = new(StringComparer.Ordinal));
                rev.Add(key);
            }

            if (_promotedApps.Contains(key))
            {
                addedCidrs = RouteAppIpsLocked(ips).AddedCidrs;
            }
        }

        // Advertise off-lock (empty no-op unless the domain is app-promoted).
        uapi.AddAllowedIps(tunnelName, peerPublicKey, addedCidrs);
        Adopt(addedCidrs);
    }

    /// <summary>
    /// Names a resolution answered with this address, newest run's knowledge only. Lets a rule by name reach an
    /// address that is already held, without the name being asked again.
    /// </summary>
    public IReadOnlyList<string> NamesOf(string ip)
    {
        lock (_lock)
        {
            return _ipToNames.TryGetValue(ip, out var names) ? [.. names] : [];
        }
    }

    /// <summary>
    /// Raised when an app's traffic promotes a domain, so its later queries resolve through the tunnel resolver
    /// instead of the local one.
    /// </summary>
    public event Action<string>? DomainPromoted;

    /// <summary>
    /// Matched apps touched remote IPs: routes those destinations, promotes the domains they resolved to so future
    /// resolutions route before the answer, and routes each promoted domain's remaining addresses. One lock and one
    /// advertisement for the whole batch. Returns false when an IP was left unrouted, so the caller retries.
    /// </summary>
    public bool NoteAppRemotes(IReadOnlyList<string> ips)
    {
        var addedCidrs = default(List<string>);
        var promoted = default(List<string>);
        var remotes = new List<string>(ips.Count);
        var allHandled = false;
        lock (_lock)
        {
            (allHandled, addedCidrs) = RouteAppIpsLocked(ips, remotes: remotes);
            foreach (var ip in remotes)
            {
                // Promote only from an IP mapped to a single known domain: a shared anycast edge (Cloudflare) would
                // otherwise promote unrelated sites that merely share it, routing their process-agnostic traffic too.
                if (!_ipToNames.TryGetValue(ip, out var names) || names.Count != 1)
                {
                    continue;
                }

                var name = Single(names);
                if (!_promotedApps.Add(name))
                {
                    continue;
                }

                logger.LogInformation("{Name}: recognised as a domain of a tunneled app (seen at {Ip}); its addresses now go through the tunnel", name, ip);
                (promoted ??= []).Add(name);

                // The domain's other addresses serve the same app, and a CDN hands them out in rotation: route them
                // now, or the app's next attempt picks a sibling that has no route yet and leaves the tunnel.
                if (_nameToIps.TryGetValue(name, out var siblings))
                {
                    var (siblingsHandled, siblingCidrs) = RouteAppIpsLocked(siblings);
                    allHandled &= siblingsHandled;
                    addedCidrs.AddRange(siblingCidrs);
                }
            }
        }

        // Advertise off-lock: the pipe round-trip must not hold the resolve path.
        uapi.AddAllowedIps(tunnelName, peerPublicKey, addedCidrs);
        Adopt(addedCidrs);
        Reset(addedCidrs);
        if (promoted is not null)
        {
            foreach (var name in promoted)
            {
                DomainPromoted?.Invoke(name);
            }
        }

        if (remotes.Count > 0)
        {
            _onAppDestinations?.Invoke(remotes);
        }

        return allHandled;
    }

    // The element of a one-item set.
    private static string Single(HashSet<string> set)
    {
        foreach (var item in set)
        {
            return item;
        }

        return string.Empty;
    }

    // Проверяет, остались ли другие владельцы маршрута.
    private bool IsStillReferenced(string ip, string excludeKey)
    {
        var prefix = ip.Contains(':') ? 128 : 32;
        var route = $"{ip}/{prefix}";
        if (_listRoutes.Contains(route) || _services.Contains(route) || _appIps.ContainsKey(ip))
        {
            return true;
        }

        foreach (var (k, set) in _current)
        {
            if (k != excludeKey && set.ContainsKey(ip))
            {
                return true;
            }
        }

        return false;
    }

    // /32 for IPv4, /128 for IPv6; single source of truth for the prefix.
    // A destination the cache classified as Direct or Block must not be pulled into the tunnel: the cache owns that
    // decision, and two host routes on different interfaces would be settled by metric instead of by the rules.
    private bool KeptOffTunnel(IPAddress address)
    {
        // A name answering with a stub or an application talking to the machine itself or to a group would
        // otherwise leave a route and a range of the engine nothing ever goes through.
        if (SpecialAddresses.Holds(address))
        {
            logger.LogDebug("{Address}: kept out of the tunnel, no packet goes to it through a tunnel", address);
            return true;
        }

        if (routing is null)
        {
            return false;
        }

        var verdict = routing.Classify(address);
        if (verdict is not (RouteVerdict.Direct or RouteVerdict.Block))
        {
            return false;
        }

        logger.LogDebug("{Address}: kept out of the tunnel, the routing rules classify it as {Verdict}", address, verdict);
        return true;
    }

    // First few addresses, so a CDN answer of twenty does not fill the line.
    private static string Brief(IReadOnlyCollection<string> ips)
    {
        const int shown = 4;
        return ips.Count <= shown ? string.Join(", ", ips) : string.Join(", ", ips.Take(shown)) + $", +{ips.Count - shown} more";
    }

    private static string Cidr(IPAddress ip)
    {
        var prefix = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        return $"{ip}/{prefix}";
    }

    public void SetServices(IReadOnlyList<string> routesInUse)
    {
        lock (_lock)
        {
            foreach (var old in _services)
            {
                if (!_listRoutes.Contains(old))
                {
                    _staticRoutes.Remove(old);
                }
            }

            _services = routesInUse;
            _staticRoutes.UnionWith(routesInUse);
        }
    }

    public bool KeepsRoute(string route)
    {
        lock (_lock)
        {
            if (_listRoutes.Contains(route))
            {
                return true;
            }

            var slash = route.IndexOf('/');
            var ip = slash < 0 ? route : route[..slash];
            return _appIps.ContainsKey(ip) || _current.Values.Any(set => set.ContainsKey(ip));
        }
    }

    public bool PrepareRanges(IReadOnlyList<string> freshRoutes)
    {
        lock (_lock)
        {
            var added = freshRoutes.Where(cidr => !stripV6 || !cidr.Contains(':'))
                .Except(_listRoutes, StringComparer.Ordinal).ToList();
            if (added.Count == 0)
            {
                return true;
            }

            var index = EnsureIndex();
            if (index is null)
            {
                return false;
            }

            uapi.FlushWithdrawals();
            if (!uapi.AddAllowedIps(tunnelName, peerPublicKey, added))
            {
                return false;
            }

            var rejected = new List<string>();
            foreach (var cidr in added)
            {
                if (!_services.Contains(cidr) && !routes.AddTunnelCidr(cidr, index.Value))
                {
                    if (!RetainedHost(cidr))
                    {
                        rejected.Add(cidr);
                    }

                    continue;
                }

                _staticRoutes.Add(cidr);
                _listRoutes.Add(cidr);
            }

            if (rejected.Count > 0)
            {
                uapi.RemoveAllowedIps(tunnelName, peerPublicKey, rejected);
            }

            return added.All(_listRoutes.Contains);
        }
    }

    private bool RetainedHost(string cidr)
    {
        var host = cidr.EndsWith("/32", StringComparison.Ordinal) || cidr.EndsWith("/128", StringComparison.Ordinal);
        return host && KeepsRoute(cidr);
    }

    private void ReconcileStaticRoutes(IReadOnlyList<string> freshRoutes)
    {
        lock (_lock)
        {
            if (!PrepareRanges(freshRoutes))
            {
                throw new InvalidOperationException("The new tunnel ranges could not be installed.");
            }

            var removed = _listRoutes.Except(freshRoutes, StringComparer.Ordinal).ToList();
            if (removed.Count == 0)
            {
                return;
            }

            var index = EnsureIndex();
            if (index is null)
            {
                throw new InvalidOperationException("The tunnel adapter is unavailable.");
            }

            var withdrawn = new List<string>();
            foreach (var cidr in removed)
            {
                _listRoutes.Remove(cidr);
                if (_services.Contains(cidr))
                {
                    continue;
                }

                _staticRoutes.Remove(cidr);
                if (RetainedHost(cidr))
                {
                    continue;
                }

                routes.RemoveTunnelCidr(cidr, index.Value);
                withdrawn.Add(cidr);
            }

            if (!uapi.RemoveAllowedIps(tunnelName, peerPublicKey, withdrawn))
            {
                logger.LogWarning("{Name}: the engine did not withdraw {Count} obsolete allowed IPs", tunnelName, withdrawn.Count);
            }
        }
    }

    private uint? EnsureIndex()
    {
        _interfaceIndex ??= routes.FindTunnelIndex(tunnelName);
        return _interfaceIndex;
    }
}
