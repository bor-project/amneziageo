using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Linux.Engine;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// The peer's last handshake in unix seconds and the bytes it has carried.
/// </summary>
internal readonly record struct PeerCounters(long HandshakeUnix, long RxBytes, long TxBytes);

/// <summary>
/// A refused connect: what it was refused for, and the text that says it.
/// </summary>
internal readonly record struct TunnelFailure(ConnectFailureReason Reason, string Detail);

/// <summary>
/// Brings the amneziawg-go interface up and down over UAPI and iproute2, and applies the routing rules the
/// connection runs under.
/// </summary>
internal sealed partial class TunnelController : IDisposable
{
    private const string TunDevice = "/dev/net/tun";
    private const string Loopback = "127.0.0.1";
    private const int HandshakeWaitSeconds = 30;
    private const int KeepaliveSeconds = 25;
    private static readonly TimeSpan FirstAddressBudget = TimeSpan.FromSeconds(6);
    private static readonly TimeSpan AlternateAddressBudget = TimeSpan.FromSeconds(12);

    private readonly string _enginePath;
    private readonly string _iface;
    private readonly AgentLog _log;
    private AwgDaemon? _daemon;
    private IProxyTransportSession? _carrier;
    private ResolvedTransportProxy? _proxySelection;
    private IPAddress? _proxyAddress;
    private DnsRouter? _dns;
    private Task _resolverTask = Task.CompletedTask;
    private RoutingCache? _cache;
    private IReadOnlyList<string> _configNetworks = [];
    private StandingBasis? _standingBasis;
    private StandingRanges _standing = StandingRanges.None;
    private IReadOnlyList<string> _appRules = [];
    private IRouteMemory? _memory;
    private AppTunnel? _apps;
    private DirectPath? _direct;
    private AppBypass? _bypass;
    private IReadOnlyList<string> _bypassRules = [];
    private bool _allUdp;
    private string? _peerAddress;
    private CancellationTokenSource? _sessionCts;
    private CancellationTokenSource? _signalCts;
    private string? _pinnedEndpoint;
    private string? _pinnedHop;
    private string _sessionConfig = string.Empty;
    private bool _split;
    private bool _usesServerRoutes;
    // The name servers of the network of the machine past a full tunnel, where the config leaves the names through the
    // tunnel to them.
    private IReadOnlyList<string> _networkResolvers = [];
    private bool _resolverApplied;
    // The VPNs of other programs beside this tunnel.
    private OtherVpns? _others;
    private bool _inboundBlocked;
    private IReadOnlyList<string> _inboundRoutes = [];

    private ServerOffer? _sessionOffer;
    private SignalPlace? _signal;
    private IReadOnlyList<string> _signalRoutes = [];
    private IReadOnlyList<string> _standingRoutes = [];
    private bool _returnRouted;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public TunnelController(string enginePath, string interfaceName, AgentLog log)
    {
        _enginePath = enginePath;
        _iface = interfaceName;
        _log = log;
        ResolvConf.RestoreAsync(interfaceName, log).GetAwaiter().GetResult();
        // Drops the refusals, the routes and the applications past the tunnel and the hold on inbound connections a
        // killed run left standing: a session that lets the tunnel in lays no table of its own, so nothing else would
        // lift that one.
        BlockFirewall.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();
        DirectPath.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();
        AppBypass.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();
        InboundFirewall.RemoveAsync(CancellationToken.None).GetAwaiter().GetResult();
    }

    /// <summary>
    /// What takes the session down when its server asks for it; the token is the one of the session asked.
    /// </summary>
    public Func<CancellationToken, Task>? ServerAskedDown { get; set; }
    public Func<CancellationToken, Task>? ServerRoutingChanged { get; set; }

    /// <summary>
    /// Asks the server of the session where its websocket front stands now; null when it offers none.
    /// </summary>
    public Func<CancellationToken, Task<WsEndpoint?>>? FrontAsker { get; set; }

    /// <summary>
    /// The address the engine dials: the server, or the front of the websocket the tunnel rides.
    /// </summary>
    public string? EndpointAddress { get; private set; }

    /// <summary>
    /// Takes the session to a tunnel without the websocket when its server offers no front any more.
    /// </summary>
    public Func<Task>? FrontGone { get; set; }

    /// <summary>
    /// The device the tunnel stands on.
    /// </summary>
    public string Device => _iface;

    /// <summary>
    /// Whether the tunnel interface is up.
    /// </summary>
    public bool Running => _daemon is { Running: true } || XrayReady;

    /// <summary>
    /// Transport of the running session.
    /// </summary>
    public RunningTransportProxy? RunningTransport { get; private set; }

    /// <summary>
    /// How the running tunnel routes traffic.
    /// </summary>
    public string Mode { get; private set; } = "(down)";

    /// <summary>
    /// How the running tunnel routes, as the journal reads it.
    /// </summary>
    public string RoutingMode { get; private set; } = string.Empty;

    /// <summary>
    /// Routing list in force, empty when none is assigned.
    /// </summary>
    public string ListName { get; private set; } = string.Empty;

    /// <summary>
    /// The name that last resolved the address, empty when none did.
    /// </summary>
    public string NameOf(string address)
    {
        return _dns?.NameOf(address) ?? string.Empty;
    }

    /// <summary>
    /// The names a block rule refused, each with the seconds since its refusal.
    /// </summary>
    public IReadOnlyList<(string Name, int IdleSeconds)> RefusedNames()
    {
        return _dns?.Refused(Cache?.TtlSeconds ?? 0) ?? [];
    }

    /// <summary>
    /// Address ranges advertised to the engine when the tunnel came up.
    /// </summary>
    public IReadOnlyList<string> Advertised { get; private set; } = [];

    /// <summary>
    /// Destinations holding a route into the tunnel right now; in a full tunnel only an address a name sends
    /// through it past a direct range has to earn one.
    /// </summary>
    public IReadOnlyCollection<string> Tunneled => Routed(RoutePlan.Tunnel);

    /// <summary>
    /// Destinations pinned to the physical hop right now; in a split they follow it without a route.
    /// </summary>
    public IReadOnlyCollection<string> Bypassed => Routed(RoutePlan.Bypass);

    /// <summary>
    /// Brings the tunnel up from a wg-quick config under the given rules; returns null on success or the reason
    /// it was refused.
    /// </summary>
    public async Task<TunnelFailure?> UpAsync(string configText, TunnelRouting routing, TunnelOptions options, CancellationToken ct)
    {
        if (options.Offer is null && OfferedRoutes.Required(configText))
        {
            return new TunnelFailure(ConnectFailureReason.ServerRoutesUnavailable, OfferedRoutes.Unavailable);
        }

        var xray = XrayClientProfile.Read(configText);
        var isXray = xray is not null;
        var serverPlan = ServerRoutePlan.Resolve(options.Offer, options.Transport, isXray, dnsLocked: options.DnsLocked);
        var serverRoutes = serverPlan is { UseRoutes: true };
        routing = routing.Apply(serverPlan);
        if (serverPlan is { Resolvers.Length: > 0 })
        {
            options = options with { Dns = serverPlan.ApplyDns(options.Dns), DnsTransport = DnsTransports.Plain };
        }

        if (xray is not null)
        {
            return await UpXrayAsync(xray, routing, options, ct).ConfigureAwait(false);
        }

        if (serverPlan is not null)
        {
            configText = WgConfigEditor.ApplyAllowedIps(configText, serverPlan.Addresses);
        }

        var front = options.ProxyChosen
            ? options.Proxy?.Record.Proxy.Transport == "websocket" ? WsEndpoint.From(options.Proxy) : (WsEndpoint?)null
            : options.Transport?.UseWebSocket == true ? WsEndpoint.Of(configText, options.Offer, options.Transport) : null;
        var carried = front is not null || options.Proxy?.Record.Proxy.Transport is "http" or "xhttp" or "quic";
        var blocker = Preflight(carried);
        if (blocker is { } refused)
        {
            _log.Warn("tunnel", $"connect refused: {refused.Detail}");
            return refused;
        }

        var ipv6 = Ipv6Plan.Enabled(options.Transport, configText);
        var tunnelText = Ipv6Plan.ForTunnel(configText, ipv6);
        var endpoints = carried ? [] : await ResolveEndpointsAsync(tunnelText, ct).ConfigureAwait(false);
        var endpointIp = endpoints.FirstOrDefault()?.Address.ToString();
        var resolved = endpoints.Count == 0 ? tunnelText : WgConfigEditor.SetEndpoint(tunnelText, endpoints[0].ToString());
        var carrier = await CarrierAsync(front, options.Proxy, options.ProxyChosen, configText, ct).ConfigureAwait(false);
        await using var releaseCarrier = carrier.ConfigureAwait(false);
        if (carrier.Refusal is { } refusal)
        {
            _log.Warn("tunnel", $"connect refused: {refusal.Detail}");
            return refusal;
        }

        // The size is read off the link to the server, which the carrier is about to hide behind the loopback.
        var underlay = resolved;
        var physicalPort = carried ? options.Proxy?.Record.Proxy.Port ?? front?.Port ?? 0 : ConfigServices.EndpointPort(configText);
        if (carrier.LocalPort > 0)
        {
            // The engine dials the carrier instead of the server, and the address that has to stay outside the
            // tunnel is the front's, not the endpoint's.
            endpointIp = carrier.Address;
            resolved = WgConfigEditor.SetEndpoint(resolved, $"{Loopback}:{carrier.LocalPort}");
            if (physicalPort > 0 && IPAddress.TryParse(endpointIp, out var address))
            {
                underlay = WgConfigEditor.SetEndpoint(underlay, new IPEndPoint(address, physicalPort).ToString());
            }
        }
        else if (endpointIp is null && WgConfigEditor.GetEndpoint(configText) is { Length: > 0 } named)
        {
            // The engine takes an address and nothing else, so a name left unresolved would come back as errno -22.
            return new TunnelFailure(ConnectFailureReason.UnderlayUnreachable, $"{named} does not resolve, so there is no address to dial");
        }

        EndpointAddress = endpointIp;

        var split = routing.Split && (serverRoutes || routing.HasRules);
        var hasRules = routing.HasRules;
        routing = AroundLocal(routing);
        var vpnDns = VpnDns.Pick(options.Dns, options.Offer?.Dns(), WgConfigEditor.GetDns(resolved), Beside());
        var tunnelResolvers = TunnelResolvers(vpnDns.Network ? [] : vpnDns.Servers);

        // The resolver asked over HTTPS rides the tunnel as well, or its answers are no safer than the plain ones; the
        // network of the machine answers the names through the tunnel past it where the config picks it.
        IReadOnlyList<IPAddress> resolverRoutes = vpnDns.Network
            ? []
            : DnsTransports.Of(options.DnsTransport) == DnsTransports.Plain
                ? tunnelResolvers
                : [.. tunnelResolvers, DohResolver.DefaultAddress];
        var startupRoutes = split ? resolverRoutes.Select(server => $"{server}/32").ToList() : [];
        if (serverRoutes)
        {
            startupRoutes = startupRoutes.Union(routing.ProxyRoutes).ToList();
        }

        IReadOnlyList<string> resolverRanges = [.. startupRoutes];

        // Inbound access: what the tunnel may reach this machine from. Off by default.
        var inboundRoutes = TunnelInbound.Of(resolved, options.Transport, options.Offer);
        _sessionOffer = options.Offer;
        foreach (var inbound in inboundRoutes)
        {
            if (!startupRoutes.Contains(inbound))
            {
                startupRoutes.Add(inbound);
            }
        }

        // The server takes the tunnel down by a signal from its own address inside it: the way back to that
        // address stands from the start.
        var signal = TunnelSignal.Of(options.Offer, resolved, ipv6, options.Transport?.AllowSignal != false);
        IReadOnlyList<string> signalRoutes = signal?.Routes ?? [];
        foreach (var route in signalRoutes)
        {
            if (!startupRoutes.Contains(route))
            {
                startupRoutes.Add(route);
            }
        }

        // The ranges the list keeps on the interface beside the resolvers and the inbound access: the way back for
        // access from the tunnel, the ranges its rules name outright and the networks the configuration reaches.
        var infrastructure = new HashSet<string>(startupRoutes, StringComparer.Ordinal);
        var ownNetworks = split && !serverRoutes ? PrivateNetworks.ForTunnel(resolved, PrivateNetworks.Local(_iface)) : [];
        var standing = StandingRanges.Of(routing.ProxyRoutes, routing.Rules, split, inboundRoutes.Count > 0, ownNetworks, infrastructure);
        _configNetworks = standing.Networks;
        foreach (var range in standing.All)
        {
            if (!startupRoutes.Contains(range))
            {
                startupRoutes.Add(range);
            }
        }

        var inboundReturn = standing.Return;

        var declared = WgConfigEditor.GetAllowedIps(resolved);
        var selected = AllowedIpsResolver.Build(split, declared, startupRoutes);
        if (serverRoutes)
        {
            selected = selected.Union(startupRoutes).ToArray();
        }
        var allowedIps = selected.Where(range => ipv6 || !range.Contains(':', StringComparison.Ordinal)).ToList();
        // Split advertises almost nothing at first, so without a keepalive the peer would only be greeted once
        // some destination had already earned its route - and the name rules that earn it need the tunnel first.
        var config = WgConfigEditor.EnsurePersistentKeepalive(WgConfigEditor.ApplyAllowedIps(resolved, allowedIps), KeepaliveSeconds);

        var uapi = WgQuickToUapi.Convert(config);
        if (uapi is null)
        {
            return Refused("the configuration carries no usable [Interface] PrivateKey");
        }

        await DownAsync(ct).ConfigureAwait(false);
        var raised = false;
        try
        {
            TakeCarrier(carrier);
            _proxySelection = options.Proxy;
            RunningTransport = RunningTransportProxy.From(options.Proxy, configText);

            // Read before the tunnel routes land, while the machine's own path is the only one there is.
            var hop = await PhysicalHopAsync(ct).ConfigureAwait(false);
            var lanResolvers = options.LocalResolvers.Count > 0 ? options.LocalResolvers : LanResolvers(hop.Via);

            // The servers of the other VPNs stay reachable past this tunnel, like its own.
            _others = new OtherVpns(lanResolvers, _log);
            await _others.LayServerRoutesAsync(hop.Via, hop.Dev, ct).ConfigureAwait(false);

            // The network of the machine answers the names through the tunnel past it where the config picks it; a range of a
            // split list may cover its resolvers as well.
            _networkResolvers = vpnDns.Network
                ? [.. lanResolvers.Where(server => server.AddressFamily == AddressFamily.InterNetwork && !IPAddress.IsLoopback(server)).Select(server => $"{server}/32")]
                : [];
            routing = WithNetworkResolvers(routing);

            var daemon = new AwgDaemon(_enginePath, _iface);
            try
            {
                daemon.Start();
                if (daemon.ReclaimedOrphan)
                {
                    _log.Warn("tunnel", $"{_iface} was still held by the engine of a run that was killed; it is taken back");
                }

                if (!await WaitForSocketAsync(daemon, ct).ConfigureAwait(false))
                {
                    daemon.Dispose();
                    return Refused($"amneziawg-go did not open {daemon.SocketPath}; its output is on the agent console");
                }

                await daemon.ConfigureAsync(uapi, ct).ConfigureAwait(false);
                _daemon = daemon;
                _log.Info("tunnel", $"{_iface} configured, endpoint {endpointIp ?? "(none)"}");
            }
            catch (Exception ex)
            {
                _log.Error("tunnel", "engine start failed", ex);
                daemon.Dispose();
                return Refused($"engine start failed: {ex.Message}");
            }

            // Past this point the engine and its routes stand: whatever fails takes them down with it, so a refused
            // connect never leaves a tunnel that carries traffic under no rules.
            try
            {
                var spare = carried ? carrier.Alternate : endpoints.ElementAtOrDefault(1)?.Address;
                var alternate = spare is null ? null : await EndpointRouteAsync(spare.ToString(), ct).ConfigureAwait(false);
                var failure = await ApplyNetworkAsync(config, allowedIps, endpointIp, MtuPlan.ResolveForLink(options.Transport, underlay), ct).ConfigureAwait(false);
                if (failure is not null)
                {
                    await DownAsync(ct).ConfigureAwait(false);
                    return Refused(failure);
                }

                if (spare is not null && alternate is not null && !await AddressAnsweredAsync(FirstAddressBudget, ct).ConfigureAwait(false))
                {
                    var point = new IPEndPoint(spare, physicalPort);
                    Func<CancellationToken, Task<PendingCarrier>>? open = carried
                        ? token => StartCarrierAsync(front, options.Proxy, options.ProxyChosen, configText, spare, true, token)
                        : null;
                    var replacement = await MoveEndpointAsync(daemon, uapi, config, point, alternate, open, ct).ConfigureAwait(false);
                    if (replacement is not null)
                    {
                        config = replacement;
                        endpointIp = alternate.Address;
                        EndpointAddress = endpointIp;
                        var mtu = MtuPlan.ResolveForLink(options.Transport, WgConfigEditor.SetEndpoint(underlay, point.ToString()));
                        var changed = await Shell.RunAsync("ip", ct, "link", "set", "dev", _iface, "mtu", mtu.ToString(CultureInfo.InvariantCulture)).ConfigureAwait(false);
                        if (changed.ExitCode != 0)
                        {
                            _log.Warn("tunnel", $"the MTU of the alternate address was not applied: {changed.Output}");
                        }
                    }
                }

                // Applies the inbound sources of the session.
                _inboundBlocked = (inboundRoutes.Count == 0 || _sessionOffer?.HasInboundAccess == true)
                    && await InboundFirewall.ApplyAsync(_iface, signal, _log, ct, inboundRoutes).ConfigureAwait(false);
                if (_sessionOffer?.HasInboundAccess == true && !_inboundBlocked)
                {
                    await DownAsync(ct).ConfigureAwait(false);
                    return Refused("the inbound access policy could not be applied");
                }

                // In a container the connections that come in beside the tunnel are answered the way they came.
                _returnRouted = ContainerHost.Detected && hop is ({ } via, { } dev)
                    && await ReturnPath.ApplyAsync(_iface, via, dev, _log, ct).ConfigureAwait(false);

                Advertised = allowedIps;
                _sessionConfig = configText;
                Mode = split ? $"split ({routing.ListName})" : hasRules ? $"full ({routing.ListName})" : "full";
                RoutingMode = Token(split, hasRules);
                ListName = routing.ListName;
                _split = split;
                _usesServerRoutes = serverRoutes;
                var applier = new LinuxRouteApplier(_iface, PeerKeyHex(config), daemon, hop.Via, hop.Dev, allowedIps, endpointIp, _log);
                _standingBasis = new StandingBasis(ownNetworks, resolverRanges, [.. resolverRoutes.Select(server => server.ToString())], applier);
                _inboundRoutes = inboundRoutes;
                _signal = signal;
                _signalRoutes = signalRoutes;
                _standing = standing;
                _standingRoutes = [.. inboundRoutes, .. signalRoutes, .. standing.All];
                // All UDP belongs to a split: a full tunnel already carries every datagram.
                var allUdp = split && routing.AllUdp;
                // The ranges of the list take the mark in a split alone: a full tunnel already carries them.
                var marked = split && !serverRoutes ? SteeringRules.Carried(routing.ProxyRoutes, routing.DirectRoutes, routing.BlockRoutes) : null;
                // The resolver addresses are handed over as pinned: a list range that covers one would otherwise make the
                // cache own its route and reclaim it as idle, taking the tunnel's own name lookups down with it.
                IReadOnlyList<string> pinned = [.. resolverRoutes.Select(server => server.ToString()), .. inboundRoutes, .. signalRoutes, .. inboundReturn];
                var past = SteeringRules.Bypassed(routing.DirectRoutes, routing.BlockRoutes, endpointIp is null ? pinned : [.. pinned, endpointIp]);
                _apps = await AppTunnel.TryStartAsync(_iface, routing.TunnelApps,
                    [.. routing.DirectRoutes, .. routing.BlockRoutes], marked, [], past, allUdp, endpointIp, _log, ct).ConfigureAwait(false);
                _appRules = routing.TunnelApps;
                _allUdp = allUdp && _apps is not null;
                applier.Attach(_apps);
                if (_apps is not null && !applier.CarryEverything())
                {
                    _log.Warn("apps", "the peer would not take the whole range, so the applications reach only what the rules "
                        + "already advertised");
                }
                // Hands the cache what the previous session used most; loading and writing back happen on its own loop.
                // In a split the far end of a connection this machine took in earns no route: its answers go back the way
                // the connection came.
                var cache = new RoutingCache(applier, new ProcNet(split), split, Proxied(routing), routing.DirectRoutes, routing.BlockRoutes, options.RouteTtlSeconds, new AgentLogger<RoutingCache>(_log, "route"), pinned, directStanding: !split);
                cache.Spare(WgConfigEditor.GetAddresses(config).Select(Host).OfType<IPAddress>());
                _cache = cache;
                applier.Follow(cache.Classify);
                _peerAddress = endpointIp;
                await RefuseAsync(cache, routing, ct).ConfigureAwait(false);
                // A split leaves the direct ranges on the path of the machine as it is.
                _direct = !split && hop is ({ } gateway, { } device) ? new DirectPath(gateway, device, _log) : null;
                await PassAsync(cache, routing, ct).ConfigureAwait(false);
                _bypass = await BypassAsync(routing, split, hop, ct).ConfigureAwait(false);
                _bypassRules = split ? [] : routing.DirectApps;
                if (!serverRoutes && _memory is { } memory)
                {
                    cache.SetMemory(memory);
                }

                _sessionCts = new CancellationTokenSource();
                _ = Task.Run(() => cache.RunAsync(_sessionCts.Token));
                FollowSignal();

                StartNameRouter(routing with { Split = split }, allowedIps, vpnDns.Network && lanResolvers.Count > 0 ? lanResolvers : tunnelResolvers, lanResolvers, options.DnsTransport, vpnDns.Network);
                var ranges = cache.RangeCounts;
                _log.Info("tunnel", $"routing {Mode}: {allowedIps.Count} range(s) advertised, {ranges.Proxy} range(s) go through the tunnel, {ranges.Direct} stay outside it, {ranges.Block} are refused; each address is decided on first contact and forgotten after {options.RouteTtlSeconds} s unused");
                raised = true;
                return null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Error("tunnel", "routing setup failed; the tunnel is taken down", ex);
                await DownAsync(CancellationToken.None).ConfigureAwait(false);
                return Refused($"routing setup failed: {ex.Message}");
            }
        }
        finally
        {
            if (!raised)
            {
                await DownAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Sets how long a destination keeps its route on the running connection.
    /// </summary>
    public void SetRouteTtl(int seconds) => _cache?.SetTtl(seconds);

    /// <summary>
    /// The transport the resolvers behind the tunnel are reached over, and why that one; empty while no router runs.
    /// </summary>
    public string NameTransport
    {
        get
        {
            if (XrayReady)
            {
                return "Xray";
            }

            return _dns is { Listening: true } router ? router.NameTransport : string.Empty;
        }
    }

    public DnsListenerFailure? DnsFailure => _dns?.Failure;
    public Func<CancellationToken, Task>? DnsChanged { get; init; }

    /// <summary>
    /// Hands over the store the cache keeps its hottest destinations in between sessions.
    /// </summary>
    public void SetRouteMemory(IRouteMemory memory) => _memory = memory;

    /// <summary>
    /// Whether the tunnel is carried inside a websocket.
    /// </summary>
    public bool Carried => _carrier is not null;

    /// <summary>
    /// Binds the tunnel socket to another source port, leaving the session, its routes and its DNS standing. A
    /// NAT that has dropped the mapping keeps discarding what the old port sends. A carried tunnel dials its
    /// carrier on the loopback, where another port changes nothing: its carrier opens another websocket beside
    /// the one in use instead.
    /// </summary>
    public async Task<bool> RebindAsync(CancellationToken ct)
    {
        if (_daemon is not { Running: true } daemon)
        {
            return false;
        }

        if (_carrier is WebSocketProxySession webSocket)
        {
            var renewed = webSocket.Renew();
            _log.Info("tunnel", renewed
                ? $"{_iface} is carried inside a websocket, so another one is opened beside the one in use"
                : $"{_iface} is carried inside a websocket, and its carrier has none in use, or is trying another already");
            return renewed;
        }

        if (_carrier is { } previous && _proxySelection is { } selected && _proxyAddress is { } address)
        {
            var replacement = default(IProxyTransportSession);
            try
            {
                replacement = await StartDatagramCarrierAsync(selected, address, ct).ConfigureAwait(false);
                var peer = PeerKeyHex(_sessionConfig);
                if (string.IsNullOrEmpty(peer))
                {
                    throw new TransportProxyFault("bad-endpoint");
                }

                var endpoint = $"public_key={peer}\nendpoint={Loopback}:{replacement.LocalPort}\n";
                await daemon.ConfigureAsync(endpoint, ct).ConfigureAwait(false);
                _carrier = replacement;
                replacement = null;
                await previous.DisposeAsync().ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Error("tunnel", "the proxy carrier could not be restarted", ex);
                return false;
            }
            finally
            {
                if (replacement is not null)
                {
                    await replacement.DisposeAsync().ConfigureAwait(false);
                }
            }
        }

        try
        {
            await daemon.ConfigureAsync("listen_port=0", ct).ConfigureAwait(false);
            _log.Info("tunnel", $"{_iface} is bound to another source port");
            return true;
        }
        catch (Exception ex)
        {
            _log.Warn("tunnel", $"binding {_iface} to another source port failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// Resolves the server's address again and hands it to the peer, for a server that has moved. A carried
    /// tunnel dials its carrier on loopback and is left to the carrier.
    /// </summary>
    public async Task<bool> RepointAsync(CancellationToken ct, bool repin = false)
    {
        if (_daemon is not { Running: true } daemon || Carried || _sessionConfig.Length == 0)
        {
            return false;
        }

        var endpoints = await ResolveEndpointsAsync(_sessionConfig, ct).ConfigureAwait(false);
        var endpoint = endpoints.FirstOrDefault(one => one.Address.ToString() == EndpointAddress) ?? endpoints.FirstOrDefault();
        var peer = PeerKeyHex(_sessionConfig);
        if (endpoint is null || string.IsNullOrEmpty(peer))
        {
            return false;
        }

        try
        {
            await daemon.ConfigureAsync($"public_key={peer}\nendpoint={endpoint}", ct).ConfigureAwait(false);
            EndpointAddress = endpoint.Address.ToString();
            _log.Info("tunnel", $"{_iface} now dials {endpoint}");
            if (repin)
            {
                await RepinAsync(endpoint.Address, ct).ConfigureAwait(false);
            }

            return true;
        }
        catch (Exception ex)
        {
            _log.Warn("tunnel", $"pointing {_iface} at {endpoint} failed: {ex.Message}");
            return false;
        }
    }

    /// <summary>
    /// The routing cache of the running tunnel, or none when nothing runs.
    /// </summary>
    public RoutingCache? Cache => _cache;

    /// <summary>
    /// Applies edited rules to the running tunnel and drops every verdict taken under the old ones; false when
    /// only a fresh tunnel can carry the change, because the mode decides what the engine was told to accept.
    /// </summary>
    public bool ApplyRules(TunnelRouting routing)
    {
        if (_cache is not { } cache)
        {
            return false;
        }

        if (_usesServerRoutes || (routing.Split && routing.HasRules) != _split)
        {
            return false;
        }

        // The matcher is built with the tunnel, so a changed set of applications waits for the next one.
        if (!new HashSet<string>(_appRules, StringComparer.Ordinal).SetEquals(routing.TunnelApps))
        {
            return false;
        }

        // The mark is armed with the tunnel, so all UDP waits for the next one as well.
        if ((_split && routing.AllUdp) != _allUdp)
        {
            return false;
        }

        // The applications kept past the tunnel are placed with it too.
        IReadOnlyList<string> kept = _split ? [] : routing.DirectApps;
        if (!new HashSet<string>(_bypassRules, StringComparer.Ordinal).SetEquals(kept))
        {
            return false;
        }

        var hasRules = routing.HasRules;
        routing = WithNetworkResolvers(AroundLocal(routing));
        Restand(cache, routing);
        Steer(cache, routing);
        RefuseAsync(cache, routing, CancellationToken.None).GetAwaiter().GetResult();
        // A direct range that left the list goes before the rebuild and a new one comes after it, so an address a
        // name sends through the tunnel past one never stands without its own route.
        Shed(cache, routing);

        // Names take the edit first: the rebuild decides each held address by the name it came with.
        _dns?.ApplyRules(routing);
        cache.Rebuild(Proxied(routing), routing.DirectRoutes, routing.BlockRoutes, address => _dns?.VerdictOf(address) ?? RouteVerdict.None);
        PassAsync(cache, routing, CancellationToken.None).GetAwaiter().GetResult();
        Mode = _split ? $"split ({routing.ListName})" : hasRules ? $"full ({routing.ListName})" : "full";
        RoutingMode = Token(_split, hasRules);
        ListName = routing.ListName;
        return true;
    }

    /// <summary>
    /// Applies inbound access to the running tunnel: the ranges the tunnel reaches this machine at and the table
    /// that holds it off; false when no session stands to take the change.
    /// </summary>
    public async Task<bool> ApplyInboundAsync(ConfigTransport? transport, TunnelRouting routing, CancellationToken ct, ServerOffer? offer = null)
    {
        if (_cache is not { } cache || _standingBasis is null)
        {
            return false;
        }

        _sessionOffer = offer ?? _sessionOffer;
        var signal = TunnelSignal.Of(_sessionOffer, _sessionConfig, Ipv6Plan.Enabled(transport, _sessionConfig), transport?.AllowSignal != false);
        var signalChanged = !TunnelSignal.Same(_signal, signal);
        if (signalChanged)
        {
            _signal = signal;
            _signalRoutes = signal?.Routes ?? [];
        }

        var wanted = TunnelInbound.Of(_sessionConfig, transport, _sessionOffer);
        var block = wanted.Count == 0;
        if (block)
        {
            await BlockInboundAsync(true, ct, refresh: signalChanged).ConfigureAwait(false);
        }

        _inboundRoutes = wanted;
        routing = WithNetworkResolvers(AroundLocal(routing));
        Restand(cache, routing);
        await RefuseAsync(cache, routing, ct).ConfigureAwait(false);
        await PassAsync(cache, routing, ct).ConfigureAwait(false);
        if (!block)
        {
            await BlockInboundAsync(false, ct).ConfigureAwait(false);
        }

        if (signalChanged)
        {
            FollowSignal();
        }

        _log.Info("tunnel", $"{_iface} takes what arrives from the tunnel at: {(wanted.Count == 0 ? "nothing" : string.Join(", ", wanted))}");
        return true;
    }

    // Hands the kernel the ranges of the edited list the marks go by, raising the path of the tunnel ones when they
    // are its first; what the cache holds off the tunnel stays off it.
    private void Steer(RoutingCache cache, TunnelRouting routing)
    {
        if (_standingBasis is not { } basis)
        {
            return;
        }

        var past = Past(cache, routing);
        if (!_split)
        {
            _apps?.Reload([], [], past);
            return;
        }

        var ranges = SteeringRules.Carried(routing.ProxyRoutes, routing.DirectRoutes, routing.BlockRoutes);
        var held = cache.Snapshot()
            .Where(one => one.Plan == RoutePlan.Permit)
            .Select(one => AppTunnel.Numeric(one.Address))
            .ToList();
        if (_apps is { } apps)
        {
            basis.Applier.Shore(ranges);
            if (!apps.Reload(ranges, held, past))
            {
                return;
            }
        }
        else
        {
            if (ranges.Count == 0)
            {
                return;
            }

            _apps = AppTunnel.TryStartAsync(_iface, routing.TunnelApps, [.. routing.DirectRoutes, .. routing.BlockRoutes],
                ranges, held, past, false, _peerAddress, _log, CancellationToken.None).GetAwaiter().GetResult();
            basis.Applier.Attach(_apps);
            if (_apps is null)
            {
                return;
            }

            if (!basis.Applier.CarryEverything())
            {
                _log.Warn("routing", "the peer would not take the whole range, so the ranges of the list reach only what the rules already advertised");
            }
        }

        basis.Applier.Rearm();
        cache.Reinstall();
    }

    // Raises the path past the tunnel for the applications the list keeps direct; a split leaves them to its rules
    // by address.
    private async Task<AppBypass?> BypassAsync(TunnelRouting routing, bool split, (string? Via, string? Dev) hop, CancellationToken ct)
    {
        if (routing.DirectApps.Count == 0)
        {
            return null;
        }

        if (split)
        {
            _log.Info("apps", $"the {routing.DirectApps.Count} application(s) the list keeps direct follow its rules by address: only a tunnel that carries everything takes them aside");
            return null;
        }

        if (hop is not ({ } via, { } device))
        {
            _log.Warn("apps", "the machine names no hop of its own to the internet, so the applications the list keeps direct ride the tunnel with everything else");
            return null;
        }

        return await AppBypass.TryStartAsync(_iface, routing.DirectApps, via, device, _log, ct).ConfigureAwait(false);
    }

    // Refuses the ranges the list blocks, apart from what the connection itself stands on.
    private async Task RefuseAsync(RoutingCache cache, TunnelRouting routing, CancellationToken ct)
    {
        var refused = SteeringRules.Refused(routing.BlockRoutes, Kept(cache));
        var standing = await BlockFirewall.ApplyAsync(refused, _log, ct).ConfigureAwait(false);
        var marked = _apps?.CarriesApplications == true || (!_split && routing.DirectApps.Count > 0);
        _standingBasis?.Applier.Refuse(standing && marked ? refused : []);
    }

    // Lays the ranges the list keeps direct past a tunnel that carries everything; a held address they no longer
    // lead there takes a route of its own.
    private async Task PassAsync(RoutingCache cache, TunnelRouting routing, CancellationToken ct)
    {
        if (_direct is { } direct)
        {
            await direct.ApplyAsync(Past(cache, routing), ct).ConfigureAwait(false);
            _standingBasis?.Applier.Uphold(direct.Standing);
        }
    }

    // Takes the direct ranges that left the list out of the routes; a held address they led past the tunnel takes
    // a route of its own first.
    private void Shed(RoutingCache cache, TunnelRouting routing)
    {
        if (_direct is not { } direct)
        {
            return;
        }

        var past = Past(cache, routing);
        _standingBasis?.Applier.Uphold(direct.Staying(past));
        direct.ShedAsync(past, CancellationToken.None).GetAwaiter().GetResult();
    }

    // The ranges the list keeps off the tunnel, apart from what the connection itself stands on.
    private IReadOnlyList<string> Past(RoutingCache cache, TunnelRouting routing) =>
        SteeringRules.Bypassed(routing.DirectRoutes, routing.BlockRoutes, Kept(cache));

    // What the connection itself stands on: the ranges held outside the cache and the server.
    private IReadOnlyList<string> Kept(RoutingCache cache) =>
        _peerAddress is { } peer ? [.. cache.PinnedRoutes, peer] : cache.PinnedRoutes;

    // Raises or drops the table holding the tunnel off this machine.
    private async Task BlockInboundAsync(bool block, CancellationToken ct, bool refresh = false)
    {
        if (_sessionOffer?.HasInboundAccess == true)
        {
            _inboundBlocked = await InboundFirewall.ApplyAsync(_iface, _signal, _log, ct, block ? [] : _inboundRoutes).ConfigureAwait(false);
            if (!_inboundBlocked)
            {
                throw new InvalidOperationException("the inbound access policy could not be applied");
            }

            return;
        }

        if (!refresh && block == _inboundBlocked)
        {
            return;
        }

        if (block)
        {
            _inboundBlocked = await InboundFirewall.ApplyAsync(_iface, _signal, _log, ct).ConfigureAwait(false);
            return;
        }

        _inboundBlocked = false;
        await InboundFirewall.RemoveAsync(ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns what tells whether an address lies in a network this machine stands in, past the interface of the
    /// tunnel.
    /// </summary>
    public Func<string, bool> Beside() => PrivateNetworks.Beside(PrivateNetworks.Local(_iface));

    // The list with its tunnel ranges cut around the networks this machine stands in.
    private TunnelRouting AroundLocal(TunnelRouting routing)
    {
        var cut = PrivateNetworks.AroundLocal(routing.ProxyRoutes, PrivateNetworks.Local(_iface));
        if (cut.Left.Count > 0)
        {
            _log.Info("routing", $"{string.Join(", ", cut.Left)} lie inside a network this machine stands in, so they stay on its own interface and off the tunnel");
        }

        if (cut.Kept.Count > 0)
        {
            _log.Info("routing", $"{string.Join(", ", cut.Kept)} are networks this machine stands in, so they stay outside the tunnel although a wider range of the list takes it");
        }

        return cut.Left.Count == 0 && cut.Kept.Count == 0
            ? routing
            : routing with { ProxyRoutes = cut.Carried, DirectRoutes = [.. routing.DirectRoutes, .. cut.Kept] };
    }

    // The bring-up facts the standing ranges are worked out from: the configuration's own networks, the resolver
    // ranges the cache holds outside itself and the applier the ranges stand through.
    private sealed record StandingBasis(IReadOnlyList<string> OwnNetworks, IReadOnlyList<string> ResolverRoutes, IReadOnlyList<string> Resolvers, LinuxRouteApplier Applier);

    // Squares the ranges standing on the interface with the edited list and holds the way back outside the cache.
    private void Restand(RoutingCache cache, TunnelRouting routing)
    {
        if (_standingBasis is not { } basis)
        {
            return;
        }

        var infrastructure = new HashSet<string>([.. basis.ResolverRoutes, .. _inboundRoutes, .. _signalRoutes], StringComparer.Ordinal);
        var standing = StandingRanges.Of(routing.ProxyRoutes, routing.Rules, _split, _inboundRoutes.Count > 0, basis.OwnNetworks, infrastructure);
        cache.Pin([.. basis.Resolvers, .. _inboundRoutes, .. _signalRoutes, .. standing.Return]);
        IReadOnlyList<string> fresh = [.. _inboundRoutes, .. _signalRoutes, .. standing.All];
        if (_split)
        {
            var (added, removed) = StandingRanges.Diff(_standingRoutes, fresh);
            if (added.Count > 0 || removed.Count > 0)
            {
                Advertised = basis.Applier.Restand(added, removed);
                _log.Info("routing", $"ranges standing on {_iface} squared: {added.Count} added, {removed.Count} removed");
            }
        }

        _standingRoutes = fresh;
        _configNetworks = standing.Networks;
        _standing = standing;
    }

    // The ranges that ride the tunnel: what the list names and the networks the configuration reaches.
    private IReadOnlyList<string> Proxied(TunnelRouting routing) =>
        _configNetworks.Count == 0 ? routing.ProxyRoutes : [.. routing.ProxyRoutes, .. _configNetworks];

    /// <summary>
    /// Tears the tunnel down; the interface goes with the daemon process.
    /// </summary>
    public async Task DownAsync(CancellationToken ct = default)
    {
        StopSignal();
        if (_carrier is { } carrier)
        {
            _carrier = null;
            await carrier.DisposeAsync().ConfigureAwait(false);
        }

        _proxySelection = null;
        RunningTransport = null;
        _proxyAddress = null;
        if (_sessionCts is { } cts)
        {
            _sessionCts = null;
            await cts.CancelAsync().ConfigureAwait(false);
            await _resolverTask.ConfigureAwait(false);
            cts.Dispose();
        }

        _dns?.Dispose();
        _dns = null;
        if (_resolverApplied)
        {
            _resolverApplied = false;
            await ResolvConf.RestoreAsync(_iface, _log).ConfigureAwait(false);
        }

        if (_others is { } others)
        {
            _others = null;
            await others.RemoveServerRoutesAsync().ConfigureAwait(false);
        }

        if (_cache is { } cache)
        {
            _cache = null;
            await cache.PersistAsync(CancellationToken.None).ConfigureAwait(false);
            cache.RemoveAll();
        }

        if (_apps is { } apps)
        {
            _apps = null;
            _appRules = [];
            _allUdp = false;
            await apps.StopAsync().ConfigureAwait(false);
            apps.Dispose();
        }

        await BlockFirewall.RemoveAsync(CancellationToken.None).ConfigureAwait(false);
        if (_direct is not null)
        {
            _direct = null;
            await DirectPath.RemoveAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (_bypass is { } bypass)
        {
            _bypass = null;
            await bypass.StopAsync().ConfigureAwait(false);
            bypass.Dispose();
        }

        _bypassRules = [];

        _peerAddress = null;

        if (_inboundBlocked)
        {
            _inboundBlocked = false;
            await InboundFirewall.RemoveAsync(ct).ConfigureAwait(false);
        }

        if (_returnRouted)
        {
            _returnRouted = false;
            await ReturnPath.RemoveAsync(ct).ConfigureAwait(false);
        }

        if (_pinnedEndpoint is { } pinned)
        {
            _pinnedEndpoint = null;
            _pinnedHop = null;
            await Shell.RunAsync("ip", ct, "route", "del", pinned).ConfigureAwait(false);
        }

        if (_daemon is { } daemon)
        {
            _daemon = null;
            daemon.Dispose();
            _log.Info("tunnel", $"{_iface} down");
        }

        if (_xray is { } xray)
        {
            _xray = null;
            await xray.DisposeAsync().ConfigureAwait(false);
            _log.Info("tunnel", $"Xray disconnected on {_iface}");
        }

        Mode = "(down)";
        RoutingMode = string.Empty;
        ListName = string.Empty;
        Advertised = [];
        _split = false;
        _usesServerRoutes = false;
        _inboundRoutes = [];
        _signal = null;
        _signalRoutes = [];
        _standingRoutes = [];
    }

    private void FollowSignal()
    {
        StopSignal();
        if (_sessionCts is not { } session || _signal is not { } signal)
        {
            return;
        }

        _signalCts = CancellationTokenSource.CreateLinkedTokenSource(session.Token);
        var token = _signalCts.Token;
        _ = Task.Run(() => ServerSignal.ListenAsync(signal, () => AskedDownAsync(token), Note, token,
            () => ServerRoutingChanged?.Invoke(token) ?? Task.CompletedTask));
    }

    private void StopSignal()
    {
        _signalCts?.Cancel();
        _signalCts?.Dispose();
        _signalCts = null;
    }

    // How the session routes, for the journal that reports on it.
    private static string Token(bool split, bool hasRules)
    {
        if (split)
        {
            return SessionReport.ModeSplit;
        }

        return hasRules ? SessionReport.ModeFull : SessionReport.ModeOff;
    }

    // The addresses holding a host route of the kind: into the tunnel or out the physical hop.
    private IReadOnlyCollection<string> Routed(RoutePlan plan)
    {
        var routed = new List<string>();
        foreach (var entry in _cache?.Snapshot() ?? [])
        {
            if (entry.Routed && entry.Plan == plan)
            {
                routed.Add(entry.Address.ToString());
            }
        }

        return routed;
    }

    // Binds the name router and points the machine at it once the peer answers, so a dial that never completes
    // cannot leave the machine without a resolver.
    private void StartNameRouter(TunnelRouting routing, IReadOnlyList<string> allowedIps, IReadOnlyList<IPAddress> tunnelResolvers, IReadOnlyList<IPAddress> lanResolvers, string dnsTransport, bool network)
    {
        var stripV6 = !allowedIps.Any(range => range.Contains(':', StringComparison.Ordinal));
        var router = new DnsRouter(routing, stripV6, tunnelResolvers, lanResolvers, _cache!, _log, dnsTransport, network);
        router.Start();
        _dns = router;
        var token = _sessionCts!.Token;
        _resolverTask = Task.Run(() => ApplyResolverWhenUpAsync(router, token));
    }

    private async Task ApplyResolverWhenUpAsync(DnsRouter router, CancellationToken ct)
    {
        try
        {
            for (var attempt = 0; !await HandshakeSeenAsync(ct).ConfigureAwait(false); attempt++)
            {
                if (attempt >= HandshakeWaitSeconds * 2)
                {
                    _log.Warn("dns", "the server never answered, so the machine keeps its own resolver and rules by domain name do not apply");
                    return;
                }

                await Task.Delay(500, ct).ConfigureAwait(false);
            }

            var changed = false;
            while (!ct.IsCancellationRequested)
            {
                if (router.Listening && !_resolverApplied)
                {
                    _resolverApplied = await ResolvConf.ApplyAsync(DnsRouter.Listen, _iface, _log).ConfigureAwait(false);
                    if (!_resolverApplied)
                    {
                        return;
                    }

                    _log.Info("dns", $"lookups now go to {DnsRouter.Listen}");
                    if (_others is { } others)
                    {
                        _ = Task.Run(() => others.WatchResolverAsync(router, ct));
                    }
                }

                if (changed && DnsChanged is { } notify)
                {
                    await notify(ct).ConfigureAwait(false);
                }

                if (router.Failure is not { Reason: "port-in-use" } previous)
                {
                    return;
                }

                await Task.Delay(TimeSpan.FromSeconds(5), ct).ConfigureAwait(false);
                router.Start();
                changed = router.Failure != previous;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error(AgentLog.ResolverSource, "Could not activate the local DNS resolver", ex);
        }
    }

    /// <summary>
    /// The peer's last handshake and its byte counters, or null when nothing runs.
    /// </summary>
    public async Task<PeerCounters?> PeerCountersAsync(CancellationToken ct)
    {
        if (_daemon is not { } daemon)
        {
            return null;
        }

        try
        {
            var handshake = 0L;
            var rx = 0L;
            var tx = 0L;
            foreach (var line in (await daemon.GetConfigAsync(ct).ConfigureAwait(false)).Split('\n'))
            {
                if (line.StartsWith("last_handshake_time_sec=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(24), out var seconds) && seconds > handshake)
                {
                    handshake = seconds;
                }
                else if (line.StartsWith("rx_bytes=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(9), out var received))
                {
                    rx += received;
                }
                else if (line.StartsWith("tx_bytes=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(9), out var sent))
                {
                    tx += sent;
                }
            }

            return new PeerCounters(handshake, rx, tx);
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
        }

        return null;
    }

    /// <summary>
    /// What the tunnel has carried so far: its device as the kernel counts it, its engine as the peer counts it;
    /// null when nothing runs.
    /// </summary>
    public async Task<TunnelCounters?> TunnelCountersAsync(CancellationToken ct)
    {
        if (await PeerCountersAsync(ct).ConfigureAwait(false) is not { } peer)
        {
            return null;
        }

        return new TunnelCounters(DeviceCount("tx_packets"), DeviceCount("rx_packets"), peer.TxBytes, peer.RxBytes);
    }

    /// <summary>
    /// Whether the system routes an address into the tunnel device. A far end a rule of the list keeps beside the
    /// tunnel leaves by another device; an answer that names none counts as carried.
    /// </summary>
    public async Task<bool> CarriesAsync(IPAddress address, CancellationToken ct)
    {
        var (exitCode, output) = await Shell.RunAsync("ip", ct, "route", "get", address.ToString()).ConfigureAwait(false);
        return exitCode != 0 || SteeringRules.Leading(output, _iface) is null;
    }

    public async Task<bool> CanReachInsideAsync(IPAddress address, CancellationToken ct)
    {
        if (!Running)
        {
            return false;
        }

        var (code, output) = await Shell.RunAsync("ip", ct, "-j", "route", "get", address.ToString(), "oif", _iface).ConfigureAwait(false);
        if (code != 0)
        {
            return false;
        }

        try
        {
            using var json = System.Text.Json.JsonDocument.Parse(output);
            return json.RootElement.ValueKind == System.Text.Json.JsonValueKind.Array && json.RootElement.GetArrayLength() == 1
                && json.RootElement[0].TryGetProperty("dev", out var device) && device.GetString() == _iface
                && (!json.RootElement[0].TryGetProperty("type", out var type) || type.GetString() == "unicast");
        }
        catch (System.Text.Json.JsonException)
        {
            return false;
        }
    }

    public Task<HelloReply> AskInsideAsync(ServiceTarget point, CancellationToken ct) =>
        ServerHello.AskAsync(point, (context, token) => TunnelServiceConnection.ConnectAsync(context.DnsEndPoint,
            async (address, socket, cancellation) => await CanReachInsideAsync(address, cancellation).ConfigureAwait(false)
                && DeviceSocket.Bind(socket, _iface), token), ct);

    internal long TransmittedPackets => DeviceCount("tx_packets");

    // One counter of the tunnel device as the kernel keeps it; -1 where it cannot be read.
    private long DeviceCount(string counter)
    {
        try
        {
            var text = File.ReadAllText($"/sys/class/net/{_iface}/statistics/{counter}").Trim();
            return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var value) ? value : -1;
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return -1;
        }
    }

    // Whether the peer has answered at least once.
    private async Task<bool> HandshakeSeenAsync(CancellationToken ct)
    {
        if (_daemon is not { } daemon)
        {
            return false;
        }

        try
        {
            foreach (var line in (await daemon.GetConfigAsync(ct).ConfigureAwait(false)).Split('\n'))
            {
                if (line.StartsWith("last_handshake_time_sec=", StringComparison.Ordinal)
                    && long.TryParse(line.AsSpan(24), out var seconds) && seconds > 0)
                {
                    return true;
                }
            }
        }
        catch (Exception ex) when (ex is IOException or SocketException)
        {
        }

        return false;
    }

    // Waits for the peer to complete a handshake.
    private async Task<bool> AddressAnsweredAsync(TimeSpan budget, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        try
        {
            while (!await HandshakeSeenAsync(deadline.Token).ConfigureAwait(false))
            {
                await Task.Delay(250, deadline.Token).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    // Refuses the connect with an actionable reason when the host cannot carry a tunnel.
    private TunnelFailure? Preflight(bool carried)
    {
        if (!File.Exists(_enginePath))
        {
            return Refused($"the amneziawg-go binary is missing at {_enginePath}; build it with amneziageo-linux/tools/build-engine-linux.sh and rebuild the agent");
        }

        if (geteuid() != 0)
        {
            return Refused("creating the tunnel interface needs root; start the agent from \"Debug Linux\" with \"sudo\": true in .vscode/debug.linux.jsonc, or with: sudo dotnet AmneziaGeo.Linux.App.dll");
        }

        if (!File.Exists(TunDevice))
        {
            return Refused($"{TunDevice} is missing; load the module with: sudo modprobe tun");
        }

        // The engine hands the carrier every packet on the loopback, so a firewall that drops UDP there leaves
        // the tunnel silent with nothing to show for it.
        if (carried && !WsCarrier.LoopbackCarries())
        {
            return new TunnelFailure(
                ConnectFailureReason.LoopbackBlocked,
                $"UDP does not cross the loopback on this machine, and the engine dials the websocket carrier on {Loopback}; let UDP through on lo");
        }

        return null;
    }

    // The routing with the name servers of the network past a full tunnel.
    private TunnelRouting WithNetworkResolvers(TunnelRouting routing) =>
        _networkResolvers.Count == 0 ? routing : routing with { DirectRoutes = [.. routing.DirectRoutes, .. _networkResolvers] };

    // The resolvers reached through the tunnel: the IPv4 ones picked, or Cloudflare when none is.
    private static IReadOnlyList<IPAddress> TunnelResolvers(IReadOnlyList<string> picked)
    {
        var servers = new List<IPAddress>();
        foreach (var entry in picked)
        {
            if (IPAddress.TryParse(entry, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
            {
                servers.Add(address);
            }
        }

        return servers.Count > 0 ? servers : [IPAddress.Parse("1.1.1.1")];
    }

    // The resolvers of the machine's own network, falling back to the gateway when the file names none.
    private static IReadOnlyList<IPAddress> LanResolvers(string? gateway)
    {
        var servers = ResolvConf.CaptureUpstream();
        if (servers.Count > 0)
        {
            return servers;
        }

        return gateway is not null && IPAddress.TryParse(gateway, out var address) ? [address] : [];
    }

    // Carries a refusal the agent has no cause of its own for.
    private static TunnelFailure Refused(string detail) => new(ConnectFailureReason.ServiceStartFailed, detail);

    // The websocket carrier a configuration asks for: the engine dials it on the loopback and it wraps the tunnel
    // in web traffic the network lets through. Only the front a server of ours offers takes the token of the
    // config. The front is resolved here, before the tunnel takes over the machine's routes, because a lookup
    // made afterwards would travel inside the tunnel it is meant to open.
    private async Task<PendingCarrier> CarrierAsync(WsEndpoint? offered, ResolvedTransportProxy? selected,
        bool chosen, string configText, CancellationToken ct)
    {
        if (selected is not null && selected.Record.Proxy.Transport is not ("websocket" or "http" or "xhttp" or "quic"))
        {
            return new PendingCarrier(refusal: new TunnelFailure(ConnectFailureReason.TransportRejected, "proxy-platform-unsupported"));
        }

        var host = offered?.Host ?? selected?.Record.Proxy.Host;
        if (host is null)
        {
            return new PendingCarrier();
        }

        var addresses = await ResolveHostAsync(host, ct).ConfigureAwait(false);
        var refusal = new TunnelFailure(ConnectFailureReason.UnderlayUnreachable, "proxy-no-address");
        for (var index = 0; index < addresses.Count; index++)
        {
            var address = addresses[index];
            var candidate = await StartCarrierAsync(offered, selected, chosen, configText, address, addresses.Count > 1, ct).ConfigureAwait(false);
            if (candidate.Refusal is not { Reason: ConnectFailureReason.UnderlayUnreachable } failed)
            {
                candidate.Alternate = addresses.ElementAtOrDefault(index + 1);
                return candidate;
            }

            await candidate.DisposeAsync().ConfigureAwait(false);
            refusal = failed;
            _log.Warn("tunnel", $"the proxy did not open on {address}: {failed.Detail}");
        }

        return new PendingCarrier(refusal: refusal);
    }

    private async Task<PendingCarrier> StartCarrierAsync(WsEndpoint? offered, ResolvedTransportProxy? selected,
        bool chosen, string configText, IPAddress address, bool verifyFront, CancellationToken ct)
    {
        if (selected?.Record.Proxy.Transport is "http" or "xhttp" or "quic")
        {
            try
            {
                var datagram = await StartDatagramCarrierAsync(selected, address, ct).ConfigureAwait(false);
                var dialled = address.ToString();
                return new PendingCarrier(datagram, dialled);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Error("tunnel", "the proxy carrier could not start", ex);
                return new PendingCarrier(refusal: ex is TransportProxyFault fault
                    ? new TunnelFailure(TransportProxyProbes.FailureReason(fault.Code), fault.Message)
                    : Refused("proxy-no-answer"));
            }
        }

        if (offered is not { } front)
        {
            return new PendingCarrier();
        }

        var targetPort = selected?.TargetPort ?? ConfigServices.EndpointPort(configText);
        if (targetPort is < 1 or > 65535)
        {
            return new PendingCarrier(refusal: Refused("bad-endpoint"));
        }

        if (selected is not null)
        {
            try
            {
                await TransportProxyProbes.EnsureTargetAsync(selected, address, ct).ConfigureAwait(false);
            }
            catch (TransportProxyFault ex)
            {
                return new PendingCarrier(refusal: new TunnelFailure(TransportProxyProbes.FailureReason(ex.Code), ex.Message));
            }
        }

        var authorization = front.Offered ? ServiceToken.HeaderOf(configText) : null;
        if (verifyFront)
        {
            var (outcome, detail) = await WsCarrier.ProbeAsync(front, address, targetPort, authorization, null, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (outcome != WsFrontOutcome.Ok)
            {
                var code = outcome switch
                {
                    WsFrontOutcome.Tls => "proxy-tls",
                    WsFrontOutcome.Refused => WsCarrier.RefusalFault(detail),
                    _ => "proxy-no-answer",
                };
                return new PendingCarrier(refusal: new TunnelFailure(TransportProxyProbes.FailureReason(code), code));
            }
        }

        var carrier = WsCarrier.Start(front, address, targetPort, authorization, null, Note,
            chosen || front.Offered ? FrontAsker : null, chosen ? null : Gone);
        _log.Info("tunnel", $"the tunnel is carried inside a websocket to {front.Display()}; the engine dials {Loopback}:{carrier.LocalPort}");
        var session = new WebSocketProxySession(carrier);
        var ip = address.ToString();
        return new PendingCarrier(session, ip);
    }

    private async Task<IProxyTransportSession> StartDatagramCarrierAsync(
        ResolvedTransportProxy selected,
        IPAddress address,
        CancellationToken ct)
    {
        await TransportProxyProbes.EnsureTargetAsync(selected, address, ct).ConfigureAwait(false);
        var start = new DatagramProxyStart(selected, address, ProxyWarning, ProxyDebug);
        return await DatagramProxyTransport.StartAsync(start, ct).ConfigureAwait(false);
    }

    private void TakeCarrier(PendingCarrier carrier)
    {
        _carrier = carrier.Session;
        _proxyAddress = IPAddress.TryParse(carrier.Address, out var address) ? address : null;
        carrier.Taken = true;
    }

    private sealed class PendingCarrier : IAsyncDisposable
    {
        public IProxyTransportSession? Session { get; }
        public string? Address { get; }
        public IPAddress? Alternate { get; set; }
        public TunnelFailure? Refusal { get; }
        public bool Taken { get; set; }
        public int LocalPort => Session?.LocalPort ?? 0;

        /// <summary>
        /// ctor
        /// </summary>
        public PendingCarrier(IProxyTransportSession? session = null, string? address = null, TunnelFailure? refusal = null)
        {
            Session = session;
            Address = address;
            Refusal = refusal;
        }

        public ValueTask DisposeAsync()
        {
            return !Taken && Session is { } session ? session.DisposeAsync() : ValueTask.CompletedTask;
        }
    }

    // Hands the news that the server offers no websocket front any more on to whoever dials the session again.
    private void Gone() => _ = Task.Run(() => FrontGone?.Invoke() ?? Task.CompletedTask);

    // Hands the signal of the server on to whoever takes the session down.
    private Task AskedDownAsync(CancellationToken session) =>
        ServerAskedDown?.Invoke(session) ?? Task.CompletedTask;

    private void ProxyWarning(string message, Exception? error)
    {
        var detail = error is null ? message : $"{message}{Environment.NewLine}{error}";
        _log.Warn("tunnel", detail);
    }

    private void ProxyDebug(string message, Exception? error)
    {
        var detail = error is null ? message : $"{message}{Environment.NewLine}{error}";
        _log.Debug("tunnel", detail);
    }

    private void Note(string message, Exception? ex)
    {
        if (ex is null)
        {
            _log.Info("tunnel", message);
        }
        else
        {
            _log.Error("tunnel", message, ex);
        }
    }

    // Resolves the preferred address of each family.
    private async Task<IReadOnlyList<IPAddress>> ResolveHostAsync(string host, CancellationToken ct)
    {
        if (host.Length == 0)
        {
            return [];
        }

        if (IPAddress.TryParse(host, out var literal))
        {
            return [literal];
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            return [.. addresses.Where(one => one.AddressFamily == AddressFamily.InterNetwork).Take(1),
                .. addresses.Where(one => one.AddressFamily == AddressFamily.InterNetworkV6).Take(1)];
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException)
        {
            _log.Error("tunnel", $"resolving {host} failed", ex);
            return [];
        }
    }

    // Resolves the addresses of the configured peer.
    private async Task<IReadOnlyList<IPEndPoint>> ResolveEndpointsAsync(string config, CancellationToken ct)
    {
        var port = ConfigServices.EndpointPort(config);
        if (port == 0)
        {
            return [];
        }

        var host = ConfigServices.Host(config);
        var addresses = await ResolveHostAsync(host, ct).ConfigureAwait(false);
        return [.. addresses.Select(address => new IPEndPoint(address, port))];
    }

    // Waits for the daemon to publish its control socket.
    private static async Task<bool> WaitForSocketAsync(AwgDaemon daemon, CancellationToken ct)
    {
        for (var attempt = 0; attempt < 50; attempt++)
        {
            if (File.Exists(daemon.SocketPath))
            {
                return true;
            }

            if (!daemon.Running)
            {
                return false;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return false;
    }

    // The address an Address line of the configuration gives the adapter, without its prefix.
    private static IPAddress? Host(string entry)
    {
        var slash = entry.IndexOf('/', StringComparison.Ordinal);
        return IPAddress.TryParse(slash < 0 ? entry.Trim() : entry[..slash].Trim(), out var address) ? address : null;
    }

    // Addresses, MTU, and the routes for the ranges the tunnel starts with.
    private async Task<string?> ApplyNetworkAsync(string config, IReadOnlyList<string> allowedIps, string? endpointIp, int mtu, CancellationToken ct)
    {
        foreach (var address in WgConfigEditor.GetAddresses(config))
        {
            var family = address.Contains(':', StringComparison.Ordinal) ? "-6" : "-4";
            var added = await Shell.RunAsync("ip", ct, family, "address", "add", address, "dev", _iface).ConfigureAwait(false);
            if (added.ExitCode != 0)
            {
                return $"ip address add {address} failed: {added.Output}";
            }
        }

        var up = await Shell.RunAsync("ip", ct, "link", "set", "dev", _iface, "mtu", mtu.ToString(CultureInfo.InvariantCulture), "up").ConfigureAwait(false);
        if (up.ExitCode != 0)
        {
            return $"ip link set up failed: {up.Output}";
        }

        if (endpointIp is not null)
        {
            await PinEndpointAsync(endpointIp, ct).ConfigureAwait(false);
        }

        foreach (var allowed in allowedIps)
        {
            foreach (var route in ExpandRoute(allowed))
            {
                var added = await Shell.RunAsync("ip", ct, "route", "replace", route, "dev", _iface).ConfigureAwait(false);
                if (added.ExitCode == 0)
                {
                    _log.Route($"{route} dev {_iface}");
                }
                else
                {
                    _log.Warn("tunnel", $"ip route add {route} failed: {added.Output}");
                }
            }
        }

        return null;
    }

    // A default route is laid as two halves so it outranks the physical one without replacing it.
    private static IEnumerable<string> ExpandRoute(string cidr)
    {
        return cidr switch
        {
            "0.0.0.0/0" => ["0.0.0.0/1", "128.0.0.0/1"],
            "::/0" => ["::/1", "8000::/1"],
            _ => [cidr],
        };
    }

    /// <summary>
    /// Устройство, которым машина выходит наружу мимо туннеля; null, когда такого нет.
    /// </summary>
    public async Task<string?> PhysicalDeviceAsync(CancellationToken ct)
    {
        return (await PhysicalHopAsync(ct).ConfigureAwait(false)).Dev;
    }

    /// <summary>
    /// Finds the physical default device for an address family.
    /// </summary>
    internal async Task<string?> PhysicalDeviceAsync(CancellationToken ct, AddressFamily family)
    {
        return (await PhysicalHopAsync(ct, family, allowOnLink: true).ConfigureAwait(false)).Dev;
    }

    // The hop the machine reaches the internet through, which a bypassed destination is pinned to.
    private async Task<(string? Via, string? Dev)> PhysicalHopAsync(CancellationToken ct, AddressFamily family = AddressFamily.InterNetwork, bool allowOnLink = false)
    {
        var lookup = await Shell.RunAsync("ip", ct, family == AddressFamily.InterNetworkV6 ? "-6" : "-4", "route", "show", "default").ConfigureAwait(false);
        if (lookup.ExitCode != 0)
        {
            return (null, null);
        }

        foreach (var line in lookup.Output.Split('\n'))
        {
            var via = Shell.Token(line, "via");
            var dev = Shell.Token(line, "dev");
            if ((via is not null || allowOnLink) && dev is not null && dev != _iface)
            {
                return (via, dev);
            }
        }

        return (null, null);
    }

    private sealed record EndpointRoute(string Address, string? Via, string Device)
    {
        public string[] Hop => Via is null ? ["dev", Device] : ["via", Via, "dev", Device];
    }

    // Finds the route the peer uses beside the tunnel.
    private async Task<EndpointRoute?> EndpointRouteAsync(string endpointIp, CancellationToken ct)
    {
        var lookup = await Shell.RunAsync("ip", ct, "route", "get", endpointIp).ConfigureAwait(false);
        if (lookup.ExitCode != 0)
        {
            return null;
        }

        var dev = Shell.Token(lookup.Output, "dev");
        return dev is null || dev == _iface ? null : new EndpointRoute(endpointIp, Shell.Token(lookup.Output, "via"), dev);
    }

    // Keeps the peer reachable off-tunnel while a default route is in place.
    private async Task PinEndpointAsync(string endpointIp, CancellationToken ct)
    {
        if (await EndpointRouteAsync(endpointIp, ct).ConfigureAwait(false) is not { Via: not null } route)
        {
            return;
        }

        var pinned = await Shell.RunAsync("ip", ct, ["route", "add", route.Address, .. route.Hop]).ConfigureAwait(false);
        if (pinned.ExitCode == 0)
        {
            _pinnedEndpoint = endpointIp;
            _pinnedHop = $"{endpointIp} {string.Join(' ', route.Hop)}";
            _log.Route(_pinnedHop);
        }
    }

    // Points the live peer to the alternate address and moves its physical route.
    private async Task<string?> MoveEndpointAsync(AwgDaemon daemon, string current, string config, IPEndPoint endpoint,
        EndpointRoute route, Func<CancellationToken, Task<PendingCarrier>>? open, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var ownsRoute = route.Device != "lo"
            && (await Shell.RunAsync("ip", CancellationToken.None, ["route", "add", route.Address, .. route.Hop]).ConfigureAwait(false)).ExitCode == 0;
        var moved = false;
        try
        {
            if ((!ownsRoute && await EndpointRouteAsync(route.Address, ct).ConfigureAwait(false) is null)
                || await HandshakeSeenAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(AlternateAddressBudget);
            var carrier = open is null ? new PendingCarrier() : await open(budget.Token).ConfigureAwait(false);
            await using var releaseCarrier = carrier.ConfigureAwait(false);
            if (carrier.Refusal is { } refusal)
            {
                _log.Warn("tunnel", $"the proxy did not open on {route.Address}: {refusal.Detail}");
                return null;
            }

            if (open is not null && await HandshakeSeenAsync(ct).ConfigureAwait(false))
            {
                return null;
            }

            var replacement = WgConfigEditor.SetEndpoint(config, open is null ? endpoint.ToString() : $"{Loopback}:{carrier.LocalPort}");
            var uapi = WgQuickToUapi.Convert(replacement);
            if (uapi is null)
            {
                return null;
            }

            await daemon.ConfigureAsync(uapi, ct).ConfigureAwait(false);
            _log.Info("tunnel", $"no handshake on {EndpointAddress}; {_iface} now dials {route.Address}");
            if (!await AddressAnsweredAsync(AlternateAddressBudget, ct).ConfigureAwait(false))
            {
                await daemon.ConfigureAsync(current, ct).ConfigureAwait(false);
                _log.Info("tunnel", $"no handshake on {route.Address}; {_iface} now dials {EndpointAddress}");
                return null;
            }

            var previous = _pinnedEndpoint;
            _pinnedEndpoint = ownsRoute ? route.Address : null;
            _pinnedHop = ownsRoute ? $"{route.Address} {string.Join(' ', route.Hop)}" : null;
            moved = true;
            if (previous is not null)
            {
                await Shell.RunAsync("ip", CancellationToken.None, "route", "del", previous).ConfigureAwait(false);
            }

            if (open is not null)
            {
                var previousCarrier = _carrier;
                TakeCarrier(carrier);
                if (previousCarrier is not null)
                {
                    await previousCarrier.DisposeAsync().ConfigureAwait(false);
                }
            }

            return replacement;
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            _log.Error("tunnel", $"opening the proxy on {route.Address} timed out", ex);
            return null;
        }
        finally
        {
            if (ownsRoute && !moved)
            {
                await Shell.RunAsync("ip", CancellationToken.None, "route", "del", route.Address).ConfigureAwait(false);
            }
        }
    }

    // Pins the server's address to the hop the machine leaves through now, where it was pinned to another one.
    private async Task RepinAsync(IPAddress endpoint, CancellationToken ct)
    {
        if (_pinnedEndpoint is not { } pinned || await PhysicalHopAsync(ct, endpoint.AddressFamily).ConfigureAwait(false) is not ({ } via, { } dev))
        {
            return;
        }

        var endpointIp = endpoint.ToString();
        var hop = $"{endpointIp} via {via} dev {dev}";
        if (string.Equals(hop, _pinnedHop, StringComparison.Ordinal))
        {
            return;
        }

        var moved = await Shell.RunAsync("ip", ct, "route", "replace", endpointIp, "via", via, "dev", dev).ConfigureAwait(false);
        if (moved.ExitCode != 0)
        {
            return;
        }

        if (!string.Equals(pinned, endpointIp, StringComparison.Ordinal))
        {
            await Shell.RunAsync("ip", ct, "route", "del", pinned).ConfigureAwait(false);
        }

        _pinnedEndpoint = endpointIp;
        _pinnedHop = hop;
        _log.Route(hop);
    }

    // The peer key in the form the engine's control channel takes.
    private static string? PeerKeyHex(string config)
    {
        var key = WgConfigEditor.GetPeerPublicKey(config);
        if (key is null)
        {
            return null;
        }

        try
        {
            var bytes = Convert.FromBase64String(key);
            return bytes.Length == 32 ? Convert.ToHexStringLower(bytes) : null;
        }
        catch (FormatException)
        {
            return null;
        }
    }

    [DllImport("libc", SetLastError = true)]
    private static extern uint geteuid();

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        DownAsync().GetAwaiter().GetResult();
    }
}
