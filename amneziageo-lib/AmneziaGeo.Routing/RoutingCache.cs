using System.Collections.Concurrent;
using System.Collections.Frozen;
using System.Net;
using System.Threading.Channels;
using AmneziaGeo.Decl;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Routing;

/// <summary>
/// What a verdict asks the system for once the mode is taken into account.
/// </summary>
public enum RoutePlan
{
    /// <summary>
    /// Nothing: the destination already follows the right default.
    /// </summary>
    None,

    /// <summary>
    /// A firewall permit out the physical path.
    /// </summary>
    Permit,

    /// <summary>
    /// A permit plus a host route out the physical path.
    /// </summary>
    Bypass,

    /// <summary>
    /// A firewall drop for this one address.
    /// </summary>
    Drop,

    /// <summary>
    /// A host route into the tunnel plus its advertisement to the peer.
    /// </summary>
    Tunnel,

    /// <summary>
    /// Installed by the domain tracker; the cache tracks the contact and touches nothing.
    /// </summary>
    External,
}

/// <summary>
/// Classifies destinations against the routing lists and installs a bypass route for those that need one, reclaiming
/// it once idle. One entry per address carries both the verdict and what the verdict installed, so a repeat
/// destination costs a single dictionary hit.
/// </summary>
public sealed class RoutingCache
{
    private const int ScanIntervalMs = 5_000;
    // Upper bound on scans between reclaims; a short idle window reclaims more often so it is actually honoured.
    private const int MaxScansPerSweep = 12;
    // Reclaim in slices: dropping hundreds of filters at once is the storm this design exists to avoid.
    private const int SweepBatch = 64;
    // Entries holding system resources; past this an address follows the default route instead.
    private const int MaxApplied = 8192;
    // Entries overall. A verdict without resources costs a dictionary slot, so it gets a wider ceiling.
    private const int MaxEntries = 65536;
    // Entries the idle window never takes: the hottest destinations by last use, kept across a reconnect and a
    // restart so what the machine actually talks to stays decided.
    public const int HotEntries = 2048;
    // How often the hottest entries are written out while the cache runs.
    private const int PersistIntervalMs = 60_000;
    // Restored destinations installed in one go before the thread is given back.
    private const int WarmBatch = 128;

    private sealed class Entry
    {
        public IPAddress Address = IPAddress.Any;
        public uint Numeric;
        public RouteVerdict Verdict;
        public RoutePlan Plan;
        public long LastTouch;
        public bool Routed;
        public bool Tunneled;
        public bool ByApp;
        public bool DirectApplication;
        // Settled by a name, not by the ranges: a range covering the address must not take it back.
        public bool ByName;
        public uint InterfaceIndex;
        public ulong FilterOut;
        public ulong FilterIn;
        public int Generation;
        // Rule set the verdict was taken under.
        public int Rules;
        // Whether the permit of the address covers datagrams.
        public bool Datagrams;
    }

    // Swapped as one immutable set, so a live rule edit never leaves a half-applied mix. The generation tells an
    // entry decided under an older set from one already decided under this one.
    private sealed record RuleSet(
        GeoIpRanges Proxy,
        GeoIpRanges Direct,
        GeoIpRanges Block,
        FrozenSet<uint> Hosts,
        int Generation);

    private sealed record MemoryBinding(IRouteMemory Memory, int Generation);

    // A dropped destination, the image it belonged to and whether the packet was a datagram, as reported by the
    // firewall.
    private readonly record struct Reported(uint Address, string? App, bool Datagram);

    // Destinations reported from a caller that must not block - the firewall's own event thread. Bounded and
    // drop-on-full: a flood of drops to one address repeats, so losing a report costs a retransmit, not a route.
    private readonly Channel<Reported> _reported = Channel.CreateBounded<Reported>(
        new BoundedChannelOptions(4096) { FullMode = BoundedChannelFullMode.DropWrite, SingleReader = true });

    private readonly ConcurrentDictionary<uint, Entry> _entries = new();
    // Addresses the cache neither installs nor reclaims: the tunnel resolver, routed as infrastructure at bring-up.
    // Its route must outlive every idle window - the agent's own queries to it are not attributed to any process,
    // so nothing here would ever refresh it and a sweep would take the tunnel's DNS down with it.
    private GeoIpRanges _pinned;
    // The tunnel adapter's own addresses, which a packet never leaves this machine for.
    private FrozenSet<uint> _own = FrozenSet<uint>.Empty;
    // Connected networks kept off application routes.
    private GeoIpRanges _local = GeoIpRanges.Build([]);
    private IReadOnlyList<string> _pinnedRoutes;
    private readonly IRouteApplier _applier;
    private readonly ILiveDestinations _live;
    private readonly bool _split;
    private volatile bool _carriesDefault;
    // The direct ranges of a full tunnel stand in the routes of the machine.
    private readonly bool _directStanding;
    private long _idleTtlMs;
    private int _scansPerSweep;
    private readonly ILogger<RoutingCache> _logger;
    // Tells whether a dropped image belongs to the app rules; its destinations then take the tunnel.
    private Func<string, bool>? _appMatch;
    // Tells whether an adopted address is still held by a tracked domain.
    private Func<IPAddress, bool>? _adopted;
    // Takes the destination of a dropped datagram into the tunnel where every datagram rides it.
    private Func<IPAddress, bool>? _datagrams;
    private Func<IPAddress, bool>? _rangeOwnedElsewhere;
    private RuleSet _rules;

    public void SetRangeOwnerCheck(Func<IPAddress, bool> check)
    {
        Volatile.Write(ref _rangeOwnedElsewhere, check);
    }

    private bool RangeOwnedElsewhere(Entry entry)
    {
        if (entry.ByApp || entry.ByName)
        {
            return false;
        }

        var check = Volatile.Read(ref _rangeOwnedElsewhere);
        return check?.Invoke(entry.Address) == true;
    }
    private int _size;
    private SemaphoreSlim? _firstEntry;
    private int _applied;
    private int _installed;
    private int _reclaimed;
    private int _capacityWarned;
    // Entries this cache holds whatever the idle window says.
    private readonly int _hot;
    // Where the hottest entries are kept between sessions; absent until an agent hands one over.
    private readonly Lock _memoryGate = new();
    private readonly SemaphoreSlim _writing = new(1, 1);
    private MemoryBinding? _memory;
    private long _persistedAt;
    private MemoryBinding? _savedBinding;
    private HotRoute[] _savedRoutes = [];

    private readonly record struct HotRoute(
        long Touch,
        uint Address,
        RouteVerdict Verdict,
        bool ByName,
        bool ByApp);

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingCache(IRouteApplier applier, ILiveDestinations live, bool split, IReadOnlyList<string> proxy, IReadOnlyList<string> direct, IReadOnlyList<string> block, int ttlSeconds, ILogger<RoutingCache> logger, IReadOnlyCollection<string>? pinned = null, bool carriesDefault = true, int hot = HotEntries, bool directStanding = false)
    {
        _hot = Math.Clamp(hot, 0, MaxEntries);
        _applier = applier;
        _live = live;
        _split = split;
        _carriesDefault = carriesDefault;
        _directStanding = directStanding;
        SetTtl(ttlSeconds);
        _logger = logger;
        _rules = Build(proxy, direct, block, 0);
        _pinnedRoutes = pinned is null ? [] : [.. pinned];
        _pinned = pinned is null ? GeoIpRanges.Empty : GeoIpRanges.Build([.. pinned]);
        if (_pinned.Count > 0)
        {
            _logger.LogDebug("{Count} address range(s) are held outside the cache: their path through the tunnel is set up with the connection and stays for as long as it lasts", _pinned.Count);
        }
    }

    /// <summary>
    /// Idle window an entry survives without traffic, in seconds.
    /// </summary>
    public int TtlSeconds => (int)(Volatile.Read(ref _idleTtlMs) / 1000);

    /// <summary>
    /// Applies an idle window to the entries already held; the next sweep reclaims whatever it now covers.
    /// </summary>
    public void SetTtl(int seconds)
    {
        var idle = Math.Max(seconds, 0) * 1000L;
        Volatile.Write(ref _idleTtlMs, idle);
        Volatile.Write(ref _scansPerSweep, (int)Math.Clamp(idle / 5 / ScanIntervalMs, 1, MaxScansPerSweep));
    }

    /// <summary>
    /// Host routes currently installed.
    /// </summary>
    public int Active => Volatile.Read(ref _applied);

    /// <summary>
    /// Entries held, applied or verdict-only.
    /// </summary>
    public int Size => Volatile.Read(ref _size);

    /// <summary>
    /// Whether the tunnel carries only what the list names; everything else follows the physical path.
    /// </summary>
    public bool Split => _split;

    // Everything already rides this tunnel: a full tunnel whose default is its own.
    private bool CarriesEverything => !_split && _carriesDefault;

    /// <summary>
    /// Releases tunnel routes now covered by the default.
    /// </summary>
    public void Promote()
    {
        if (_split || _carriesDefault)
        {
            return;
        }

        _carriesDefault = true;
        var withdrawn = new List<IPAddress>();
        var filters = new List<(ulong Out, ulong In)>();
        var generation = _applier.Generation;
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            lock (entry)
            {
                if (entry.Plan != RoutePlan.Tunnel || entry.ByApp)
                {
                    continue;
                }

                var rules = Volatile.Read(ref _rules);
                if (Decide(rules, entry.Verdict, entry.Numeric) == RoutePlan.None)
                {
                    Release(entry, generation, filters, withdrawn);
                    entry.Plan = RoutePlan.None;
                }
            }
        }

        _applier.RemoveTunnel(withdrawn);
    }

    public void Demote()
    {
        _carriesDefault = false;
    }

    /// <summary>
    /// Ranges held outside the cache for the connection itself: resolver, tunnel network, inbound access.
    /// </summary>
    public IReadOnlyList<string> PinnedRoutes => Volatile.Read(ref _pinnedRoutes);

    /// <summary>
    /// Replaces the ranges held outside the cache and releases what it holds inside the new ones.
    /// </summary>
    public void Pin(IReadOnlyCollection<string> pinned)
    {
        if (new HashSet<string>(Volatile.Read(ref _pinnedRoutes), StringComparer.Ordinal).SetEquals(pinned))
        {
            return;
        }

        var ranges = GeoIpRanges.Build([.. pinned]);
        Volatile.Write(ref _pinnedRoutes, [.. pinned]);
        Volatile.Write(ref _pinned, ranges);
        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        var released = 0;
        foreach (var address in _entries.Keys)
        {
            if (!ranges.Contains(address) || !_entries.TryRemove(address, out var entry))
            {
                continue;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }

            released++;
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        _logger.LogInformation("{Count} address range(s) are now held outside the cache; {Released} destination(s) inside them were released from it", ranges.Count, released);
    }

    /// <summary>
    /// A held destination: its verdict, what that verdict installed, whether a name settled it, and the idle time
    /// left before reclaim.
    /// </summary>
    public sealed record Held(IPAddress Address, RouteVerdict Verdict, RoutePlan Plan, bool Routed, bool Adopted, bool ByName, bool ByApp, int IdleSeconds, int TtlSeconds);

    /// <summary>
    /// Destinations held right now, each with the time left on it.
    /// </summary>
    public IReadOnlyList<Held> Snapshot()
    {
        var now = Environment.TickCount64;
        var ttl = TtlSeconds;
        var result = new List<Held>();
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            var idle = (int)Math.Clamp((now - Volatile.Read(ref entry.LastTouch)) / 1000, 0, ttl);
            result.Add(new Held(entry.Address, entry.Verdict, entry.Plan, entry.Routed || entry.Tunneled,
                entry.Plan == RoutePlan.External, entry.ByName, entry.ByApp, idle, ttl));
        }

        return result;
    }

    /// <summary>
    /// Merged range counts, for logging.
    /// </summary>
    public (int Proxy, int Direct, int Block) RangeCounts
    {
        get
        {
            var rules = Volatile.Read(ref _rules);
            return (rules.Proxy.Count, rules.Direct.Count, rules.Block.Count);
        }
    }

    /// <summary>
    /// Whether any rule can match.
    /// </summary>
    public bool HasRules
    {
        get
        {
            var rules = Volatile.Read(ref _rules);
            return rules.Direct.Count > 0 || rules.Block.Count > 0 || rules.Proxy.Count > 0;
        }
    }

    /// <summary>
    /// Verdict for a host-order address, from the cache when already seen. Creates no entry.
    /// </summary>
    public RouteVerdict Classify(uint address)
    {
        if (_entries.TryGetValue(address, out var entry))
        {
            return entry.Verdict;
        }

        return Evaluate(Volatile.Read(ref _rules), address);
    }

    /// <summary>
    /// Verdict for an address; anything but IPv4 is unlisted - the rule sets are v4-only.
    /// </summary>
    public RouteVerdict Classify(IPAddress address)
    {
        return GeoIpRanges.TryToNumeric(address, out var value) ? Classify(value) : RouteVerdict.None;
    }

    /// <summary>
    /// Classifies an address using the current ranges alone.
    /// </summary>
    public RouteVerdict ClassifyRanges(IPAddress address)
    {
        if (!GeoIpRanges.TryToNumeric(address, out var value))
        {
            return RouteVerdict.None;
        }

        var rules = Volatile.Read(ref _rules);
        return Evaluate(rules, value);
    }

    /// <summary>
    /// Releases application routes to newly connected networks.
    /// </summary>
    public void Stand(IReadOnlyList<string> networks)
    {
        var local = GeoIpRanges.Build(networks);
        var previous = Interlocked.Exchange(ref _local, local);
        var oldRanges = previous.Spans;
        if (local.Count == 0 || local.Spans.SequenceEqual(oldRanges))
        {
            return;
        }

        var now = Environment.TickCount64;
        var rules = Volatile.Read(ref _rules);
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            if (!entry.ByApp || entry.Plan == RoutePlan.External || !local.Contains(pair.Key))
            {
                continue;
            }

            entry.ByApp = false;
            entry.DirectApplication = false;
            var verdict = entry.ByName ? entry.Verdict : Evaluate(rules, pair.Key);
            Reclassify(entry, verdict, now);
        }
    }

    /// <summary>
    /// Checks the connected IPv4 networks.
    /// </summary>
    public bool IsLocal(IPAddress address)
    {
        return GeoIpRanges.TryToNumeric(address, out var value) && Volatile.Read(ref _local).Contains(value);
    }

    /// <summary>
    /// Names the tunnel adapter's own addresses. A packet to one of them stays on this machine, so none earns a verdict,
    /// a route or a range of the engine; the system keeps the route to it.
    /// </summary>
    public void Spare(IEnumerable<IPAddress> own)
    {
        var numbers = new HashSet<uint>();
        foreach (var address in own)
        {
            if (GeoIpRanges.TryToNumeric(address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address, out var value))
            {
                numbers.Add(value);
            }
        }

        Volatile.Write(ref _own, numbers.ToFrozenSet());
    }

    /// <summary>
    /// Raised when an app rule alone decides where a destination goes, no range covering it: into the tunnel in a
    /// split, past a tunnel that carries everything. Nothing resolved to such an address, so this is the only
    /// moment it can be learned.
    /// </summary>
    public event Action<IPAddress>? AppDestination;

    /// <summary>
    /// Records contact with a destination and installs its bypass route on first sight. Called per DNS answer, per
    /// connect event and per table scan.
    /// </summary>
    public void Note(uint address)
    {
        Note(address, false);
    }

    /// <summary>
    /// Records contact with a destination, saying whether a process the app rules cover owns it. In split such a
    /// destination rides the tunnel whatever the ranges say, and one already pinned to the physical path is moved
    /// onto it - which is what makes a wrong first guess recoverable instead of permanent.
    /// </summary>
    public void Note(uint address, bool app)
    {
        NoteApplication(address, app, false);
    }

    /// <summary>
    /// Records a destination owned by a direct application.
    /// </summary>
    public void NoteDirectApplication(uint address)
    {
        NoteApplication(address, true, true);
    }

    private void NoteApplication(uint address, bool app, bool direct)
    {
        if (Spared(address))
        {
            return;
        }

        var now = Environment.TickCount64;
        if (_entries.TryGetValue(address, out var existing))
        {
            Volatile.Write(ref existing.LastTouch, now);
            if (app)
            {
                Promote(existing, now, direct);
                return;
            }

            if (Redecided(existing, now) || Installed(existing))
            {
                return;
            }

            Install(existing, now);
            return;
        }

        var claimed = app && !Volatile.Read(ref _local).Contains(address);
        var directClaim = claimed && direct;
        Admit(address, now, claimed, directApplication: directClaim);
    }

    /// <summary>
    /// Records contact with a destination whose verdict something outside the ranges already settled - a name, not
    /// an address. A verdict that differs from the one in force releases what the old one installed first.
    /// </summary>
    public void Note(uint address, RouteVerdict verdict)
    {
        if (Spared(address))
        {
            return;
        }

        var now = Environment.TickCount64;
        if (!_entries.TryGetValue(address, out var existing))
        {
            Admit(address, now, false, verdict);
            return;
        }

        Volatile.Write(ref existing.LastTouch, now);
        existing.ByName = true;
        var rules = Volatile.Read(ref _rules);
        existing.Rules = rules.Generation;

        // An adopted address belongs to the domain tracker; the two must not install competing routes for it.
        if (existing.Plan == RoutePlan.External || (existing.Verdict == verdict && !Replanned(rules, existing)))
        {
            if (!Installed(existing))
            {
                Install(existing, now);
            }

            return;
        }

        Reclassify(existing, verdict, now);
    }

    /// <summary>
    /// Records contact with an address; non-IPv4 is ignored.
    /// </summary>
    public void Note(IPAddress address)
    {
        if (GeoIpRanges.TryToNumeric(address, out var value))
        {
            Note(value);
        }
    }

    /// <summary>
    /// Records contact with an address whose name settled its verdict; non-IPv4 is ignored.
    /// </summary>
    public void Note(IPAddress address, RouteVerdict verdict)
    {
        if (GeoIpRanges.TryToNumeric(address, out var value))
        {
            Note(value, verdict);
        }
    }

    /// <summary>
    /// What a destination held before a verdict was forced on it for a while: Unforce puts it back.
    /// </summary>
    public sealed record Forced(uint Address, bool Admitted, RouteVerdict Verdict, RoutePlan Plan, bool ByName, bool ByApp, int Rules, bool DirectApplication = false);

    /// <summary>
    /// Forces a verdict on an address for a while, as a measurement over a chosen path asks, and returns what
    /// Unforce needs to undo it; null for an address the cache does not decide.
    /// </summary>
    public Forced? Force(IPAddress address, RouteVerdict verdict)
    {
        if (!GeoIpRanges.TryToNumeric(address, out var value) || Volatile.Read(ref _pinned).Contains(value))
        {
            return null;
        }

        var rules = Volatile.Read(ref _rules).Generation;
        var forced = _entries.TryGetValue(value, out var entry)
            ? new Forced(value, false, entry.Verdict, entry.Plan, entry.ByName, entry.ByApp, rules, entry.DirectApplication)
            : new Forced(value, true, RouteVerdict.None, RoutePlan.None, false, false, rules);
        if (entry is not null)
        {
            entry.DirectApplication = false;
            if (forced.DirectApplication)
            {
                entry.ByName = true;
                Reclassify(entry, verdict, Environment.TickCount64);
                return forced;
            }
        }

        Note(value, verdict);
        return forced;
    }

    /// <summary>
    /// Takes a forced verdict back. A destination held before returns to what it held; one the force brought in is
    /// forgotten and decided again on its next contact. A rule edit in between has already decided it anew.
    /// </summary>
    public void Unforce(Forced forced)
    {
        if (Volatile.Read(ref _rules).Generation != forced.Rules || !_entries.TryGetValue(forced.Address, out var entry))
        {
            return;
        }

        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        if (forced.Admitted)
        {
            if (!_entries.TryRemove(forced.Address, out _))
            {
                return;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }

            _applier.RemoveTunnel(withdrawn);
            _applier.DeleteFilters(filters, generation);
            return;
        }

        lock (entry)
        {
            entry.ByName = forced.ByName;
            var localClaim = forced.ByApp && Volatile.Read(ref _local).Contains(forced.Address);
            entry.ByApp = forced.ByApp && !localClaim;
            entry.DirectApplication = forced.DirectApplication && !localClaim;
            var rules = Volatile.Read(ref _rules);
            var covered = CarriesEverything && forced.Plan == RoutePlan.Tunnel && !forced.ByApp;
            var plan = localClaim || covered ? Decide(rules, forced.Verdict, forced.Address) : forced.Plan;
            if (entry.Verdict == forced.Verdict && entry.Plan == plan)
            {
                return;
            }

            Release(entry, generation, filters, withdrawn);
            entry.Verdict = forced.Verdict;
            entry.Plan = plan;
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        Install(entry, Environment.TickCount64);
    }

    /// <summary>
    /// Reinstalls permits for live entries after the filter set was rebuilt; routes survive an arm, filters do not.
    /// </summary>
    public void Reinstall()
    {
        var generation = _applier.Generation;
        var refreshed = 0;
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            if (entry.Plan is not (RoutePlan.Permit or RoutePlan.Bypass or RoutePlan.Drop) || entry.Generation == generation)
            {
                continue;
            }

            lock (entry)
            {
                // An entry the sweep took meanwhile is gone with its filters; laying them again would leave them to
                // nobody.
                if (entry.Generation == generation || !_entries.TryGetValue(pair.Key, out var held) || !ReferenceEquals(held, entry))
                {
                    continue;
                }

                if (Filter(entry, out var outId, out var inId, out var installed))
                {
                    entry.FilterOut = outId;
                    entry.FilterIn = inId;
                    entry.Generation = installed;
                    refreshed++;
                }
            }
        }

        if (refreshed > 0)
        {
            _logger.LogDebug("the firewall was rearmed: {Count} host permit(s) reinstalled so their traffic keeps flowing", refreshed);
        }
    }

    /// <summary>
    /// Queues a destination reported from a thread that must not do work: installing a route or a filter from the
    /// firewall's event callback would re-enter the engine that raised it.
    /// </summary>
    public void Report(IPAddress address, string? app, bool datagram = false)
    {
        if (GeoIpRanges.TryToNumeric(address, out var value))
        {
            _reported.Writer.TryWrite(new Reported(value, app, datagram));
        }
    }

    /// <summary>
    /// Attaches the rule that takes the destination of a dropped datagram no list names into the tunnel; while
    /// it is attached, the permit of such an address leaves datagrams out.
    /// </summary>
    public void SetDatagramRule(Func<IPAddress, bool>? takes)
    {
        Volatile.Write(ref _datagrams, takes);
    }

    private Func<string, bool>? _directAppMatch;

    /// <summary>
    /// Attaches the app-rule test applied to reported drops; without it a dropped destination is decided by ranges alone.
    /// </summary>
    public void SetAppMatch(Func<string, bool>? match)
    {
        _appMatch = match;
    }

    /// <summary>
    /// Attaches the direct application matcher.
    /// </summary>
    public void SetDirectAppMatch(Func<string, bool>? match)
    {
        _directAppMatch = match;
    }

    /// <summary>
    /// Attaches the test that says whether an adopted address is still held by a tracked domain; without it an
    /// adopted address is reclaimed on the ordinary idle clock like any other.
    /// </summary>
    public void SetAdoptionCheck(Func<IPAddress, bool>? check)
    {
        Volatile.Write(ref _adopted, check);
    }

    /// <summary>
    /// Applies reported destinations as they arrive, until cancelled.
    /// </summary>
    public async Task PumpAsync(CancellationToken ct)
    {
        try
        {
            await foreach (var reported in _reported.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                try
                {
                    var directApplication = reported.App is { } image && _directAppMatch?.Invoke(image) == true;
                    if (reported.Datagram && !directApplication && SettledAsDatagram(reported.Address))
                    {
                        continue;
                    }

                    if (directApplication)
                    {
                        NoteDirectApplication(reported.Address);
                    }
                    else
                    {
                        Note(reported.Address, Matches(reported.App));
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "routing cache: reported destination failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void RecordAdmission()
    {
        if (Interlocked.Increment(ref _size) != 1 || Volatile.Read(ref _firstEntry) is not { } signal)
        {
            return;
        }

        lock (signal)
        {
            if (signal.CurrentCount == 0)
            {
                signal.Release();
            }
        }
    }

    /// <summary>
    /// Scans live destinations and reclaims idle entries until cancelled.
    /// </summary>
    /// <param name="ct">Lifetime of the cache.</param>
    /// <param name="idleRecheckInterval">Fallback scan interval for an empty cache fed by flow events.</param>
    public async Task RunAsync(CancellationToken ct, TimeSpan? idleRecheckInterval = null)
    {
        var scans = 0;
        var initialScan = true;
        var firstEntry = idleRecheckInterval.HasValue ? new SemaphoreSlim(0, 1) : null;
        var idleInterval = idleRecheckInterval.GetValueOrDefault();
        Volatile.Write(ref _firstEntry, firstEntry);
        await RestoreAsync(ct).ConfigureAwait(false);
        Volatile.Write(ref _persistedAt, Environment.TickCount64);
        try
        {
            while (!ct.IsCancellationRequested)
            {
                if (!initialScan && firstEntry is not null && Size == 0)
                {
                    firstEntry.Wait(0, ct);
                    if (Size == 0)
                    {
                        await firstEntry.WaitAsync(idleInterval, ct).ConfigureAwait(false);
                    }
                }
                else
                {
                    await Task.Delay(ScanIntervalMs, ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                initialScan = false;
                try
                {
                    var active = _live.Snapshot();
                    foreach (var address in active.All)
                    {
                        // Attribution decides the verdict: a matched app's destination noted as ordinary traffic
                        // earns a permit out the physical path, and a permitted address is never dropped again - so
                        // the firewall's report, the one place the app rule could still apply, never comes.
                        if (active.DirectApp.Contains(address))
                        {
                            NoteDirectApplication(address);
                        }
                        else
                        {
                            Note(address, active.App.Contains(address));
                        }
                    }

                    if (++scans % Volatile.Read(ref _scansPerSweep) == 0)
                    {
                        Sweep(active.All, Environment.TickCount64);
                    }

                    if (Environment.TickCount64 - Volatile.Read(ref _persistedAt) >= PersistIntervalMs)
                    {
                        await PersistAsync(ct).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "routing cache: scan failed");
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            Volatile.Write(ref _firstEntry, null);
        }
    }

    /// <summary>
    /// Swaps the rule sets after a live list edit and decides every destination already held against them, moving
    /// the ones that changed side there and then. Without this a rule change would reach an address in use only
    /// once its traffic stopped for the whole idle window - which under load never happens. A held address a name
    /// settles is decided by <paramref name="byName"/>, the rest by the ranges.
    /// </summary>
    public void Rebuild(IReadOnlyList<string> proxy, IReadOnlyList<string> direct, IReadOnlyList<string> block, Func<IPAddress, RouteVerdict>? byName = null)
    {
        var generation = Volatile.Read(ref _rules).Generation + 1;
        var rules = Build(proxy, direct, block, generation);
        lock (_memoryGate)
        {
            Volatile.Write(ref _rules, rules);
        }

        var moved = Redecide(rules, byName);
        _logger.LogInformation("routing rules reloaded: {Proxy} tunnel, {Direct} direct, {Block} blocked range(s); {Moved} destination(s) in use changed side at once, the rest keep the path they had",
            rules.Proxy.Count, rules.Direct.Count, rules.Block.Count, moved);
    }

    /// <summary>
    /// Hands the cache the store that carries its hottest entries between sessions.
    /// </summary>
    public void SetMemory(IRouteMemory memory)
    {
        lock (_memoryGate)
        {
            var binding = new MemoryBinding(memory, _rules.Generation);
            Volatile.Write(ref _memory, binding);
        }
    }

    /// <summary>
    /// The hottest destinations by last use, freshest first: what a reconnect and a restart start from.
    /// </summary>
    public IReadOnlyList<RememberedRoute> Hot()
    {
        var snapshot = CaptureHot(true);
        return Materialize(snapshot);
    }

    private HotRoute[] CaptureHot(bool keepClaims)
    {
        var rows = new List<HotRoute>();
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            if (entry.Plan == RoutePlan.External || entry.DirectApplication || Passed(entry))
            {
                continue;
            }

            var touch = Volatile.Read(ref entry.LastTouch);
            var byName = keepClaims && entry.ByName;
            var byApp = keepClaims && entry.ByApp;
            var row = new HotRoute(touch, pair.Key, entry.Verdict, byName, byApp);
            rows.Add(row);
        }

        rows.Sort(static (left, right) =>
        {
            var order = right.Touch.CompareTo(left.Touch);
            return order != 0 ? order : left.Address.CompareTo(right.Address);
        });
        var count = Math.Min(rows.Count, _hot);
        var snapshot = new HotRoute[count];
        rows.CopyTo(0, snapshot, 0, count);
        return snapshot;
    }

    private static List<RememberedRoute> Materialize(HotRoute[] snapshot)
    {
        var now = Environment.TickCount64;
        var stamp = DateTimeOffset.UtcNow;
        var hot = new List<RememberedRoute>(snapshot.Length);
        foreach (var row in snapshot)
        {
            var ip = ToAddress(row.Address);
            var address = ip.ToString();
            var verdict = row.Verdict.ToString();
            var offset = row.Touch - now;
            var seen = stamp.AddMilliseconds(offset);
            var route = new RememberedRoute(address, verdict, row.ByName, row.ByApp, seen);
            hot.Add(route);
        }

        return hot;
    }

    /// <summary>
    /// Takes back the destinations an earlier session held. A verdict an address settled is taken again under the
    /// list in force now; one a name settled is carried over, because no address range can reach it. What the
    /// verdicts ask the system for is installed by the warming pass that follows.
    /// </summary>
    public int Restore(IReadOnlyList<RememberedRoute> routes)
    {
        var now = Environment.TickCount64;
        var stamp = DateTimeOffset.UtcNow;
        var rules = Volatile.Read(ref _rules);
        var taken = 0;
        foreach (var route in routes)
        {
            if (taken == _hot || Volatile.Read(ref _size) >= MaxEntries)
            {
                break;
            }

            if (!IPAddress.TryParse(route.Address, out var address)
                || !GeoIpRanges.TryToNumeric(address, out var value)
                || Spared(value)
                || _entries.ContainsKey(value))
            {
                continue;
            }

            var carried = rules.Hosts.Contains(value) ? null : Carried(route);
            var verdict = carried ?? Evaluate(rules, value);
            var byApp = route.ByApp && !Volatile.Read(ref _local).Contains(value);
            var entry = new Entry
            {
                Address = address,
                Numeric = value,
                Verdict = verdict,
                Plan = Decide(rules, verdict, value, byApp),
                ByApp = byApp,
                ByName = carried is not null,
                Rules = rules.Generation,
                LastTouch = now - (long)Math.Max((stamp - route.SeenAt).TotalMilliseconds, 0),
            };

            if (_entries.TryAdd(value, entry))
            {
                RecordAdmission();
                taken++;
            }
        }

        if (taken > 0)
        {
            _logger.LogInformation("{Count} destination(s) used before this session are decided again from the start, and the {Hot} most recently used are never forgotten while unused",
                taken, _hot);
        }

        return taken;
    }

    // Restores a name verdict outside explicit host rules.
    private static RouteVerdict? Carried(RememberedRoute route)
    {
        return route.ByName && Enum.TryParse<RouteVerdict>(route.Verdict, out var verdict) ? verdict : null;
    }

    /// <summary>
    /// Installs what the restored destinations ask for, so traffic resuming to one of them finds its path already
    /// standing instead of earning it with a packet of its own.
    /// </summary>
    public async Task WarmAsync(CancellationToken ct)
    {
        var tunnelled = new List<Entry>();
        var rest = new List<Entry>();
        foreach (var pair in _entries)
        {
            if (Installed(pair.Value))
            {
                continue;
            }

            if (pair.Value.Plan == RoutePlan.Tunnel)
            {
                if (!RangeOwnedElsewhere(pair.Value))
                {
                    tunnelled.Add(pair.Value);
                }
            }
            else if (pair.Value.Plan is RoutePlan.Bypass or RoutePlan.Permit or RoutePlan.Drop)
            {
                rest.Add(pair.Value);
            }
        }

        var taken = await TunnelAsync(tunnelled, ct).ConfigureAwait(false);
        taken += await InstallAsync(rest, ct).ConfigureAwait(false);
        if (taken > 0)
        {
            _logger.LogInformation("{Count} destination(s) of the previous session take their path with the connection; {Applied} host route(s) are in use of the {Max} allowed",
                taken, Volatile.Read(ref _applied), MaxApplied);
        }
    }

    // Puts the restored destinations into the tunnel in batches: one advertisement per batch instead of one per
    // address, and the thread back between them.
    private async Task<int> TunnelAsync(IReadOnlyList<Entry> entries, CancellationToken ct)
    {
        var taken = 0;
        for (var at = 0; at < entries.Count && !ct.IsCancellationRequested; at += WarmBatch)
        {
            var size = Math.Min(Math.Min(WarmBatch, MaxApplied - Volatile.Read(ref _applied)), entries.Count - at);
            if (size <= 0)
            {
                break;
            }

            var batch = entries.Skip(at).Take(size).ToList();
            var addresses = new List<IPAddress>(size);
            foreach (var entry in batch)
            {
                addresses.Add(entry.Address);
            }

            var installed = new HashSet<IPAddress>(_applier.AddTunnel(addresses));
            foreach (var entry in batch)
            {
                if (installed.Contains(entry.Address) && Hold(entry))
                {
                    taken++;
                }
            }

            await Task.Delay(1, ct).ConfigureAwait(false);
        }

        return taken;
    }

    // Installs the restored destinations that ride the physical path, each keeping the age it came back with.
    private async Task<int> InstallAsync(IReadOnlyList<Entry> entries, CancellationToken ct)
    {
        var taken = 0;
        for (var at = 0; at < entries.Count && !ct.IsCancellationRequested; at++)
        {
            Apply(entries[at], Volatile.Read(ref entries[at].LastTouch));
            if (Installed(entries[at]))
            {
                taken++;
            }

            if ((at + 1) % WarmBatch == 0)
            {
                await Task.Delay(1, ct).ConfigureAwait(false);
            }
        }

        return taken;
    }

    // Marks a destination as riding the tunnel after a batch took it there.
    private bool Hold(Entry entry)
    {
        lock (entry)
        {
            if (entry.Tunneled)
            {
                return false;
            }

            entry.Tunneled = true;
            Interlocked.Increment(ref _applied);
            Interlocked.Increment(ref _installed);
            return true;
        }
    }

    /// <summary>
    /// Writes the hottest entries out, so the next session starts from them.
    /// </summary>
    public async Task PersistAsync(CancellationToken ct)
    {
        try
        {
            await _writing.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (Volatile.Read(ref _memory) is not { } binding)
                {
                    return;
                }

                Volatile.Write(ref _persistedAt, Environment.TickCount64);
                var keepClaims = binding.Generation == Volatile.Read(ref _rules).Generation;
                var snapshot = CaptureHot(keepClaims);
                if (ReferenceEquals(binding, _savedBinding) && snapshot.AsSpan().SequenceEqual(_savedRoutes))
                {
                    return;
                }

                _savedBinding = null;
                var routes = Materialize(snapshot);
                await binding.Memory.SaveAsync(routes, ct).ConfigureAwait(false);
                _savedRoutes = snapshot;
                _savedBinding = binding;
            }
            finally
            {
                _writing.Release();
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "routing cache: saving destinations was cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "routing cache: keeping the hottest destinations failed");
        }
    }

    // Takes back what an earlier session left, once per run.
    private async Task RestoreAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _memory) is not { } binding)
        {
            return;
        }

        try
        {
            var routes = await binding.Memory.LoadAsync(ct).ConfigureAwait(false);
            lock (_memoryGate)
            {
                if (!ReferenceEquals(binding, _memory) || binding.Generation != _rules.Generation)
                {
                    return;
                }

                if (Restore(routes) == 0)
                {
                    return;
                }
            }

            await WarmAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "routing cache: restoring destinations was cancelled");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "routing cache: taking back the destinations of the previous session failed");
        }
    }

    /// <summary>
    /// Drops every installed route and filter.
    /// </summary>
    public void RemoveAll()
    {
        Drop();
        _logger.LogInformation("routing cache cleared: {Installed} host route(s) installed and {Reclaimed} released during this session",
            Volatile.Read(ref _installed), Volatile.Read(ref _reclaimed));
    }

    // An address the cache keeps no entry for: one a range held whole for the connection covers, one of the tunnel
    // adapter itself, or one no packet goes to through a tunnel, which neither a rule nor an application may claim.
    private bool Spared(uint address)
    {
        return SpecialAddresses.Holds(address) || Volatile.Read(ref _own).Contains(address) || Volatile.Read(ref _pinned).Contains(address);
    }

    // Hands the destination of a dropped datagram to the rule and permits it whole where the rule leaves it
    // alone; false leaves it to the lists.
    private bool SettledAsDatagram(uint address)
    {
        if (Volatile.Read(ref _datagrams) is not { } rule
            || Spared(address)
            || Classify(address) != RouteVerdict.None)
        {
            return false;
        }

        var destination = ToAddress(address);
        if (!Volatile.Read(ref _local).Contains(address) && rule(destination))
        {
            return true;
        }

        var now = Environment.TickCount64;
        if (!_entries.TryGetValue(address, out var entry))
        {
            Admit(address, now, datagrams: true);
            return true;
        }

        var filters = new List<(ulong Out, ulong In)>();
        var generation = _applier.Generation;
        lock (entry)
        {
            if (!entry.Datagrams && entry.Plan == RoutePlan.Permit)
            {
                entry.Datagrams = true;
                if (Standing(entry, generation))
                {
                    filters.Add((entry.FilterOut, entry.FilterIn));
                }

                entry.FilterOut = 0;
                entry.FilterIn = 0;
                entry.Generation = 0;
            }
        }

        _applier.DeleteFilters(filters, generation);
        if (!Installed(entry))
        {
            Install(entry, now);
        }

        return true;
    }

    // Installs the filter a plan asks for: a drop, a whole permit, or one that leaves datagrams out.
    private bool Filter(Entry entry, out ulong outId, out ulong inId, out int generation)
    {
        if (entry.Plan == RoutePlan.Drop)
        {
            return _applier.TryDrop(entry.Numeric, out outId, out inId, out generation);
        }

        var streams = entry.Plan == RoutePlan.Permit
            && entry.Verdict == RouteVerdict.None
            && !entry.Datagrams
            && Volatile.Read(ref _datagrams) is not null;
        return streams
            ? _applier.TryPermitStreams(entry.Numeric, out outId, out inId, out generation)
            : _applier.TryPermit(entry.Numeric, out outId, out inId, out generation);
    }

    // Whether a dropped image is covered by the app rules.
    private bool Matches(string? app)
    {
        if (app is null || _appMatch is not { } match)
        {
            return false;
        }

        try
        {
            return match(app);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "routing cache: app match failed for {App}", app);
            return false;
        }
    }

    // Moves an already-decided destination onto the side an app rule claims it for, the tunnel in a split and the
    // physical path under a tunnel that carries everything, whatever a range or a name decided before; a block
    // stays. What the old plan installed is released first, so a permit out the physical path never outlives the
    // decision that replaced it.
    private void Promote(Entry entry, long now, bool direct = false)
    {
        direct |= entry.DirectApplication;
        var wanted = direct || CarriesEverything ? RoutePlan.Bypass : RoutePlan.Tunnel;
        var local = Volatile.Read(ref _local).Contains(entry.Numeric);
        if (direct && !local)
        {
            entry.DirectApplication = true;
            entry.ByApp = true;
        }

        if (entry.Plan == wanted || entry.Plan == RoutePlan.Drop || (!direct && entry.Plan == RoutePlan.External)
            || (!direct && !CarriesEverything && entry.Plan is RoutePlan.Tunnel)
            || local)
        {
            if (!Installed(entry))
            {
                Install(entry, now);
            }

            return;
        }

        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        lock (entry)
        {
            Release(entry, generation, filters, withdrawn);
            entry.Plan = wanted;
            entry.ByApp = true;
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        Install(entry, now);
    }

    // Swaps a held destination onto another verdict: what the old plan installed is released first, so a bypass
    // never outlives the decision that replaced it.
    private void Reclassify(Entry entry, RouteVerdict verdict, long now)
    {
        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        lock (entry)
        {
            Release(entry, generation, filters, withdrawn);
            entry.Verdict = verdict;
            entry.Plan = Decide(Volatile.Read(ref _rules), verdict, entry.Numeric, entry.DirectApplication, entry.DirectApplication);
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        Install(entry, now);
    }

    // Decides every held destination against the rules just installed, by its name where the name rules settle it
    // and by the ranges otherwise, and moves the ones that changed side.
    private int Redecide(RuleSet rules, Func<IPAddress, RouteVerdict>? byName)
    {
        var moved = 0;
        var now = Environment.TickCount64;
        foreach (var pair in _entries)
        {
            var entry = pair.Value;
            entry.Rules = rules.Generation;
            if (entry.Plan == RoutePlan.External || (entry.ByApp && !entry.DirectApplication))
            {
                continue;
            }

            var named = byName?.Invoke(entry.Address) ?? RouteVerdict.None;
            entry.ByName = named != RouteVerdict.None;
            var verdict = entry.ByName ? named : Evaluate(rules, entry.Numeric);
            if (verdict == entry.Verdict && !Replanned(rules, entry))
            {
                continue;
            }

            Reclassify(entry, verdict, now);
            moved++;
        }

        return moved;
    }

    // Whether the ranges in force ask another path for a held destination than the one its verdict took.
    private bool Replanned(RuleSet rules, Entry entry)
    {
        return _directStanding
            && !entry.ByApp
            && entry.Plan != RoutePlan.External
            && Decide(rules, entry.Verdict, entry.Numeric) != entry.Plan;
    }

    // Decides a destination admitted under an older rule set again on its next contact; true when it changed side.
    // Covers what the rebuild's own pass could not see: an address admitted while it was running.
    private bool Redecided(Entry entry, long now)
    {
        var rules = Volatile.Read(ref _rules);
        if (entry.Rules == rules.Generation)
        {
            return false;
        }

        entry.Rules = rules.Generation;
        if ((entry.ByApp && !entry.DirectApplication) || entry.Plan == RoutePlan.External)
        {
            return false;
        }

        if (entry.ByName)
        {
            if (!Replanned(rules, entry))
            {
                return false;
            }

            Reclassify(entry, entry.Verdict, now);
            return true;
        }

        var verdict = Evaluate(rules, entry.Numeric);
        if (verdict == entry.Verdict)
        {
            return false;
        }

        Reclassify(entry, verdict, now);
        return true;
    }

    // Creates the entry for an address seen for the first time and applies what its verdict asks for.
    private void Admit(uint address, long now, bool app = false, RouteVerdict? forced = null, bool datagrams = false, bool directApplication = false)
    {
        var rules = Volatile.Read(ref _rules);
        var verdict = forced ?? Evaluate(rules, address);
        var entry = new Entry
        {
            Address = ToAddress(address),
            Numeric = address,
            Verdict = verdict,
            Plan = Decide(rules, verdict, address, app, directApplication),
            DirectApplication = directApplication,
            ByApp = app,
            Datagrams = datagrams,
            ByName = forced is not null,
            Rules = rules.Generation,
            LastTouch = now,
        };

        if (Volatile.Read(ref _size) >= MaxEntries)
        {
            TrimUnapplied();
        }

        if (!_entries.TryAdd(address, entry))
        {
            if (_entries.TryGetValue(address, out var raced))
            {
                if (directApplication)
                {
                    Promote(raced, now, true);
                }
                else if (!Installed(raced))
                {
                    Install(raced, now);
                }
            }

            return;
        }

        RecordAdmission();
        if (!Installed(entry))
        {
            Install(entry, now);
        }
    }

    /// <summary>
    /// Releases every destination an application took past the tunnel, as an edit of the application rules asks:
    /// one still named earns its path again with its next packet. Returns how many were released.
    /// </summary>
    public int ReleasePassed()
    {
        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        var released = 0;
        foreach (var pair in _entries)
        {
            if (!Passed(pair.Value) || !_entries.TryRemove(pair.Key, out var entry))
            {
                continue;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }

            released++;
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        return released;
    }

    /// <summary>
    /// Releases destinations claimed by application rules.
    /// </summary>
    public void ReleaseApplicationClaims()
    {
        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        foreach (var pair in _entries)
        {
            if (!pair.Value.ByApp || pair.Value.Plan == RoutePlan.External || !_entries.TryRemove(pair.Key, out var entry))
            {
                continue;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
    }

    // Whether an application the list keeps direct took the destination past a tunnel that carries everything.
    private static bool Passed(Entry entry)
    {
        return entry.ByApp && entry.Plan == RoutePlan.Bypass && (entry.DirectApplication || entry.Verdict == RouteVerdict.None);
    }

    /// <summary>
    /// Releases every destination the machine leads by a path of its own now, as another VPN that came up asks: the
    /// next packet to it is decided again with that path in place. Returns how many were released.
    /// </summary>
    public int ReleaseLedElsewhere(Func<IPAddress, bool> ledElsewhere)
    {
        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        var released = 0;
        foreach (var pair in _entries)
        {
            if (!ledElsewhere(pair.Value.Address) || !_entries.TryRemove(pair.Key, out var entry))
            {
                continue;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }

            released++;
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        return released;
    }

    /// <summary>
    /// Adopts addresses the domain tracker installed: the cache records the contact but installs and reclaims
    /// nothing, so the two never fight over one address.
    /// </summary>
    public void Adopt(IReadOnlyCollection<IPAddress> addresses, long? lastContact = null)
    {
        var now = lastContact ?? Environment.TickCount64;
        foreach (var address in addresses)
        {
            if (!GeoIpRanges.TryToNumeric(address, out var value) || Spared(value))
            {
                continue;
            }

            if (_entries.TryGetValue(value, out var existing))
            {
                if (now > Volatile.Read(ref existing.LastTouch))
                {
                    Volatile.Write(ref existing.LastTouch, now);
                }

                continue;
            }

            var rules = Volatile.Read(ref _rules);
            var entry = new Entry
            {
                Address = address,
                Numeric = value,
                Verdict = Evaluate(rules, value),
                Plan = RoutePlan.External,
                Rules = rules.Generation,
                LastTouch = now,
            };

            if (_entries.TryAdd(value, entry))
            {
                RecordAdmission();
            }
        }
    }

    /// <summary>
    /// Most recent contact recorded for any of these addresses; null when none of them is held. Lets a name's
    /// lifetime follow the traffic to its addresses, not only the resolutions of the name itself.
    /// </summary>
    public long? LastContact(IReadOnlyCollection<string> addresses)
    {
        var last = default(long?);
        foreach (var address in addresses)
        {
            if (!IPAddress.TryParse(address, out var parsed)
                || !GeoIpRanges.TryToNumeric(parsed, out var value)
                || !_entries.TryGetValue(value, out var entry))
            {
                continue;
            }

            var touch = Volatile.Read(ref entry.LastTouch);
            if (last is null || touch > last)
            {
                last = touch;
            }
        }

        return last;
    }

    /// <summary>
    /// Drops adopted addresses the domain tracker evicted.
    /// </summary>
    public void Forget(IReadOnlyCollection<IPAddress> addresses)
    {
        foreach (var address in addresses)
        {
            if (!GeoIpRanges.TryToNumeric(address, out var value))
            {
                continue;
            }

            if (_entries.TryGetValue(value, out var entry) && entry.Plan == RoutePlan.External && _entries.TryRemove(value, out _))
            {
                Interlocked.Decrement(ref _size);
            }
        }
    }

    // Whether the entry already holds everything its plan asks for under the current filter set.
    private bool Installed(Entry entry)
    {
        return entry.Plan switch
        {
            RoutePlan.Tunnel => entry.Tunneled,
            RoutePlan.Bypass => entry.Routed && entry.Generation == _applier.Generation,
            RoutePlan.Permit or RoutePlan.Drop => entry.Generation == _applier.Generation,
            _ => true,
        };
    }

    private void Install(Entry entry, long now)
    {
        if (Apply(entry, now))
        {
            // Off the entry lock: the sink routes the rest of the app's remembered addresses, which takes locks of
            // its own.
            AppDestination?.Invoke(entry.Address);
        }
    }

    // Applies what the plan asks for; true when an app rule alone decided where the destination goes.
    private bool Apply(Entry entry, long now)
    {
        lock (entry)
        {
            Volatile.Write(ref entry.LastTouch, now);
            if (Installed(entry))
            {
                return false;
            }

            var holds = entry.Plan is RoutePlan.Bypass or RoutePlan.Tunnel;
            if (holds && !entry.Routed && !entry.Tunneled && Volatile.Read(ref _applied) >= MaxApplied)
            {
                if (Interlocked.Exchange(ref _capacityWarned, 1) == 0)
                {
                    _logger.LogWarning("the host-route limit is reached ({Max} in use); further addresses follow the default route instead of their own rule until some are freed", MaxApplied);
                }

                return false;
            }

            // Into the tunnel: the route and the advertisement travel together, and no permit applies - the traffic
            // leaves through the tunnel interface, which the kill-switch permits wholesale.
            if (entry.Plan == RoutePlan.Tunnel)
            {
                if (RangeOwnedElsewhere(entry) || !_applier.TryTunnel(entry.Address))
                {
                    return false;
                }

                entry.Tunneled = true;
                Interlocked.Increment(ref _applied);
                Interlocked.Increment(ref _installed);
                return entry.ByApp && entry.Verdict != RouteVerdict.Proxy;
            }

            // Permit first: until the route exists the traffic still rides the tunnel, whereas a route without a
            // permit hands the packets to a physical path the kill-switch drops. A blocked address takes the same
            // path with the opposite action.
            var generation = _applier.Generation;
            var filtered = Filter(entry, out var outId, out var inId, out var installed);
            if (entry.Generation != generation && filtered)
            {
                entry.FilterOut = outId;
                entry.FilterIn = inId;
                entry.Generation = installed;
            }

            if (entry.Plan != RoutePlan.Bypass || entry.Routed)
            {
                return false;
            }

            if (!_applier.TryAddRoute(entry.Address, out var index))
            {
                return false;
            }

            entry.InterfaceIndex = index;
            entry.Routed = true;
            Interlocked.Increment(ref _applied);
            Interlocked.Increment(ref _installed);
            return Passed(entry);
        }
    }

    // Reclaims idle entries. The busy set is the scan's own snapshot: a live connection must keep its route, because
    // moving its egress interface swaps the source address and the peer drops the flow. RunAsync owns the schedule,
    // this owns the decision.
    internal void Sweep(HashSet<uint> busy, long now)
    {
        // Below the hottest count nothing is reclaimed at all: the idle window only decides which of the entries
        // past it goes.
        var hot = HotFloor();
        var stale = new List<KeyValuePair<uint, Entry>>();
        var idleTtlMs = Volatile.Read(ref _idleTtlMs);
        foreach (var pair in _entries)
        {
            var touch = Volatile.Read(ref pair.Value.LastTouch);
            if (now - touch <= idleTtlMs)
            {
                continue;
            }

            // What an application took past the tunnel goes back with its last traffic, however few entries there
            // are: its route holds for every program of the machine.
            if (!Passed(pair.Value))
            {
                if (hot is not { } floor || touch >= floor)
                {
                    continue;
                }

                // An adopted address leaves with the name that resolved it; one whose name is already gone belongs
                // to nobody and goes now, whatever installed it.
                if (pair.Value.Plan == RoutePlan.External && Volatile.Read(ref _adopted) is { } adopted && adopted(pair.Value.Address))
                {
                    continue;
                }

                // A destination an app rule claimed for the tunnel keeps its route: no name resolves it back into
                // the tunnel, so the attempt that would earn the route again is the very attempt that loses its answer.
                if (pair.Value.ByApp)
                {
                    continue;
                }
            }

            stale.Add(pair);
            if (stale.Count >= SweepBatch)
            {
                break;
            }
        }

        if (stale.Count == 0)
        {
            return;
        }

        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        var kept = 0;
        var dropped = 0;

        foreach (var (address, entry) in stale)
        {
            if (busy.Contains(address))
            {
                Volatile.Write(ref entry.LastTouch, now);
                kept++;
                continue;
            }

            if (!_entries.TryRemove(address, out _))
            {
                continue;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }

            dropped++;
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);

        if (dropped > 0)
        {
            Interlocked.Add(ref _reclaimed, dropped);
            Volatile.Write(ref _capacityWarned, 0);
            _logger.LogDebug("{Dropped} unused destination(s) forgotten, {Kept} kept because traffic is still flowing; {Active} host route(s) remain, and a forgotten address is decided again on the next contact",
                dropped, kept, Volatile.Read(ref _applied));
        }
    }

    // Last use the hottest entries stay above; null while the cache holds no more than the count they take.
    private long? HotFloor()
    {
        if (_hot == 0)
        {
            return long.MaxValue;
        }

        if (Volatile.Read(ref _size) <= _hot)
        {
            return null;
        }

        var touches = new long[Math.Min(Volatile.Read(ref _size), MaxEntries)];
        var count = 0;
        foreach (var pair in _entries)
        {
            if (count == touches.Length)
            {
                break;
            }

            touches[count++] = Volatile.Read(ref pair.Value.LastTouch);
        }

        if (count <= _hot)
        {
            return null;
        }

        Array.Sort(touches, 0, count);
        return touches[count - _hot];
    }

    // Drops verdict-only entries at capacity: they hold no system resources, so refilling one costs a binary search.
    private void TrimUnapplied()
    {
        var hot = HotFloor();
        var dropped = 0;
        foreach (var pair in _entries)
        {
            if (pair.Value.Plan != RoutePlan.None)
            {
                continue;
            }

            if (hot is { } floor && Volatile.Read(ref pair.Value.LastTouch) >= floor)
            {
                continue;
            }

            if (_entries.TryRemove(pair.Key, out _))
            {
                Interlocked.Decrement(ref _size);
                dropped++;
            }
        }

        if (dropped > 0)
        {
            _logger.LogDebug("the cache is full: {Count} remembered decision(s) without a route were forgotten to make room", dropped);
        }
    }

    private void Drop()
    {
        var filters = new List<(ulong Out, ulong In)>();
        var withdrawn = new List<IPAddress>();
        var generation = _applier.Generation;
        foreach (var address in _entries.Keys)
        {
            if (!_entries.TryRemove(address, out var entry))
            {
                continue;
            }

            Interlocked.Decrement(ref _size);
            lock (entry)
            {
                Release(entry, generation, filters, withdrawn);
            }
        }

        _applier.RemoveTunnel(withdrawn);
        _applier.DeleteFilters(filters, generation);
        Volatile.Write(ref _capacityWarned, 0);
    }

    // Removes the physical-path route now and queues the tunnelled address and the filter ids for their batched
    // removal: the route goes first so the traffic falls back to the default path before the permit disappears.
    private void Release(Entry entry, int generation, List<(ulong Out, ulong In)> filters, List<IPAddress> tunneled)
    {
        if (entry.Tunneled)
        {
            tunneled.Add(entry.Address);
            entry.Tunneled = false;
            Interlocked.Decrement(ref _applied);
        }

        if (entry.Routed)
        {
            _applier.RemoveRoute(entry.Address, entry.InterfaceIndex);
            entry.Routed = false;
            Interlocked.Decrement(ref _applied);
        }

        if (Standing(entry, generation))
        {
            filters.Add((entry.FilterOut, entry.FilterIn));
        }

        entry.FilterOut = 0;
        entry.FilterIn = 0;
        entry.Generation = 0;
    }

    // Whether the entry holds filters still there to delete: a filter set rebuilt whole took the ones of an older
    // generation with it, while filters laid one by one stay until deleted, whatever generation laid them.
    private bool Standing(Entry entry, int generation)
    {
        return (entry.Generation == generation || _applier.FiltersOutliveRearm) && (entry.FilterOut != 0 || entry.FilterIn != 0);
    }

    // Block wins over Direct: a blocked address must never earn a bypass. Direct wins over Proxy: an address in both
    // lists gets one verdict, so the two can no longer install competing routes.
    private static RouteVerdict Evaluate(RuleSet rules, uint address)
    {
        if (rules.Block.Contains(address))
        {
            return RouteVerdict.Block;
        }

        if (rules.Direct.Contains(address))
        {
            return RouteVerdict.Direct;
        }

        return rules.Proxy.Contains(address) ? RouteVerdict.Proxy : RouteVerdict.None;
    }

    // Full tunnel: the tunnel is the default, so only Direct leaves it and Block is already dropped by WFP; one
    // that does not carry the default takes a route of its own for what its rules name.
    // Split: nothing rides the tunnel until a destination earns it, and the physical path is blocked until a
    // verdict exists - so Proxy earns the tunnel, Block stays dropped, and everything else earns a permit.
    // app: claimed by an app rule, which outranks a range and a name: in a split its destination rides the tunnel
    // where a direct rule names it too, and under a tunnel that carries everything the claim is of an application
    // the list keeps direct, whose destination leaves past the tunnel where a rule sends it through. A block still
    // wins: the route of the address stands for every program of the machine, and so would a lifted block. A network
    // this machine stands in keeps the path of the machine for an application too.
    private RoutePlan Decide(RuleSet rules, RouteVerdict verdict, uint address, bool app = false, bool directApplication = false)
    {
        if (verdict == RouteVerdict.Block || (directApplication && rules.Block.Contains(address)))
        {
            return RoutePlan.Drop;
        }

        app = app && !Volatile.Read(ref _local).Contains(address);
        if (app && directApplication)
        {
            return RoutePlan.Bypass;
        }

        if (!_split)
        {
            if (verdict == RouteVerdict.Direct || (app && _carriesDefault))
            {
                return RoutePlan.Bypass;
            }

            // A name sends the address through the tunnel past a direct range that stands in the routes.
            if (_directStanding && verdict == RouteVerdict.Proxy && rules.Direct.Contains(address))
            {
                return RoutePlan.Tunnel;
            }

            // The default belongs to another tunnel of the set, so what a rule names here takes a route of its own.
            if (!_carriesDefault)
            {
                return verdict == RouteVerdict.Proxy || app ? RoutePlan.Tunnel : RoutePlan.None;
            }

            return RoutePlan.None;
        }

        if (verdict == RouteVerdict.Direct && !app)
        {
            return RoutePlan.Permit;
        }

        return verdict == RouteVerdict.Proxy || app ? RoutePlan.Tunnel : RoutePlan.Permit;
    }

    private static RuleSet Build(
        IReadOnlyList<string> proxy,
        IReadOnlyList<string> direct,
        IReadOnlyList<string> block,
        int generation)
    {
        var hosts = new HashSet<uint>();
        CollectHosts(proxy, hosts);
        CollectHosts(direct, hosts);
        CollectHosts(block, hosts);
        var exact = hosts.ToFrozenSet();
        var through = GeoIpRanges.Build(proxy);
        var bypass = GeoIpRanges.Build(direct);
        var denied = GeoIpRanges.Build(block);
        return new RuleSet(through, bypass, denied, exact, generation);
    }

    private static void CollectHosts(IReadOnlyList<string> ranges, HashSet<uint> hosts)
    {
        foreach (var range in ranges)
        {
            if (range.Contains('/') && !range.EndsWith("/32", StringComparison.Ordinal))
            {
                continue;
            }

            if (GeoIpRanges.TryParse(range, out var address, out _, out var bits) && bits == 32)
            {
                hosts.Add(address);
            }
        }
    }

    private static IPAddress ToAddress(uint address)
    {
        return new IPAddress(new[] { (byte)(address >> 24), (byte)(address >> 16), (byte)(address >> 8), (byte)address });
    }
}
