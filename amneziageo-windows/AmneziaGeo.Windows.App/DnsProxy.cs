using System.Collections.Concurrent;
using System.Linq;
using System.Net;
using System.Net.Sockets;
using System.Threading;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Loopback DNS proxy that forwards queries through the tunnel and feeds resolved tunneled domains
/// to the domain tracker.
/// </summary>
internal sealed class DnsProxy
{
    // Whole budget for one upstream query. The retransmits and the failover to the secondary resolver all fit
    // inside it, and past it the name is resolved locally instead - waiting longer only holds the client still.
    private const int UpstreamTimeoutMs = 2000;
    // Per-attempt wait before retransmitting a lost upstream query, within the overall timeout. Kept short
    // because the tunnel resolver rides a lossy underlay: a dropped datagram should recover in well under a
    // human-perceptible pause, not a near-half-second window.
    private const int UpstreamRetransmitMs = 250;
    // How long the race across the LAN resolvers still waits for an answer with addresses once one has settled
    // the name without any.
    private const int SettledGraceMs = 300;
    private const int SioUdpConnReset = unchecked((int)0x9800000C);
    private const int TypeA = 1;
    private const int TypeAaaa = 28;
    // How often one name is checked against the resolver behind the tunnel, and how many names are remembered.
    private const long SubstitutionCheckMs = 60_000;
    private const int SubstitutionChecksHeld = 4096;
    private const int TypeHttps = 65; // HTTPS/SVCB
    private const int MinCacheSeconds = 10;
    private const int MaxCacheSeconds = 300;
    private const int LentTtlSeconds = 30;
    private const int StaleGraceMs = 60_000;
    private const int TruncatedFlag = 0x02;
    private const int ResponseCodeMask = 0x0F;
    private const int ServerFailure = 2;
    private const int NameError = 3;
    // Serve-stand-in: TTL on an answer given to a client of the access point. Short so the client asks again
    // while it keeps using the name, which renews the address it holds; the address itself lives far longer, so a
    // connection opened late still finds the name it stands for.
    private const int StandInTtlSeconds = 30;
    // Minimum gap between background revalidations of the same domain, so a chatty client cannot storm the
    // (lossy) tunnel resolver.
    private const int RevalidateMinIntervalMs = 60_000;
    // Negative cache: how long a name proven to match NO geo rule is remembered as "bypass" so the matcher
    // isn't re-run on every query. Bounded, and cleared wholesale on a matcher rebuild (list edit), so a
    // domain newly added to a list is re-evaluated promptly.
    private const int BypassTtlSeconds = 600;
    // How long before a query an ask of its name still counts as the ask behind it, and how long an answer waits
    // for the report of its asker.
    private const int PassWindowMs = 100;
    private const int PassReportMs = 20;
    // TCP probe for cached domain addresses.
    private const int ProbePort = 443;
    private const int ProbeTimeoutMs = 3000;
    private const int MaxParallelProbes = 3;

    // Loopback aliases the proxy may listen on: 127.0.0.1:53 is taken by another resolver, or by another tunnel
    // of the set, so every tunnel a machine keeps up gets one of its own.
    internal static IReadOnlyList<IPAddress> V4Candidates { get; } = [.. Enumerable.Range(1, 8).Select(last => IPAddress.Parse($"127.0.0.{last}"))];

    /// <summary>
    /// Name the liveness probe asks for. Answered here without an upstream, so a slow resolver never reads as a
    /// proxy that stopped serving.
    /// </summary>
    public const string HealthName = "health.ageo.arpa";

    /// <summary>
    /// Address the health name answers with. It names this proxy: another resolver in its place returns NXDOMAIN
    /// for a name that exists nowhere, so an answer is proof the query reached here.
    /// </summary>
    public const string HealthAddress = "127.0.0.53";

    // Suffixes resolved via the LAN resolver and never tunneled.
    private static readonly string[] BuiltinLocalSuffixes =
        ["local", "lan", "home", "home.arpa", "internal", "intranet", "corp", "localdomain", "localhost"];

    private readonly Lock _listenerGate = new();
    private readonly List<UdpClient> _servers = [];
    private bool _serving;
    private readonly ConcurrentDictionary<string, CacheEntry> _cache = new(StringComparer.Ordinal);
    // Longest an answer is kept, here or by the client: the lifetime of the routes it puts in place.
    private volatile int _routeTtlSeconds = int.MaxValue;
    // Coalesces concurrent identical (name,type) misses onto a single upstream query.
    private readonly ConcurrentDictionary<string, Lazy<Task<byte[]>>> _inflight = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, (long Expiry, long Selection)> _bypass = new(StringComparer.Ordinal);
    // Bounds concurrent background revalidations so a burst of first-served domains cannot park many pool
    // threads (each Forward blocks up to UpstreamTimeoutMs) and starve the Handle path.
    private readonly SemaphoreSlim _revalidateSlots = new(4, 4);
    // Hard caps so a long session cannot grow these per-domain sets unboundedly; overflow clears wholesale (a
    // miss just re-forwards or re-runs the matcher). Otherwise cleared only on matcher rebuild / reconnect.
    private const int MaxCacheEntries = 8192;
    private const int MaxBypassEntries = 8192;
    // Volatile: read on the hot query path, replaced on the poll thread; the matcher is immutable.
    private volatile IReadOnlyList<GeoDomain> _domains;
    // One decision over the three buckets: the narrowest rule that holds a name.
    private volatile NameRules _names;
    // Names another tunnel of the set carries: which one owns a name, and how it is asked to carry it. Both
    // stay empty on a machine that keeps one tunnel.
    private volatile Func<string, NameMatch?, FleetNameMatch>? _lentOwner;
    private long _selection;
    private volatile Func<string, string, Task<IReadOnlyList<string>>>? _lentCarry;
    // Block bucket: names refused with NXDOMAIN before any tunnel/bypass decision; never tunneled or resolved.
    private volatile IReadOnlyList<GeoDomain> _blockDomains;
    // Direct bucket on its own, next to the local suffixes it is merged into for resolution: only these names
    // settle a Direct verdict for their addresses, a suffix of your own network settles nothing.
    private volatile IReadOnlyList<GeoDomain> _directDomains;
    // The resolver of the names through the tunnel: the one the config picks, or the own network's where the config
    // leaves the names to it, which then follows the network the machine is on.
    private volatile IPAddress _tunnelUpstream;
    private volatile IPAddress? _tunnelUpstreamSecondary;
    private volatile bool _network;
    // The index of the adapter a query to the tunnel's resolver leaves by; null while it is not known.
    private readonly Func<uint?>? _tunnelInterface;
    private volatile IPAddress _localUpstream;
    private volatile IPAddress? _lanUpstream;
    // All LAN resolvers; a multi-provider box races them and takes the first answer with records so a
    // censoring provider's NXDOMAIN is passed over.
    private volatile IReadOnlyList<IPAddress> _lanPool;
    // Non-geo names resolve on the LAN (raceable) in split mode; offshore through the tunnel in full mode.
    private readonly bool _localIsLan;
    // Suffixes of the own network and of the session, apart from the Direct bucket.
    private volatile IReadOnlyList<string> _staticLocalDomains;
    // The resolvers of the adapter each suffix belongs to, the longest suffix first.
    private volatile IReadOnlyList<(string Suffix, IReadOnlyList<IPAddress> Pool)> _suffixPools = [];
    // Serializes the writers of the local suffixes.
    private readonly Lock _localGate = new();
    private readonly DomainTracker? _tracker;
    private readonly ILogger<DnsProxy> _logger;
    private readonly bool _stripV6;
    // Names queried by a matched app resolve through the tunnel and route their answer, even with no geo rule.
    private readonly AppDnsTracker? _appDns;
    // Names a program kept off the tunnel asked: their addresses take a route past it before the answer leaves.
    private readonly AppDnsTracker? _passDns;
    // Direct-verdict addresses get their host route here, before the answer reaches the client.
    private readonly RoutingCache? _routing;
    // Queries the tunnel resolver failed to answer and the local one took over, since it last answered. Kept so
    // the takeover and the recovery are each said once instead of per query.
    private int _rescued;

    // Set once the session is ending.
    private volatile bool _ending;
    // Names the clients of the access point were given a stand-in address for; empty while no point stands.
    private HotspotNames? _clientNames;
    // Socket on the address the access point hands its clients. A query arriving there is a client's.
    private UdpClient? _clientServer;
    // Address the serving socket stands on.
    private IPAddress? _clientAddress;

    // How the resolver behind the tunnel is asked, and the transport that answered last.
    private volatile NameUpstream _tunnelAsk;
    private readonly NameUpstream? _tunnelOverride;
    private readonly IPAddress? _directDns;
    private readonly NameUpstream? _directResolver;
    private readonly IPNetwork[] _fakeDns;
    private readonly string _dnsTransport;
    private readonly DohResolver? _doh;
    // Addresses the system got in place of the real ones; null while nothing looks for them.
    private SubstitutedAddresses? _substituted;
    // When each name was last checked against the resolver behind the tunnel.
    private readonly ConcurrentDictionary<string, long> _substitutionChecks = new(StringComparer.Ordinal);

    /// <summary>
    /// ctor
    /// </summary>
    public DnsProxy(
        IReadOnlyList<GeoDomain> domains,
        IReadOnlyList<GeoDomain> blockDomains,
        IPAddress tunnelUpstream,
        IPAddress localUpstream,
        IPAddress? lanUpstream,
        IReadOnlyList<IPAddress> lanPool,
        bool localIsLan,
        IReadOnlyList<string> localDomains,
        IReadOnlyList<GeoDomain> directDomains,
        DomainTracker? tracker,
        ILogger<DnsProxy> logger,
        bool stripV6,
        IPAddress? tunnelSecondary = null,
        AppDnsTracker? appDns = null,
        RoutingCache? routing = null,
        bool listen = true,
        Func<uint?>? tunnelInterface = null,
        string dnsTransport = AmneziaGeo.Ipc.DnsTransports.Default,
        AppDnsTracker? passDns = null,
        bool networkAnswers = false,
        NameUpstream? tunnelResolver = null,
        IPAddress? directDns = null,
        string? fakeDnsRange = null,
        NameUpstream? directResolver = null,
        IReadOnlyList<string>? serverPools = null)
    {
        _dnsTransport = dnsTransport;
        _tunnelInterface = () => _network ? null : tunnelInterface?.Invoke();
        _network = networkAnswers;
        _appDns = appDns;
        _passDns = passDns;
        _routing = routing;
        _domains = domains;
        _blockDomains = blockDomains;
        _directDomains = directDomains;
        _names = new NameRules(domains, directDomains, blockDomains);
        _tunnelUpstream = tunnelUpstream;
        _tunnelUpstreamSecondary = tunnelSecondary;
        _localUpstream = localUpstream;
        _lanUpstream = lanUpstream;
        _lanPool = lanPool;
        _localIsLan = localIsLan;
        _staticLocalDomains = Normalize(localDomains);
        _tracker = tracker;
        _logger = logger;
        _stripV6 = stripV6;
        _doh = AmneziaGeo.Ipc.DnsTransports.Of(dnsTransport) == AmneziaGeo.Ipc.DnsTransports.Plain
            ? null
            : new DohResolver(DohResolver.DefaultUrl, DohResolver.DefaultAddress, TimeSpan.FromMilliseconds(UpstreamTimeoutMs * 2), PinToTunnel);
        _tunnelOverride = tunnelResolver;
        _directDns = directDns;
        _directResolver = directResolver;
        var pools = fakeDnsRange is null ? serverPools ?? [] : [fakeDnsRange];
        _fakeDns = pools.Select(IPNetwork.Parse).ToArray();
        _tunnelAsk = CreateUpstream();

        if (!listen)
        {
            // The machine asks one tunnel of the set, and this is not it: names arrive over the pipe of the one
            // that holds them, so no loopback is taken here.
            _logger.LogInformation("names are looked up here only for the tunnel holding this machine's lookups: {Domains} domain rule(s), tunnel resolver {TunnelUp}",
                _domains.Count, _tunnelUpstream);
            return;
        }

        BindLocal();
    }

    internal void BindLocal()
    {
        lock (_listenerGate)
        {
            if (_servers.Count == 0 && !_ending)
            {
                BindLoopback();
            }
        }
    }

    internal void UnbindLocal()
    {
        lock (_listenerGate)
        {
            foreach (var server in _servers)
            {
                server.Dispose();
            }

            _servers.Clear();
            _serving = false;
            BoundV4 = null;
            BoundV6 = null;
            Listener = new DnsListenerStatus(null, null, false, null);
        }
    }

    private void BindLoopback()
    {
        var occupied = new List<DnsPortOwner?>();
        foreach (var candidate in V4Candidates)
        {
            var binding = Bind(candidate);
            if (binding.Bound)
            {
                BoundV4 = candidate;
                break;
            }

            if (binding.InUse)
            {
                occupied.Add(binding.Owner);
            }
        }

        if (BoundV4 is null)
        {
            _logger.LogWarning("DNS could not be bound on {Addresses}; {Occupied} of {Total} IPv4 addresses reported a conflict",
                string.Join(", ", V4Candidates.Select(candidate => new IPEndPoint(candidate, 53))), occupied.Count, V4Candidates.Count);
        }
        else if (!BoundV4.Equals(V4Candidates[0]))
        {
            _logger.LogInformation("DNS is handled on {Address}:53 after the first bind failed", BoundV4);
        }

        if (Bind(IPAddress.IPv6Loopback).Bound)
        {
            BoundV6 = IPAddress.IPv6Loopback;
        }

        var portInUse = occupied.Count == V4Candidates.Count;
        var owner = portInUse && occupied[0] is { } first && occupied.All(other => other?.ProcessId == first.ProcessId)
            ? first : null;
        Listener = new DnsListenerStatus(BoundV4?.ToString(), BoundV6?.ToString(), portInUse,
            owner is null ? null : owner.Name ?? $"PID {owner.ProcessId}");

        _logger.LogInformation("DNS is now handled here: {Domains} domain rule(s); tunnel resolver {TunnelUp} (backup {TunnelUp2}), direct resolver {LocalUp}, LAN resolver {LanUp} (pool {LanPool}), {LocalDomains} local suffix(es); listening on {V4} and {V6}, IPv6 answers suppressed: {StripV6}",
            _domains.Count, _tunnelUpstream, _tunnelUpstreamSecondary is null ? "(none)" : _tunnelUpstreamSecondary, _localUpstream, _lanUpstream is null ? "(none)" : _lanUpstream, string.Join(",", _lanPool), _staticLocalDomains.Count, BoundV4, BoundV6, _stripV6);
    }

    /// <summary>
    /// The transport the resolver behind the tunnel is reached over, and why that one.
    /// </summary>
    public string NameTransport => _tunnelAsk.State;

    /// <summary>
    /// The resolver the names through the tunnel are asked of right now.
    /// </summary>
    internal IPAddress TunnelUpstream => _tunnelUpstream;

    /// <summary>
    /// The IPv4 loopback address the proxy bound, or null.
    /// </summary>
    public IPAddress? BoundV4 { get; private set; }

    /// <summary>
    /// The IPv6 loopback address the proxy bound, or null.
    /// </summary>
    public IPAddress? BoundV6 { get; private set; }

    internal DnsListenerStatus Listener { get; private set; } = new(null, null, false, null);

    internal Func<long> CacheTime { get; init; } = static () => Environment.TickCount64;

    private sealed class CacheEntry(byte[] response, long expiry, bool tunnel, long stored)
    {
        public byte[] Response { get; } = response;
        public long Expiry { get; } = expiry;
        public bool Tunnel { get; } = tunnel;
        public string? Owner { get; init; }
        public long LastProbe = stored;
    }

    /// <summary>
    /// Serves DNS on every bound loopback address until the sockets close (process exit).
    /// </summary>
    public void Serve()
    {
        var servers = Array.Empty<UdpClient>();
        lock (_listenerGate)
        {
            if (_serving || _servers.Count == 0 || _ending)
            {
                return;
            }

            _serving = true;
            servers = [.. _servers];
        }

        // DNS forwarding (Forward) is synchronous and blocks a pool thread for up to UpstreamTimeoutMs on a
        // lossy/dead resolver. Each query is dispatched via ThreadPool (see ServeOne), so a burst of
        // cache-missing lookups (e.g. flipping YouTube Shorts, which use fresh per-video CDN hostnames)
        // parks many pool threads at once. At the default min (= CPU count) the pool then injects new
        // threads only ~1-2/sec, so fast answers queue for seconds behind the
        // blocked forwards. Raise the min so the burst is absorbed without the injection throttle; threads
        // are still created only on demand.
        ThreadPool.GetMinThreads(out var minWorker, out var minIo);
        ThreadPool.SetMinThreads(Math.Max(minWorker, 128), minIo);

        var threads = new List<Thread>();
        foreach (var server in servers)
        {
            var thread = new Thread(() => ServeOne(server, clients: false))
            {
                IsBackground = true,
            };
            thread.Start();
            threads.Add(thread);
        }

        foreach (var thread in threads)
        {
            thread.Join();
        }
    }

    internal void RefreshApplications(bool tunnel, bool direct)
    {
        if (tunnel)
        {
            _tracker?.ClearAppPromotions();
            _appDns?.Refresh();
        }

        if (direct)
        {
            _passDns?.Refresh();
        }

        Interlocked.Increment(ref _selection);
        ClearCache();
    }

    /// <summary>
    /// Drops all cached answers.
    /// </summary>
    public void ClearCache()
    {
        _cache.Clear();
        _bypass.Clear();
        _inflight.Clear();
    }

    /// <summary>
    /// Sets the lifetime of the routes an answer puts in place and drops the cached answers.
    /// </summary>
    public void SetRouteTtl(int seconds)
    {
        _routeTtlSeconds = Math.Max(seconds, 0);
        _cache.Clear();
    }

    /// <summary>
    /// Serves the clients of the access point on the address it hands them. Windows gives a datagram to the
    /// closest bind, so queries land here even while the sharing service holds every address on port 53.
    /// </summary>
    public bool ServeClients(IPAddress address, HotspotNames names)
    {
        if (_clientServer is not null)
        {
            return true;
        }

        try
        {
            var server = new UdpClient(new IPEndPoint(address, 53));
            server.Client.IOControl(SioUdpConnReset, new byte[4], null);
            _clientNames = names;
            _clientServer = server;
            _clientAddress = address;
            var thread = new Thread(() => ServeOne(server, clients: true))
            {
                IsBackground = true,
            };
            thread.Start();
            _logger.LogInformation("the clients of the access point now ask this machine for names, on {Address}:53", address);
            return true;
        }
        catch (SocketException ex)
        {
            _logger.LogWarning(ex, "names for the clients of the access point could not be taken over on {Address}:53; what they open keeps leaving past the rules of this machine", address);
            _clientNames = null;
            return false;
        }
    }

    /// <summary>
    /// Marks the session as ending; a lookup the tunnel's resolver leaves unanswered from then on is not reported.
    /// </summary>
    public void MarkEnding()
    {
        _ending = true;
    }

    /// <summary>
    /// Stops serving the clients of the access point and drops every stand-in address handed out.
    /// </summary>
    public void StopServingClients()
    {
        var server = Interlocked.Exchange(ref _clientServer, null);
        if (server is null)
        {
            return;
        }

        _clientNames?.Clear();
        _clientNames = null;
        _clientAddress = null;
        server.Dispose();
    }

    /// <summary>
    /// Whether the clients of the access point are still answered for names; asks the serving socket itself the
    /// one question it answers on the spot.
    /// </summary>
    public bool AnswersClients()
    {
        var server = _clientServer;
        var address = _clientAddress;
        if (server is null || address is null)
        {
            return false;
        }

        using var ask = new UdpClient();
        ask.Client.ReceiveTimeout = 700;
        try
        {
            var query = DnsMessage.BuildQuery(HealthName, TypeA);
            ask.Send(query, query.Length, address.ToString(), 53);
            var from = new IPEndPoint(IPAddress.Any, 0);
            ask.Receive(ref from);
            return true;
        }
        catch (Exception)
        {
            return false;
        }
    }

    /// <summary>
    /// Sets the active peer rules and resolver.
    /// </summary>
    public void SetLentNames(
        Func<string, NameMatch?, FleetNameMatch> owner,
        Func<string, string, Task<IReadOnlyList<string>>> carry)
    {
        _lentCarry = carry;
        _lentOwner = owner;
        RefreshLentNames();
    }

    /// <summary>
    /// Expires answers from the previous peer selection.
    /// </summary>
    public void RefreshLentNames()
    {
        Interlocked.Increment(ref _selection);
        ClearCache();
    }

    /// <summary>
    /// Looks a name up for the tunnel holding this machine's lookups and puts its addresses on this one.
    /// Empty when no rule here names it, or when nothing answered.
    /// </summary>
    public async Task<IReadOnlyList<string>> CarryAsync(string name)
    {
        if (NameVerdict(name) != RouteVerdict.Proxy)
        {
            _logger.LogDebug("{Name}: no rule of this tunnel sends it through the tunnel, so it is not carried here", name);
            return [];
        }

        var selection = Volatile.Read(ref _selection);
        var ips = new List<IPAddress>();
        await CollectAddressesAsync(name, TypeA, ips).ConfigureAwait(false);
        if (ips.Count == 0 || selection != Volatile.Read(ref _selection) || NameVerdict(name) != RouteVerdict.Proxy)
        {
            _logger.LogWarning("{Name}: no addresses were routed by this tunnel", name);
            return [];
        }

        var addresses = ips.Select(ip => ip.ToString()).ToList();
        _tracker?.Replace(name, addresses);
        _logger.LogInformation("{Name}: looked up for the tunnel holding this machine's names; its {Count} address(es) now go through this one", name, addresses.Count);
        return addresses;
    }

    /// <summary>
    /// Drops any cached local answer and negative-cache entry for a name, so a name just marked app-tunneled is
    /// re-resolved through the tunnel on its next query instead of serving a pre-mark local (poisoned) result.
    /// </summary>
    public void InvalidateName(string name)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        _cache.TryRemove(CacheKey(key, TypeA), out _);
        _cache.TryRemove(CacheKey(key, TypeAaaa), out _);
        _cache.TryRemove(CacheKey(key, TypeHttps), out _);
        _bypass.TryRemove(key, out _);
    }

    // Whether a name is currently negative-cached as matching no geo rule.
    private bool IsBypassed(string name, long selection)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        if (_bypass.TryGetValue(key, out var entry))
        {
            if (entry.Selection == selection && entry.Expiry > Environment.TickCount64)
            {
                return true;
            }

            var old = KeyValuePair.Create(key, entry);
            _bypass.TryRemove(old);
        }

        return false;
    }

    // Records a name as matching no geo rule, so the matcher is skipped until the entry expires or the lists change.
    private void MarkBypassed(string name, long selection)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        if (_bypass.Count >= MaxBypassEntries)
        {
            _bypass.Clear();
        }

        var expiry = Environment.TickCount64 + (BypassTtlSeconds * 1000L);
        _bypass[key] = (expiry, selection);
    }

    /// <summary>
    /// Publishes one consistent set of tunnel, direct and block rules.
    /// </summary>
    public bool UpdateBuckets(
        IReadOnlyList<GeoDomain> blockDomains,
        IReadOnlyList<GeoDomain> directDomains,
        IReadOnlyList<GeoDomain>? domains = null)
    {
        lock (_localGate)
        {
            domains ??= _domains;
            if (_domains.SequenceEqual(domains) && _blockDomains.SequenceEqual(blockDomains)
                && _directDomains.SequenceEqual(directDomains))
            {
                return false;
            }

            var rules = new NameRules(domains, directDomains, blockDomains);
            _domains = domains;
            _blockDomains = blockDomains;
            _directDomains = directDomains;
            _names = rules;
            Interlocked.Increment(ref _selection);
        }

        ClearCache();
        _logger.LogInformation("reloaded {Tunnel} tunnel, {Direct} direct and {Block} block domain rules",
            domains.Count, directDomains.Count, blockDomains.Count);
        return true;
    }

    /// <summary>
    /// Selects the DNS transport for the active upstream.
    /// </summary>
    private NameUpstream CreateUpstream()
    {
        if (_tunnelOverride is not null)
        {
            return _tunnelOverride;
        }

        var transport = _network ? AmneziaGeo.Ipc.DnsTransports.Plain : _dnsTransport;
        var timeout = TimeSpan.FromMilliseconds(UpstreamTimeoutMs);
        return new NameUpstream(
            transport,
            (query, token) =>
            {
                var index = _tunnelInterface?.Invoke();
                return ForwardAsync(query, _tunnelUpstream, _tunnelUpstreamSecondary, token, index);
            },
            (query, token) => StreamDns.AskAsync(query, _tunnelUpstream, timeout, PinToTunnel, token),
            _network || _doh is null ? null : (query, token) => _doh.AskAsync(query, token),
            line => _logger.LogInformation("{Line}", line));
    }

    internal bool UpdateTunnel(IReadOnlyList<string> resolvers, bool network)
    {
        if (resolvers.Count == 0 || !IPAddress.TryParse(resolvers[0], out var primary))
        {
            return false;
        }

        var secondary = resolvers.Count > 1 && IPAddress.TryParse(resolvers[1], out var other) ? other : null;
        lock (_localGate)
        {
            if (network && _lanUpstream is { } lan)
            {
                primary = lan;
                secondary = _lanPool.FirstOrDefault(one => !one.Equals(lan));
            }

            if (_network == network && primary.Equals(_tunnelUpstream) && Equals(secondary, _tunnelUpstreamSecondary))
            {
                return false;
            }

            if (_localUpstream.Equals(_tunnelUpstream))
            {
                _localUpstream = primary;
            }

            _tunnelUpstream = primary;
            _tunnelUpstreamSecondary = secondary;
            if (_network != network)
            {
                _network = network;
                _tunnelAsk = CreateUpstream();
            }
            else
            {
                _tunnelAsk.Reset();
            }

            _cache.Clear();
            _bypass.Clear();
            return true;
        }
    }

    /// <summary>
    /// Takes the own network's resolvers and suffixes, and with <paramref name="localFollows"/> the direct resolver;
    /// true when they moved.
    /// </summary>
    public bool UpdateLan(IPAddress? lanUpstream, IReadOnlyList<IPAddress> lanPool, bool localFollows, IReadOnlyList<string> localDomains)
    {
        var statics = Normalize(localDomains);
        lock (_localGate)
        {
            // The names through the tunnel follow the own network's resolver where the config leaves them to it, and
            // the direct resolver follows it where it was the same one.
            var tunnel = _network && lanUpstream is not null ? lanUpstream : _tunnelUpstream;
            var secondary = _network && lanUpstream is not null ? lanPool.FirstOrDefault(one => !one.Equals(lanUpstream)) : _tunnelUpstreamSecondary;
            var local = localFollows ? lanUpstream ?? tunnel : _localUpstream.Equals(_tunnelUpstream) ? tunnel : _localUpstream;
            if (Equals(_lanUpstream, lanUpstream) && _localUpstream.Equals(local) && _tunnelUpstream.Equals(tunnel)
                && Equals(_tunnelUpstreamSecondary, secondary) && _lanPool.SequenceEqual(lanPool)
                && _staticLocalDomains.SequenceEqual(statics, StringComparer.Ordinal))
            {
                return false;
            }

            _lanUpstream = lanUpstream;
            _lanPool = lanPool;
            _localUpstream = local;
            _tunnelUpstream = tunnel;
            _tunnelUpstreamSecondary = secondary;

            // The machine moved to another network, so plain DNS gets another chance before the rest.
            _tunnelAsk.Reset();
            _staticLocalDomains = statics;

            // Drops the answers taken under the resolvers and suffixes of before.
            _cache.Clear();
            _bypass.Clear();
        }

        return true;
    }

    /// <summary>
    /// Hands over the resolvers of the adapter each suffix belongs to; returns whether they moved.
    /// </summary>
    public bool UpdateSuffixPools(IReadOnlyList<(string Suffix, IReadOnlyList<IPAddress> Pool)> pools)
    {
        var sorted = SuffixPools.Normalize(pools);
        lock (_localGate)
        {
            if (SuffixPools.Same(_suffixPools, sorted))
            {
                return false;
            }

            _suffixPools = sorted;
            _cache.Clear();
        }

        return true;
    }

    /// <summary>
    /// The resolvers of the adapter whose suffix the name falls under; null where no adapter claims it.
    /// </summary>
    internal IReadOnlyList<IPAddress>? PoolOf(string name)
    {
        return SuffixPools.PoolOf(_suffixPools, name);
    }

    /// <summary>
    /// What the name rules settle for a name: the narrowest rule that holds it.
    /// </summary>
    public RouteVerdict NameVerdict(string name) => Decide(name).LocalVerdict;

    private FleetNameMatch Decide(string name)
    {
        var local = _names.Match(name);
        return _lentOwner?.Invoke(name, local) ?? new FleetNameMatch(local, null);
    }

    /// <summary>
    /// The verdict a name hands the addresses it answers with; a name of the own network keeps them on that network.
    /// </summary>
    internal static RouteVerdict AnswerVerdict(RouteVerdict byName, bool local)
    {
        return local && byName == RouteVerdict.None ? RouteVerdict.Direct : byName;
    }

    /// <summary>
    /// Gives the addresses a name lately answered with a route past the tunnel: a program kept off it asked the name.
    /// </summary>
    public void PassKnown(string name)
    {
        if (_routing is null || !_cache.TryGetValue(CacheKey(name, TypeA), out var entry) || entry.Expiry <= CacheTime())
        {
            return;
        }

        foreach (var address in DnsMessage.Addresses(entry.Response))
        {
            if (GeoIpRanges.TryToNumeric(address, out var numeric))
            {
                _routing.NoteDirectApplication(numeric);
            }
        }
    }

    // Whether a program the tracker names asked the name. Its ask is reported a moment after the query: a name not
    // marked yet waits for the report of its asker, a short while at most.
    private static async Task<bool> AskedByAsync(AppDnsTracker tracker, string name, long started)
    {
        if (tracker.IsTunneled(name))
        {
            return true;
        }

        var since = started - (PassWindowMs * System.Diagnostics.Stopwatch.Frequency / 1000);
        await tracker.WaitAskedAsync(name, since, PassReportMs).ConfigureAwait(false);
        return tracker.IsTunneled(name);
    }

    /// <summary>
    /// Starts checking the answers the system gets past this proxy against the resolver behind the tunnel.
    /// </summary>
    public void SetSubstituted(SubstitutedAddresses? substituted)
    {
        _substituted = substituted;
    }

    /// <summary>
    /// Looks a name up behind the tunnel and puts its addresses on it; empty when nothing answered.
    /// </summary>
    public async Task<IReadOnlyList<IPAddress>> TunnelAddressesAsync(string name)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        var query = DnsMessage.BuildQuery(key, TypeA);
        if (!TryGetCached(key, TypeA, query, true, out var answer))
        {
            var result = await ResolveTunnelAsync(key, TypeA, query, false).ConfigureAwait(false);
            if (result.Error is { } error)
            {
                _logger.LogDebug(error, "{Name}: the tunnel resolver did not answer", key);
                return [];
            }

            answer = result.Response!;
        }

        return [.. DnsMessage.Addresses(answer).Where(ip => ip.AddressFamily == AddressFamily.InterNetwork && _substituted?.Contains(ip) != true)];
    }

    /// <summary>
    /// Applies the name rules and the ranges to an answer the system got past this proxy, as to an answer passing here,
    /// and returns what the names settle; an address <paramref name="foreign"/> names stays off the tunnel.
    /// </summary>
    public RouteVerdict Learn(string name, IReadOnlyList<IPAddress> addresses, Func<IPAddress, bool> foreign)
    {
        var key = name.TrimEnd('.').ToLowerInvariant();
        if (key.Length == 0 || addresses.Count == 0)
        {
            return RouteVerdict.None;
        }

        var choice = Decide(key);
        var verdict = choice.LocalVerdict;
        if (verdict is RouteVerdict.Direct or RouteVerdict.Block)
        {
            foreach (var address in addresses)
            {
                _routing?.Note(address, verdict);
            }

            return verdict;
        }

        // Names of the own network and names another tunnel of the set carries stay where the system sends them.
        var open = choice.Owner is null && PathOf(key, verdict) == NamePath.Open;
        var app = open && verdict == RouteVerdict.None && _appDns is { Enabled: true } && _appDns.IsTunneled(key);
        var tunneled = open && (verdict == RouteVerdict.Proxy || app);
        if (tunneled)
        {
            var carried = new List<string>();
            var seen = new List<IPAddress>();
            foreach (var address in addresses)
            {
                if (_substituted?.Contains(address) == true)
                {
                    _logger.LogDebug("{Name}: {Address} was given in place of a real address, so the gateway opens it again by name", key, address);
                }
                else if (foreign(address))
                {
                    _logger.LogDebug("{Name}: {Address} is reached through another adapter, a corporate VPN for example, so it stays off the tunnel", key, address);
                }
                else
                {
                    carried.Add(address.ToString());
                    seen.Add(address);
                }
            }

            if (carried.Count > 0)
            {
                _tracker?.Add(key, carried, late: true);
            }

            if (_substituted is not null && seen.Count > 0)
            {
                _ = CheckSubstitutionAsync(key, seen);
            }
        }

        // Decides every address by the ranges, as an answer passing here is.
        foreach (var address in addresses)
        {
            _routing?.Note(address);
        }

        return tunneled ? RouteVerdict.Proxy : RouteVerdict.None;
    }

    /// <summary>
    /// Where the name rules send a lookup ahead of the tunnel rules.
    /// </summary>
    internal enum NamePath
    {
        /// <summary>
        /// Left to the tunnel rules.
        /// </summary>
        Open,

        /// <summary>
        /// A name of the own network, asked of its resolver.
        /// </summary>
        Lan,

        /// <summary>
        /// A name a Direct rule claims, kept off the tunnel.
        /// </summary>
        Direct,
    }

    /// <summary>
    /// The path of a lookup ahead of the tunnel rules; a Direct name stays off the tunnel with or without the own
    /// network's resolver.
    /// </summary>
    internal NamePath PathOf(string name)
    {
        var verdict = NameVerdict(name);
        return PathOf(name, verdict);
    }

    private NamePath PathOf(string name, RouteVerdict verdict)
    {
        if (_lanUpstream is not null && (verdict == RouteVerdict.Direct || IsLocalName(name)))
        {
            return NamePath.Lan;
        }

        return verdict == RouteVerdict.Direct ? NamePath.Direct : NamePath.Open;
    }

    // Suffixes as the local check wants them: trimmed, dotless at the ends, lower case.
    private static IReadOnlyList<string> Normalize(IEnumerable<string> domains) =>
        [.. domains.Select(d => d.Trim().Trim('.').ToLowerInvariant()).Where(d => d.Length > 0)];

    // Takes out of the tunnel the tracked domains the name rules no longer send there; one a Block or Direct rule
    // now claims gives its addresses that verdict at once.
    internal void PruneDepartedDomains()
    {
        var tracker = _tracker;
        if (tracker is null)
        {
            return;
        }

        var removed = 0;
        foreach (var (host, verdict) in Departed(tracker.TrackedHosts()))
        {
            var ips = verdict is RouteVerdict.Direct or RouteVerdict.Block ? tracker.KnownIps(host) : null;
            tracker.Remove(host);
            removed++;
            if (ips is null || _routing is not { } routing)
            {
                continue;
            }

            foreach (var ip in ips)
            {
                if (IPAddress.TryParse(ip, out var address))
                {
                    routing.Note(address, verdict);
                }
            }
        }

        if (removed > 0)
        {
            _logger.LogInformation("{Count} domain(s) left the rules or went to a direct or block rule, and were taken out of the tunnel", removed);
            if (RouteLog.Enabled)
            {
                RouteLog.Note($"prune: dropped {removed} departed domain(s)");
            }
        }
    }

    /// <summary>
    /// The tracked domains the name rules no longer send through the tunnel, each with the verdict that takes over.
    /// </summary>
    internal IReadOnlyList<(string Host, RouteVerdict Verdict)> Departed(IEnumerable<string> hosts)
    {
        var departed = new List<(string Host, RouteVerdict Verdict)>();
        foreach (var host in hosts)
        {
            var verdict = NameVerdict(host);
            if (verdict != RouteVerdict.Proxy)
            {
                departed.Add((host, verdict));
            }
        }

        return departed;
    }

    // Resolvable rule hosts (full/domain) of a materialized domain set, normalized.
    private static IEnumerable<string> RuleHosts(IReadOnlyList<GeoDomain> domains)
    {
        foreach (var entry in domains)
        {
            if (entry.Kind is GeoDomainKind.Full or GeoDomainKind.Domain)
            {
                var host = entry.Value.Trim().Trim('.').ToLowerInvariant();
                if (host.Length > 0)
                {
                    yield return host;
                }
            }
        }
    }

    internal bool TakeIPv6Listener()
    {
        lock (_listenerGate)
        {
            if (BoundV4 is null || BoundV6 is not null)
            {
                return false;
            }

            var address = IPAddress.IPv6Loopback;
            var binding = Bind(address, start: true);
            if (!binding.Bound)
            {
                return false;
            }

            BoundV6 = address;
            Listener = Listener with { Ipv6 = address.ToString() };
            return true;
        }
    }

    private (bool Bound, bool InUse, DnsPortOwner? Owner) Bind(
        IPAddress address,
        bool start = false)
    {
        var endpoint = new IPEndPoint(address, 53);
        var server = default(UdpClient);
        try
        {
            server = new UdpClient(endpoint);
            server.Client.IOControl(SioUdpConnReset, new byte[4], null);
            _servers.Add(server);
            if (start)
            {
                var thread = new Thread(() => ServeOne(server, clients: false))
                {
                    IsBackground = true,
                };
                thread.Start();
            }

            return (true, false, null);
        }
        catch (SocketException ex)
        {
            var owners = server is null && ex.SocketErrorCode is SocketError.AddressAlreadyInUse or SocketError.AccessDenied
                ? DnsPortOwners.Find(endpoint, ProtocolType.Udp, _logger)
                : [];
            var inUse = server is null && (ex.SocketErrorCode == SocketError.AddressAlreadyInUse || owners.Count > 0);
            server?.Dispose();
            _logger.LogInformation(ex, "local DNS UDP bind or setup failed on {Endpoint}: {SocketError}; matching sockets: {Owners}",
                endpoint, ex.SocketErrorCode, owners.Count == 0 ? "(none observed)" : string.Join(", ", owners.Select(candidate => candidate.Diagnostic)));
            var owner = owners.FirstOrDefault();
            return (false, inUse, owner is { ProcessId: > 0 } && owner.ProcessId != Environment.ProcessId
                && owners.All(candidate => candidate.ProcessId == owner.ProcessId) ? owner : null);
        }
    }

    private void ServeOne(UdpClient server, bool clients)
    {
        var anyEndpoint = server.Client.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        try
        {
            using (server)
            {
                while (true)
                {
                    var remote = new IPEndPoint(anyEndpoint, 0);
                    byte[] query;
                    try
                    {
                        query = server.Receive(ref remote);
                    }
                    catch (SocketException)
                    {
                        continue;
                    }

                    var client = remote;
                    _ = HandleAsync(answer =>
                    {
                        lock (server)
                        {
                            server.Send(answer, answer.Length, client);
                        }
                    }, query, clients);
                }
            }
        }
        catch (Exception ex)
        {
            if (clients)
            {
                _logger.LogDebug(ex, "names are no longer served to the clients of the access point");
                return;
            }

            _logger.LogError(ex, "DNS handling stopped on {Address}; names fall back to the system resolver and rules by domain stop applying", anyEndpoint);
        }
    }

    /// <summary>
    /// Answers one query the way the sockets do, for a caller that carries the message itself.
    /// </summary>
    public async Task<byte[]?> AnswerAsync(byte[] query, CancellationToken ct)
    {
        var answer = default(byte[]);
        await HandleAsync(reply => answer = reply, query, isClient: false).WaitAsync(ct).ConfigureAwait(false);
        return answer;
    }

    /// <summary>
    /// The name a browser asks before it turns its own encrypted lookups on.
    /// </summary>
    public const string CanaryName = "use-application-dns.net";

    /// <summary>
    /// Whether a name is the one a browser asks before it turns its own encrypted lookups on.
    /// </summary>
    internal static bool IsCanary(string name)
    {
        return string.Equals(name.TrimEnd('.'), CanaryName, StringComparison.OrdinalIgnoreCase);
    }

    private async Task HandleAsync(Action<byte[]> respond, byte[] query, bool isClient)
    {
        try
        {
            var started = System.Diagnostics.Stopwatch.GetTimestamp();
            var name = DnsMessage.QuestionName(query);
            var type = DnsMessage.QuestionType(query);

            // The provider holds the asks it logged until a flush: asked for now, so the asker of this name is
            // reported by the time it is decided or answered.
            var selection = Volatile.Read(ref _selection);
            var tunnelApps = _appDns is { Enabled: true } ? _appDns : null;
            var directApps = _passDns is { Enabled: true } ? _passDns : null;
            tunnelApps?.Flush();
            directApps?.Flush();

            // Liveness probe: answered on the spot, ahead of every rule, so the answer proves only that queries
            // still reach this socket and are served.
            if (name is not null && string.Equals(name.TrimEnd('.'), HealthName, StringComparison.OrdinalIgnoreCase))
            {
                var alive = type == TypeA ? DnsMessage.BuildAAnswer(query, [HealthAddress], 0) : DnsMessage.BuildNoData(query);
                respond(alive);

                return;
            }

            // A browser told that this name does not exist keeps asking the system, where the rules by name apply.
            if (name is not null && IsCanary(name))
            {
                respond(DnsMessage.BuildNxDomain(query));
                _logger.LogDebug("{Name} {Type}: a browser asks whether it may look names up past this machine; it is told the name does not exist, so it keeps asking here", name, TypeLabel(type));
                if (RouteLog.Enabled)
                {
                    RouteLog.Note($"canary {name} {TypeLabel(type)} -> NXDOMAIN");
                }

                return;
            }

            var bypassed = name is not null && IsBypassed(name, selection);
            var choice = name is null || bypassed ? default : Decide(name);
            if (choice.LocalVerdict == RouteVerdict.Block)
            {
                var blocked = DnsMessage.BuildNxDomain(query);
                respond(blocked);

                _logger.LogDebug("{Name} {Type}: matches a block rule; the client is told this name does not exist", name, TypeLabel(type));
                if (RouteLog.Enabled)
                {
                    RouteLog.Note($"block {name} {TypeLabel(type)} -> NXDOMAIN");
                }

                return;
            }

            // The clients of the access point take an IPv4 stand-in and nothing else: an IPv6 answer, or one
            // carrying shortcut addresses, would send them out past this machine.
            if (isClient && (type == TypeAaaa || type == TypeHttps))
            {
                var withheld = DnsMessage.BuildNoData(query);
                respond(withheld);

                return;
            }

            var path = name is null ? NamePath.Open : PathOf(name, choice.LocalVerdict);
            var isLocal = path == NamePath.Lan;
            var direct = path == NamePath.Direct;
            var kept = path != NamePath.Open;

            // App-tunnel: a name recently queried by a matched app resolves through the tunnel and routes its
            // answer, even with no geo rule. Its decision comes from DNS-Client ETW, not the geo matcher, so it
            // overrides the bypass negative-cache; the ask behind this very query is waited for, so the first
            // answer the app gets already takes the tunnel.
            var appDns = name is not null && !kept && tunnelApps is not null && await AskedByAsync(tunnelApps, name, started).ConfigureAwait(false);

            // Matched names resolve via the clean tunnel resolver; others use the local resolver.
            var geoMatch = !kept && choice.Owner is null && choice.Match is { Verdict: RouteVerdict.Proxy } rule
                ? new DomainMatcher.GeoMatch(rule.Kind, rule.Value)
                : (DomainMatcher.GeoMatch?)null;
            var matched = geoMatch is not null || appDns;
            var lentTo = !kept && !matched ? choice.Owner : null;
            var useTunnel = matched || (_tunnelOverride is not null || _fakeDns.Length > 0) && !kept && !_localIsLan && lentTo is null;
            var tunnelAddress = useTunnel && type is TypeA or TypeAaaa;
            if (useTunnel && _fakeDns.Length > 0 && type is TypeAaaa or TypeHttps)
            {
                var responseWithNoData = DnsMessage.BuildNoData(query);
                respond(responseWithNoData);
                return;
            }

            // Remember a non-local miss so the matcher isn't re-run for it until the lists change. An app-tunnel
            // name is matched, so it is never bypassed.
            if (name is not null && !kept && !bypassed && !matched && lentTo is null)
            {
                MarkBypassed(name, selection);
            }

            // Why this name is treated the way it is, spelled out for the log line below.
            var decision = DecisionLabel(isLocal, direct, appDns, geoMatch);

            byte[] response;
            var fromCache = false;
            var rescued = false;
            // What became of this query, and whether this call is the one that did the work: followers of a
            // coalesced query repeat the leader's outcome and are not worth a line each.
            var outcome = default(string);
            var leader = true;
            if (!isLocal && _stripV6 && type == TypeAaaa)
            {
                // IPv4-only tunnel: NODATA for AAAA so clients use IPv4.
                response = DnsMessage.BuildNoData(query);
                outcome = "answered without an IPv6 address, this tunnel carries IPv4 only, so the client will use IPv4 instead";
            }
            else if (!isLocal && type == TypeHttps)
            {
                // Deny HTTPS/SVCB records: their hint addresses bypass the tunnel.
                response = DnsMessage.BuildNoData(query);
                outcome = "answer withheld, this record carries shortcut addresses that would skip the tunnel, so the client asks again the ordinary way";
            }
            else if (TryGetCached(name, type, query, tunnelAddress, out var cached, lentTo))
            {
                response = cached;
                fromCache = true;
                outcome = "answered from cache";
            }
            else if (lentTo is not null && type == TypeA)
            {
                var lent = await AskOwnerAsync(lentTo, name!).ConfigureAwait(false);
                if (lent.Count == 0 || selection != Volatile.Read(ref _selection))
                {
                    var failure = DnsMessage.BuildServFail(query);
                    respond(failure);
                    return;
                }

                response = DnsMessage.BuildAAnswer(query, lent, LentTtlSeconds);
                StoreInCache(name, type, response, owner: lentTo);
                outcome = $"looked up on {lentTo}, the tunnel its rule names, and its {lent.Count} address(es) go through that one";
            }
            else if (lentTo is not null)
            {
                // The tunnel carrying it took IPv4 addresses; an answer of another kind would leave past it.
                response = DnsMessage.BuildNoData(query);
                outcome = $"answered without an address of this kind, {lentTo} carries this name over IPv4";
            }
            else
            {
                var upstream = isLocal ? _lanUpstream ?? _localUpstream : (matched ? _tunnelUpstream : _localUpstream);
                var secondary = matched ? _tunnelUpstreamSecondary : null;
                // LAN-bound names (local, or non-geo in split) race the whole provider pool.
                var lanPool = _lanPool;
                // A name under the suffix of an adapter is asked where that adapter points.
                if (isLocal && name is not null && PoolOf(name) is { } own)
                {
                    lanPool = own;
                    upstream = own[0];
                }

                var useDirectDns = _directDns is not null && (direct || (!matched && !isLocal && _localIsLan));
                if (useDirectDns)
                {
                    upstream = _directDns!;
                }

                var lanRace = !useDirectDns && lanPool.Count > 1 && (isLocal || (!matched && _localIsLan));
                var result = await ForwardOnPathAsync().ConfigureAwait(false);
                leader = result.Leader;

                Task<CoalescedResult> ForwardOnPathAsync()
                {
                    if (tunnelAddress)
                    {
                        return ResolveTunnelAsync(name!, type, query, appDns);
                    }

                    if (useDirectDns)
                    {
                        return CoalesceAsync(name, type, () => _directResolver is null
                            ? ForwardAsync(query, upstream)
                            : _directResolver.AskAsync(query));
                    }

                    if (lanRace)
                    {
                        return ForwardCoalescedRacedAsync(name, type, query, lanPool);
                    }

                    var via = isLocal ? null : Via(upstream);
                    return ForwardCoalescedAsync(name, type, query, upstream, secondary, via);
                }
                // The tunnel resolver went silent: ask the local one rather than leave the client without an
                // answer. The addresses still take the tunnel below.
                if (_tunnelOverride is null && _fakeDns.Length == 0 && result.Error is not null && matched && !isLocal && !lanRace
                    && await RescueAsync(name, type, query).ConfigureAwait(false) is { } local)
                {
                    result = new CoalescedResult(local, leader, Error: null);
                    rescued = true;
                }

                if (result.Error is not null)
                {
                    // Notes an upstream that did not answer.
                    _logger.LogDebug("{Name} {Type}: {Decision}, asked {Resolver} - no answer ({Reason}); the client is told to try again",
                        name, TypeLabel(type), decision, ResolverLabel(isLocal, matched, lanRace, upstream), result.Error.Message);
                    if (RouteLog.Enabled && name is not null && result.Leader)
                    {
                        RouteLog.Note(FormatRouteQuery(name, type, isLocal, direct, matched, appDns, geoMatch, upstream, started, ips: null, failure: result.Error.Message));
                    }

                    // Answer SERVFAIL instead of dropping the query, so the client fails fast and
                    // retries at once rather than waiting out its own multi-second resolver timeout.
                    var servfail = DnsMessage.BuildServFail(query);
                    respond(servfail);

                    return;
                }

                if (selection != Volatile.Read(ref _selection))
                {
                    var failure = DnsMessage.BuildServFail(query);
                    respond(failure);
                    return;
                }

                var shared = result.Response!;
                if (matched && !rescued && !result.Stale && Interlocked.Exchange(ref _rescued, 0) > 0)
                {
                    _logger.LogInformation("the resolver in the tunnel is answering again, so names are looked up there once more");
                }

                // The app-tunnel mark can land while this local forward was in flight. If the name flipped to
                // app-tunneled, don't serve or cache the local (possibly poisoned) answer: drop it and fail
                // transient so the app's retry resolves through the tunnel instead.
                if (!matched && !kept && name is not null && tunnelApps is not null && tunnelApps.IsTunneled(name))
                {
                    InvalidateName(name);
                    var servfail = DnsMessage.BuildServFail(query);
                    respond(servfail);

                    return;
                }

                // A rescued answer is served but never cached, so the tunnel resolver is asked again next time.
                if (!rescued && !tunnelAddress)
                {
                    StoreInCache(name, type, shared);
                }

                // Followers share the leader's buffer; answer each client with its own transaction id.
                response = ApplyTransactionId(shared, query);

                var addresses = name is null ? [] : DnsMessage.Addresses(shared).Select(a => a.ToString()).ToList();

                // Feed the app-promotion hint cache from every real resolution (matched or not), so an app CDN
                // domain in no geo rule still populates the reverse map; a promoted name routes its IPs here.
                if (!result.Stale && name is not null && _tracker is not null && addresses.Count > 0)
                {
                    _tracker.NoteResolution(name, addresses);
                }

                // Routing-log line for a real resolution, written only by the coalescing leader.
                if (!result.Stale && RouteLog.Enabled && name is not null && result.Leader)
                {
                    RouteLog.Note(FormatRouteQuery(name, type, isLocal, direct, matched, appDns, geoMatch, upstream, started, addresses, failure: null));
                }

                outcome = result.Stale
                    ? "the tunnel resolver did not answer, used the last answer temporarily"
                    : rescued
                        ? $"the resolver in the tunnel did not answer, so your own network's resolver was asked instead: {addresses.Count} address(es) in {ElapsedMs(started)} ms"
                        : $"asked {ResolverLabel(isLocal, matched, lanRace, upstream)}, got {addresses.Count} address(es) in {ElapsedMs(started)} ms";
            }

            if (selection != Volatile.Read(ref _selection))
            {
                var failure = DnsMessage.BuildServFail(query);
                respond(failure);
                return;
            }

            // Route a matched domain before answering, or the client's first SYN egresses off-tunnel.
            // Tracking failure is isolated so the answer still goes out; cache hits were already tracked.
            if (matched && !fromCache && (!tunnelAddress || rescued))
            {
                try
                {
                    Track(name!, response, appDns);
                }
                catch (Exception ex)
                {
                    // Route installation failed; the matched domain won't route through the tunnel.
                    _logger.LogWarning(ex, "{Name}: its addresses could not be put in the tunnel; this traffic leaves directly until the next query", name);
                    if (RouteLog.Enabled)
                    {
                        RouteLog.Note($"route FAILED for {name}: {ex.Message}");
                    }
                }
            }

            // Install Direct host routes before the answer leaves, so the client's first packet already egresses the
            // physical path. Runs for cached answers too: a route reclaimed while idle is restored on the next query.
            if (_routing is not null)
            {
                try
                {
                    // A name in the Direct or Block bucket decides for the addresses it answers with, so a range
                    // covering one of them cannot pull it back into the tunnel.
                    var byName = AnswerVerdict(choice.LocalVerdict, isLocal);
                    var addresses = DnsMessage.Addresses(response);
                    // A program kept off the tunnel asked: its addresses take their route past the tunnel before it
                    // opens them.
                    var passed = byName != RouteVerdict.Block && name is not null && addresses.Count > 0 && directApps is not null && await AskedByAsync(directApps, name, started).ConfigureAwait(false);
                    if (directApps is not null && selection != Volatile.Read(ref _selection))
                    {
                        var failure = DnsMessage.BuildServFail(query);
                        respond(failure);
                        return;
                    }

                    foreach (var address in addresses)
                    {
                        if (byName is RouteVerdict.Direct or RouteVerdict.Block)
                        {
                            _routing.Note(address, byName);
                        }
                        else if (passed && GeoIpRanges.TryToNumeric(address, out var numeric))
                        {
                            _routing.NoteDirectApplication(numeric);
                        }
                        else
                        {
                            _routing.Note(address);
                        }
                    }
                }
                catch (Exception ex)
                {
                    _logger.LogDebug(ex, "{Name}: its addresses could not be classified against the routing rules", name);
                }
            }

            // One line per query: what was asked, where it goes, what was done. Followers of a coalesced query
            // repeat the leader's work, so they stay silent.
            if (name is not null && leader && outcome is not null)
            {
                _logger.Log(matched ? LogLevel.Debug : LogLevel.Trace, "{Name} {Type}: {Decision}; {Outcome}",
                    name, TypeLabel(type), decision, outcome);
            }

            // A client of the access point is answered with a stand-in address, so what it opens is terminated
            // here and opened again as a socket of this machine - carried by the same rules, and leaving with
            // the address of the path it takes instead of the one the sharing NAT stamps on everything.
            var names = _clientNames;
            if (isClient && names is not null && name is not null && type == TypeA && DnsMessage.Addresses(response).Count > 0)
            {
                var stand = names.Take(name);
                response = DnsMessage.BuildAAnswer(query, [stand.ToString()], StandInTtlSeconds);
                _logger.LogDebug("{Name}: a client of the access point is answered with {Stand}, so this machine carries what it opens", name, stand);
            }

            // The client keeps the answer no longer than its routes live; with programs the app rules name it keeps
            // nothing, so every ask of theirs passes here and is decided for the program that asked.
            var ttl = directApps is null && tunnelApps is null ? _routeTtlSeconds : 0;
            var capped = DnsMessage.CapTtl(response, ttl);
            respond(capped);
        }
        catch (Exception)
        {
        }
    }

    private async Task<CoalescedResult> ResolveTunnelAsync(string name, int type, byte[] query, bool appDns)
    {
        var result = await CoalesceAsync(name, type, ResolveAsync, tunnel: true).ConfigureAwait(false);
        var temporaryFailure = result.Error is not null
            || result.Response is { Length: >= 12 } reply && (reply[3] & ResponseCodeMask) == ServerFailure;
        if (temporaryFailure && _cache.TryGetValue(CacheKey(name, type), out var entry) && entry.Tunnel
            && CacheTime() - entry.Expiry is >= 0 and < StaleGraceMs && CanTrack(name, appDns))
        {
            var fallback = DnsMessage.CapTtl(entry.Response, 0);
            Track(name, fallback, appDns);
            return new CoalescedResult(fallback, result.Leader, null, Stale: true);
        }

        return result;

        async Task<byte[]> ResolveAsync()
        {
            var selection = Volatile.Read(ref _selection);
            var answer = await _tunnelAsk.AskAsync(query).ConfigureAwait(false);
            if (selection != Volatile.Read(ref _selection))
            {
                return DnsMessage.BuildServFail(query);
            }

            if (!DnsMessage.Settles(answer) || (answer[2] & TruncatedFlag) != 0 || !CanTrack(name, appDns))
            {
                return answer;
            }

            if ((answer[3] & ResponseCodeMask) == NameError)
            {
                _cache.TryRemove(CacheKey(name, TypeA), out _);
                _cache.TryRemove(CacheKey(name, TypeAaaa), out _);
                return answer;
            }

            var family = type == TypeA ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
            var addresses = DnsMessage.Addresses(answer).Where(ip => ip.AddressFamily == family && !IsFakeDnsAddress(ip)).Select(ip => ip.ToString()).ToList();
            if (addresses.Count == 0)
            {
                _cache.TryRemove(CacheKey(name, type), out _);
                return answer;
            }

            try
            {
                _tracker?.Replace(name, addresses);
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Name}: failed to apply the tunnel routes for the new DNS answer", name);
                return DnsMessage.BuildServFail(query);
            }

            var ttl = Math.Min(DnsMessage.MinTtl(answer), MaxCacheSeconds);
            var capped = DnsMessage.CapTtl(answer, ttl);
            StoreInCache(name, type, capped, tunnel: true);
            return capped;
        }
    }

    private bool CanTrack(string name, bool appDns)
    {
        var verdict = NameVerdict(name);
        return verdict == RouteVerdict.Proxy || (appDns && verdict == RouteVerdict.None);
    }

    private void TriggerReachabilityRefresh(string name, CacheEntry entry)
    {
        var now = CacheTime();
        var last = Volatile.Read(ref entry.LastProbe);
        if (_tracker is null || now - last < RevalidateMinIntervalMs
            || Interlocked.CompareExchange(ref entry.LastProbe, now, last) != last)
        {
            return;
        }

        _ = ReachabilityRefreshAsync(name, entry, _tracker);
    }

    private async Task ReachabilityRefreshAsync(string name, CacheEntry entry, DomainTracker tracker)
    {
        if (!await _revalidateSlots.WaitAsync(0).ConfigureAwait(false))
        {
            return;
        }

        try
        {
            var ips = DnsMessage.Addresses(entry.Response).Select(ip => ip.ToString()).ToList();
            var fresh = await FindChangedAddressesAsync(name, ips, _tunnelAsk, _logger).ConfigureAwait(false);
            if (fresh is null || entry.Expiry <= CacheTime()
                || !_cache.TryRemove(new KeyValuePair<string, CacheEntry>(CacheKey(name, TypeA), entry)))
            {
                return;
            }

            tracker.Replace(name, fresh);
            _logger.LogInformation("{Name}: refreshed its DNS addresses to {Ips}", name, string.Join(", ", fresh));
            if (RouteLog.Enabled)
            {
                RouteLog.Note($"heal {name.TrimEnd('.').ToLowerInvariant()}: updated addresses -> [{string.Join(",", fresh)}]");
            }
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Name}: cached addresses could not be refreshed", name);
        }
        finally
        {
            _revalidateSlots.Release();
        }
    }

    /// <summary>
    /// Resolves cached addresses again after a failed TCP probe.
    /// </summary>
    internal static async Task<IReadOnlyList<string>?> FindChangedAddressesAsync(
        string name,
        IReadOnlyList<string> ips,
        NameUpstream resolver,
        ILogger<DnsProxy> logger,
        int probePort = ProbePort)
    {
        if (!await NeedsAddressRefreshAsync(ips, probePort, logger).ConfigureAwait(false))
        {
            return null;
        }

        try
        {
            var response = await resolver.AskAsync(DnsMessage.BuildQuery(name, TypeA)).ConfigureAwait(false);
            if (!DnsMessage.Settles(response) || (response[2] & TruncatedFlag) != 0 || (response[3] & ResponseCodeMask) != 0)
            {
                return null;
            }

            var fresh = DnsMessage.Addresses(response)
                .Where(address => address.AddressFamily == AddressFamily.InterNetwork)
                .Select(address => address.ToString())
                .ToList();

            return fresh.Count > 0 && !SameV4Set(ips, fresh) ? fresh : null;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "{Name}: the tunnel resolver could not refresh its cached addresses", name);
            return null;
        }
    }

    // Checks whether the cached addresses need a fresh DNS answer.
    private static async Task<bool> NeedsAddressRefreshAsync(IReadOnlyList<string> ips, int port, ILogger logger)
    {
        var targets = ips
            .Where(ip => IPAddress.TryParse(ip, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
            .Select(IPAddress.Parse)
            .Distinct();
        using var pending = targets.GetEnumerator();
        using var budget = new CancellationTokenSource(ProbeTimeoutMs);
        var probes = new List<Task<AddressProbe>>(MaxParallelProbes);
        for (var index = 0; index < MaxParallelProbes && pending.MoveNext(); index++)
        {
            probes.Add(ProbeOneAsync(pending.Current, port, logger, budget.Token));
        }
        var connected = false;
        while (probes.Count > 0)
        {
            var done = await Task.WhenAny(probes).ConfigureAwait(false);
            probes.Remove(done);
            var reply = await done.ConfigureAwait(false);
            if (reply == AddressProbe.Refused)
            {
                budget.Cancel();
                return true;
            }

            connected |= reply == AddressProbe.Connected;
            if (!budget.IsCancellationRequested && pending.MoveNext())
            {
                probes.Add(ProbeOneAsync(pending.Current, port, logger, budget.Token));
            }
        }

        return !connected;
    }

    private static async Task<AddressProbe> ProbeOneAsync(IPAddress address, int port, ILogger logger, CancellationToken ct)
    {
        using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return AddressProbe.Connected;
        }
        catch (SocketException ex)
        {
            logger.LogTrace(ex, "TCP probe failed for {Address}", address);
            return ex.SocketErrorCode == SocketError.ConnectionRefused ? AddressProbe.Refused : AddressProbe.Unreachable;
        }
        catch (OperationCanceledException ex)
        {
            logger.LogTrace(ex, "TCP probe ended for {Address}", address);
            return AddressProbe.Unreachable;
        }
    }

    private enum AddressProbe
    {
        Unreachable,
        Connected,
        Refused,
    }

    // True when the fresh v4 answer is the SAME set (order-independent) as the domain's current v4 IPs. Used
    // to tell a transient probe miss (resolver re-confirms these IPs) from a dead edge (resolver moved it), so
    // a congestion blip doesn't evict a still-advertised address.
    private static bool SameV4Set(IReadOnlyList<string> current, IReadOnlyList<string> fresh)
    {
        var curV4 = new HashSet<string>(current.Where(ip => !ip.Contains(':')), StringComparer.OrdinalIgnoreCase);
        var freshV4 = fresh.Where(ip => !ip.Contains(':')).ToList();
        if (freshV4.Count != curV4.Count)
        {
            return false;
        }

        foreach (var ip in freshV4)
        {
            if (!curV4.Contains(ip))
            {
                return false;
            }
        }

        return true;
    }

    // Whether a name resolves via the LAN resolver and stays off the tunnel.
    private bool IsLocalName(string name)
    {
        var n = name.TrimEnd('.').ToLowerInvariant();
        if (n.Length == 0)
        {
            return false;
        }

        if (!n.Contains('.'))
        {
            return true; // single-label intranet hostname
        }

        if (n.EndsWith(".in-addr.arpa", StringComparison.Ordinal))
        {
            // Only private-range reverse-DNS goes to the LAN resolver; IPv6 reverse zones use the normal path.
            return IsPrivateReverseV4(n);
        }

        foreach (var suffix in BuiltinLocalSuffixes.Concat(_staticLocalDomains))
        {
            if (n == suffix || n.EndsWith("." + suffix, StringComparison.Ordinal))
            {
                return true;
            }
        }

        return false;
    }

    // Only RFC1918 / link-local reverse zones are local.
    private static bool IsPrivateReverseV4(string name)
    {
        var body = name[..^".in-addr.arpa".Length].TrimEnd('.');
        var labels = body.Split('.', StringSplitOptions.RemoveEmptyEntries);
        if (labels.Length == 0 || !byte.TryParse(labels[^1], out var o1))
        {
            return false;
        }

        if (o1 == 10)
        {
            return true;
        }

        byte? o2 = labels.Length >= 2 && byte.TryParse(labels[^2], out var b) ? b : null;
        return o1 switch
        {
            192 => o2 == 168,
            172 => o2 is >= 16 and <= 31,
            169 => o2 == 254,
            _ => false,
        };
    }

    private bool TryGetCached(
        string? name,
        int type,
        byte[] query,
        bool tunnel,
        out byte[] response,
        string? owner = null)
    {
        response = [];
        if (name is null)
        {
            return false;
        }

        var key = CacheKey(name, type);
        if (_cache.TryGetValue(key, out var entry) && entry.Tunnel == tunnel && entry.Owner == owner)
        {
            var left = entry.Expiry - CacheTime();
            if (left > 0)
            {
                if (type == TypeA && tunnel)
                {
                    TriggerReachabilityRefresh(name, entry);
                }

                // The client keeps the answer no longer than it lives here.
                response = DnsMessage.CapTtl(entry.Response, (int)(left / 1000));
                if (response.Length >= 2 && query.Length >= 2)
                {
                    response[0] = query[0];
                    response[1] = query[1];
                }

                return true;
            }

            if (tunnel && left > -StaleGraceMs)
            {
                return false;
            }

            _cache.TryRemove(new KeyValuePair<string, CacheEntry>(key, entry));
        }

        return false;
    }

    private void StoreInCache(
        string? name,
        int type,
        byte[] response,
        bool tunnel = false,
        string? owner = null)
    {
        if (name is null)
        {
            return;
        }

        var ttl = DnsMessage.MinTtl(response);
        var lifetime = tunnel ? Math.Min(ttl, MaxCacheSeconds) : Math.Clamp(ttl, MinCacheSeconds, MaxCacheSeconds);
        var seconds = Math.Min(lifetime, _routeTtlSeconds);
        if (ttl <= 0 || seconds <= 0)
        {
            _cache.TryRemove(CacheKey(name, type), out _);
            return;
        }

        if (_cache.Count >= MaxCacheEntries)
        {
            _cache.Clear();
        }

        var now = CacheTime();
        var key = CacheKey(name, type);
        var copy = (byte[])response.Clone();
        var expiry = now + (seconds * 1000L);
        _cache[key] = new CacheEntry(copy, expiry, tunnel, now) { Owner = owner };
    }

    private static string CacheKey(string name, int type)
    {
        return type.ToString(System.Globalization.CultureInfo.InvariantCulture) + "|" + name.TrimEnd('.').ToLowerInvariant();
    }

    private static async Task<byte[]> ForwardAsync(byte[] query, IPAddress upstream, IPAddress? secondary = null, CancellationToken ct = default, uint? via = null)
    {
        var upstreams = secondary is null || secondary.Equals(upstream)
            ? new[] { upstream }
            : new[] { upstream, secondary };
        var deadlineMs = Environment.TickCount64 + UpstreamTimeoutMs;
        SocketException? last = null;
        var idx = 0;
        var missesOnCurrent = 0;
        var firstAttempt = true;
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            var remaining = (int)(deadlineMs - Environment.TickCount64);
            if (remaining <= 0)
            {
                throw last ?? new SocketException((int)SocketError.TimedOut);
            }

            // Retransmit a dropped query after a short wait rather than stalling the whole budget on one lost
            // packet; a fresh socket per attempt lets us fail over between resolvers. The receive is awaited,
            // so a slow/lossy resolver parks a Task, not a pool thread.
            var attemptMs = Math.Min(remaining, UpstreamRetransmitMs);
            var attemptStart = Environment.TickCount64;
            try
            {
                var family = upstreams[idx].AddressFamily;
                using var client = new UdpClient(family);
                if (via is { } index)
                {
                    UnicastInterface.Pin(client.Client, index);
                }

                client.Connect(new IPEndPoint(upstreams[idx], 53));
                client.Send(query, query.Length);
                if (firstAttempt)
                {
                    // One redundant copy up front: the tunnel's lossy underlay drops ~1-in-8 datagrams, so a
                    // second query makes the resolver almost certainly see it within one RTT instead of
                    // waiting out a full retransmit window. The reply leg is covered by the short retransmit.
                    client.Send(query, query.Length);
                }

                using var attemptCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                attemptCts.CancelAfter(attemptMs);
                var result = await client.ReceiveAsync(attemptCts.Token).ConfigureAwait(false);
                return result.Buffer;
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception ex) when (
                ex is OperationCanceledException
                || (ex is SocketException se
                    && se.SocketErrorCode is SocketError.TimedOut
                    or SocketError.HostUnreachable
                    or SocketError.NetworkUnreachable
                    or SocketError.ConnectionReset
                    or SocketError.NoBufferSpaceAvailable
                    or SocketError.OperationAborted))
            {
                last = ex as SocketException ?? new SocketException((int)SocketError.TimedOut);
                firstAttempt = false;
                // Fail over to the secondary resolver after two misses so a resolver blackhole
                // recovers, not just an occasional dropped datagram (retransmit handles that).
                if (upstreams.Length > 1 && ++missesOnCurrent >= 2)
                {
                    idx = (idx + 1) % upstreams.Length;
                    missesOnCurrent = 0;
                }

                // Pace retransmits when the failure returns faster than the window (ICMP
                // unreachable/reset), so bring-up churn doesn't spin the loop.
                var pause = attemptMs - (int)(Environment.TickCount64 - attemptStart);
                if (pause > 0)
                {
                    await Task.Delay(pause, ct).ConfigureAwait(false);
                }
            }
        }
    }

    // Races the query across every LAN resolver and returns the first answer that carries address records, so
    // a censoring provider's NXDOMAIN is passed over when another provider has the name.
    private static async Task<byte[]> ForwardRacedAsync(byte[] query, IReadOnlyList<IPAddress> pool)
    {
        if (pool.Count <= 1)
        {
            return await ForwardAsync(query, pool[0]).ConfigureAwait(false);
        }

        return await RaceAsync([.. pool.Select(Forward)], SettledGraceMs).ConfigureAwait(false);

        Func<CancellationToken, Task<byte[]>> Forward(IPAddress ip) => ct => ForwardAsync(query, ip, secondary: null, ct: ct);
    }

    /// <summary>
    /// Races the forwards for an answer carrying address records, waiting <paramref name="graceMs"/> past a settled one.
    /// </summary>
    internal static async Task<byte[]> RaceAsync(IReadOnlyList<Func<CancellationToken, Task<byte[]>>> forwards, int graceMs)
    {
        using var cts = new CancellationTokenSource();
        var pending = forwards.Select(forward => forward(cts.Token)).ToList();
        var fallback = default(byte[]);
        var lastError = default(Exception);
        var grace = default(Task);
        try
        {
            while (pending.Count > 0)
            {
                var next = Task.WhenAny(pending);
                if (grace is not null && await Task.WhenAny(next, grace).ConfigureAwait(false) == grace)
                {
                    break;
                }

                var done = await next.ConfigureAwait(false);
                pending.Remove(done);
                if (done.Status == TaskStatus.RanToCompletion)
                {
                    var resp = done.Result;
                    if (DnsMessage.Addresses(resp).Count > 0)
                    {
                        return resp;
                    }

                    if (grace is null && DnsMessage.Settles(resp))
                    {
                        fallback = resp;
                        grace = Task.Delay(graceMs, cts.Token);
                    }
                    else
                    {
                        fallback ??= resp;
                    }
                }
                else if (done.Exception is not null)
                {
                    lastError = done.Exception.InnerException ?? done.Exception;
                }
            }
        }
        finally
        {
            cts.Cancel();
        }

        return fallback ?? throw lastError ?? new SocketException((int)SocketError.TimedOut);
    }

    // Runs the upstream query once per in-flight (name,type); only the leader writes the routing-log line.
    private Task<CoalescedResult> ForwardCoalescedAsync(string? name, int type, byte[] query, IPAddress upstream, IPAddress? secondary = null, uint? via = null)
    {
        return IsTunnel(upstream)
            ? CoalesceAsync(name, type, () => _tunnelAsk.AskAsync(query))
            : CoalesceAsync(name, type, () => ForwardAsync(query, upstream, secondary, via: via));
    }

    // Whether an address is the resolver reached through the tunnel.
    private bool IsTunnel(IPAddress upstream)
    {
        return upstream.Equals(_tunnelUpstream) || (_tunnelUpstreamSecondary is not null && upstream.Equals(_tunnelUpstreamSecondary));
    }

    // Puts the tunnel's own adapter on a socket, so a query to its resolver leaves by the tunnel.
    private void PinToTunnel(Socket socket)
    {
        if (_tunnelInterface?.Invoke() is { } index)
        {
            UnicastInterface.Pin(socket, index);
        }
    }

    // The adapter a query to this resolver leaves by: the tunnel's own for its resolver, the routing table's for any other.
    private uint? Via(IPAddress upstream)
    {
        return upstream.Equals(_tunnelUpstream) || upstream.Equals(_tunnelUpstreamSecondary) ? _tunnelInterface?.Invoke() : null;
    }

    // Coalesced LAN-pool race: one racing forward per in-flight (name,type).
    private Task<CoalescedResult> ForwardCoalescedRacedAsync(string? name, int type, byte[] query, IReadOnlyList<IPAddress> pool)
    {
        return CoalesceAsync(name, type, () => ForwardRacedAsync(query, pool));
    }

    // Resolves a tunneled name on the LAN resolver once the tunnel one has gone silent, so a resolver that died -
    // or a route to it that went away - costs one slow query instead of leaving the client with no answer at all.
    // Null when there is no LAN resolver or it does not answer either.
    private async Task<byte[]?> RescueAsync(string? name, int type, byte[] query)
    {
        IReadOnlyList<IPAddress> pool = _lanPool;
        if (pool.Count == 0 && _lanUpstream is { } lan)
        {
            pool = [lan];
        }

        if (pool.Count == 0)
        {
            return null;
        }

        if (!_ending && Interlocked.Increment(ref _rescued) == 1)
        {
            _logger.LogWarning("the resolver in the tunnel stopped answering; names are looked up on your own network's resolver until it responds again, so browsing keeps working");
        }

        var result = pool.Count > 1
            ? await CoalesceAsync(name, type, () => ForwardRacedAsync(query, pool)).ConfigureAwait(false)
            : await CoalesceAsync(name, type, () => ForwardAsync(query, pool[0])).ConfigureAwait(false);
        if (result.Error is not null)
        {
            _logger.LogDebug("{Name}: your own network's resolver did not answer either ({Reason})", name, result.Error.Message);
            return null;
        }

        return result.Response;
    }

    private async Task<CoalescedResult> CoalesceAsync(string? name, int type, Func<Task<byte[]>> forward, bool tunnel = false)
    {
        if (name is null)
        {
            try
            {
                return new CoalescedResult(await forward().ConfigureAwait(false), Leader: true, Error: null);
            }
            catch (Exception ex)
            {
                return new CoalescedResult(Response: null, Leader: true, ex);
            }
        }

        var key = tunnel ? "tunnel|" + CacheKey(name, type) : CacheKey(name, type);
        // GetOrAdd(key, value): the caller whose instance is stored is the leader. The Lazy holds the shared
        // forward Task so concurrent identical misses await one upstream query.
        var mine = new Lazy<Task<byte[]>>(forward, LazyThreadSafetyMode.ExecutionAndPublication);
        var lazy = _inflight.GetOrAdd(key, mine);
        var leader = ReferenceEquals(lazy, mine);
        try
        {
            return new CoalescedResult(await lazy.Value.ConfigureAwait(false), leader, Error: null);
        }
        catch (Exception ex)
        {
            return new CoalescedResult(Response: null, leader, ex);
        }
        finally
        {
            // Remove only our own entry so a racing newcomer's fresh Lazy is left intact.
            _inflight.TryRemove(new KeyValuePair<string, Lazy<Task<byte[]>>>(key, lazy));
        }
    }

    // Outcome of a coalesced forward: response, leader flag, and failure.
    private readonly record struct CoalescedResult(byte[]? Response, bool Leader, Exception? Error, bool Stale = false);

    // Returns a copy of the upstream response carrying the caller's transaction id.
    private static byte[] ApplyTransactionId(byte[] response, byte[] query)
    {
        var copy = (byte[])response.Clone();
        if (copy.Length >= 2 && query.Length >= 2)
        {
            copy[0] = query[0];
            copy[1] = query[1];
        }

        return copy;
    }

    // Routing-log line: resolved addresses, upstream, matched rule, round-trip time.
    private static string FormatRouteQuery(string name, int type, bool isLocal, bool direct, bool matched, bool appDns, DomainMatcher.GeoMatch? geoMatch, IPAddress upstream, long startedTimestamp, IReadOnlyList<string>? ips, string? failure)
    {
        var ms = ElapsedMs(startedTimestamp);
        var decision = isLocal ? "LAN" : direct ? "DIRECT" : matched ? "TUNNEL" : "LOCAL";
        var rule = matched && geoMatch is { } gm ? "  rule=" + RuleLabel(gm) : matched && appDns ? "  rule=app" : string.Empty;
        if (failure is not null)
        {
            return $"{name} {TypeLabel(type)} -> {decision}  FAILED  up={upstream}  {ms}ms{rule}  {failure}";
        }

        var ipText = ips is null || ips.Count == 0
            ? "-"
            : ips.Count <= 6 ? string.Join(",", ips) : string.Join(",", ips.Take(6)) + $" +{ips.Count - 6} more";
        return $"{name} {TypeLabel(type)} -> {decision}  ip={ipText}  up={upstream}  {ms}ms{rule}";
    }

    // Milliseconds since a Stopwatch timestamp.
    private static long ElapsedMs(long from) => (long)System.Diagnostics.Stopwatch.GetElapsedTime(from).TotalMilliseconds;

    // DNS record type -> label that says what the client asked for; unknown types fall back to "typeNN".
    private static string TypeLabel(int type) => type switch
    {
        1 => "A/IPv4",
        28 => "AAAA/IPv6",
        65 => "HTTPS/SVCB",
        5 => "CNAME",
        12 => "PTR",
        15 => "MX",
        16 => "TXT",
        33 => "SRV",
        2 => "NS",
        6 => "SOA",
        _ => "type" + type.ToString(System.Globalization.CultureInfo.InvariantCulture),
    };

    // Why this name is sent where it is sent, in words.
    private static string DecisionLabel(bool isLocal, bool direct, bool appDns, DomainMatcher.GeoMatch? geoMatch)
    {
        if (isLocal)
        {
            return "a name of your own network";
        }

        if (direct)
        {
            return "matches a direct rule, which keeps it off the tunnel";
        }

        if (geoMatch is { } match)
        {
            return $"matches the tunnel rule {RuleLabel(match)}";
        }

        return appDns ? "belongs to an app you route through the tunnel" : "matches no rule";
    }

    // Which resolver the query was sent to, and by which path.
    private string ResolverLabel(bool isLocal, bool matched, bool raced, IPAddress upstream)
    {
        if (raced)
        {
            return "every resolver of your provider at once";
        }

        var kind = isLocal ? "your network's resolver"
            : matched ? _network ? "your network's resolver, which the names through the tunnel are left to" : "the resolver inside the tunnel"
            : "your provider's resolver";
        return $"{kind} {upstream}";
    }

    // The matched geo rule as "<kind>:<value>" (e.g. "domain:openai.com").
    private static string RuleLabel(DomainMatcher.GeoMatch match) => match.Kind switch
    {
        GeoDomainKind.Full => "full:" + match.Value,
        GeoDomainKind.Domain => "domain:" + match.Value,
        GeoDomainKind.Plain => "plain:" + match.Value,
        GeoDomainKind.Regex => "regex:" + match.Value,
        _ => match.Value,
    };

    private void Track(string name, byte[] response, bool appDns)
    {
        var ips = new List<string>();
        foreach (var ip in DnsMessage.Addresses(response))
        {
            if (!IsFakeDnsAddress(ip))
            {
                ips.Add(ip.ToString());
            }
        }

        // Re-check membership at Add time: the rules may have swapped (a list edit) between the match that routed
        // this query here and now - do not (re-)route a domain that just left the routing lists or that a Direct or
        // Block rule now claims. An app-tunnel name has no geo rule, so it routes on the app decision alone.
        if (ips.Count > 0 && CanTrack(name, appDns))
        {
            // Hot path: add-only union with the cache; a partial answer never drops a working IP.
            _tracker?.Add(name, ips);
        }
    }

    private bool IsFakeDnsAddress(IPAddress address) => _fakeDns.Any(range => range.Contains(address));

    /// <summary>
    /// Proactively resolves the rule's resolvable hostnames through the tunnel resolver and installs their
    /// routes, so an app holding a pre-tunnel cached IP is tunnelled without a DNS query reaching the proxy.
    /// </summary>
    public async Task SeedRoutesAsync(CancellationToken ct)
    {
        if (_tracker is null)
        {
            return;
        }

        var tracker = _tracker;

        // Resolve only rule hosts the DB-cache warm start did not already restore.
        await tracker.WarmStartCompleted.WaitAsync(ct);

        var hosts = new HashSet<string>(StringComparer.Ordinal);
        foreach (var host in RuleHosts(_domains))
        {
            if (!tracker.IsTracked(host) && NameVerdict(host) == RouteVerdict.Proxy)
            {
                hosts.Add(host);
            }
        }

        if (hosts.Count == 0)
        {
            return;
        }

        using var gate = new SemaphoreSlim(8);
        await Task.WhenAll(hosts.Select(h => ResolveOneAsync(gate, tracker, h, ct)));
    }

    private async Task ResolveOneAsync(SemaphoreSlim gate, DomainTracker tracker, string host, CancellationToken ct)
    {
        await gate.WaitAsync(ct);
        try
        {
            for (var attempt = 0; attempt < 3 && !ct.IsCancellationRequested; attempt++)
            {
                if (attempt > 0)
                {
                    try
                    {
                        await Task.Delay(2000, ct);
                    }
                    catch (OperationCanceledException)
                    {
                        return;
                    }
                }

                try
                {
                    var ips = new List<IPAddress>();
                    await CollectAddressesAsync(host, 1, ips);
                    if (!_stripV6)
                    {
                        await CollectAddressesAsync(host, 28, ips);
                    }

                    if (ips.Count > 0)
                    {
                        // Seed/pre-resolve is add-only. Re-check membership at Add time: a long seed retry can
                        // complete after a later list edit dropped this host or gave it to a Direct or Block rule
                        // (and after PruneDepartedDomains ran), which would otherwise re-install a zombie route.
                        if (NameVerdict(host) == RouteVerdict.Proxy)
                        {
                            tracker.Add(host, ips.Select(a => a.ToString()).ToList());
                        }

                        return;
                    }
                }
                catch (Exception)
                {
                }
            }

            // All attempts exhausted without an answer; the rule host could not be pre-resolved.
            if (!ct.IsCancellationRequested)
            {
                _logger.LogWarning("{Host}: could not be resolved through the tunnel; it will be tried again when something asks for it", host);
                if (RouteLog.Enabled)
                {
                    RouteLog.Note($"seed UNREACHABLE {host}");
                }
            }
        }
        finally
        {
            gate.Release();
        }
    }

    // Hands one name to the tunnel that owns it and waits for the addresses it put on itself.
    private async Task<IReadOnlyList<string>> AskOwnerAsync(string owner, string name)
    {
        var carry = _lentCarry;
        if (carry is null)
        {
            return [];
        }

        try
        {
            return await carry(owner, name).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Name}: {Owner} did not answer the DNS request", name, owner);
            return [];
        }
    }

    // Asks the resolver behind the tunnel for a name the system got past this proxy. Where none of the addresses the
    // system got is among the real ones, they were given in place of them: connections to them go through the gateway,
    // and the name keeps the real addresses.
    private async Task CheckSubstitutionAsync(string name, IReadOnlyList<IPAddress> seen)
    {
        var now = Environment.TickCount64;
        if (_substitutionChecks.TryGetValue(name, out var last) && now - last < SubstitutionCheckMs)
        {
            return;
        }

        if (_substitutionChecks.Count >= SubstitutionChecksHeld)
        {
            _substitutionChecks.Clear();
        }

        _substitutionChecks[name] = now;
        try
        {
            var real = new List<IPAddress>();
            await CollectAddressesAsync(name, TypeA, real).ConfigureAwait(false);
            var given = SubstitutedAddresses.Of(seen, real);
            if (given.Count == 0)
            {
                return;
            }

            foreach (var address in given)
            {
                if (_substituted!.Add(address))
                {
                    _logger.LogInformation("{Name}: the system got {Address} for it, which the resolver in the tunnel does not give, so connections to that address go into the gateway and are opened again by name", name, address);
                }
            }

            _tracker?.Replace(name, [.. real.Select(ip => ip.ToString())]);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Name}: the resolver in the tunnel was not asked whether the system got a real answer for it", name);
        }
    }

    private async Task CollectAddressesAsync(string host, int type, List<IPAddress> ips)
    {
        var query = DnsMessage.BuildQuery(host, type);
        var response = await _tunnelAsk.AskAsync(query).ConfigureAwait(false);
        if (!DnsMessage.Settles(response) || (response[2] & TruncatedFlag) != 0 || (response[3] & ResponseCodeMask) != 0)
        {
            return;
        }

        var family = type == TypeA ? AddressFamily.InterNetwork : AddressFamily.InterNetworkV6;
        foreach (var ip in DnsMessage.Addresses(response))
        {
            if (ip.AddressFamily == family)
            {
                ips.Add(ip);
            }
        }
    }
}
