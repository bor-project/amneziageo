using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App.Fleet;
using AmneziaGeo.Windows.Engine;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Runs a tunnel inside the Windows service process.
/// </summary>
internal sealed partial class TunnelRunner(
    IStateStore store,
    SettingsStore settings,
    RouteManager routes,
    UapiClient uapi,
    DnsConfigurator dns,
    NetworkReconciler reconciler,
    WindowsFirewall firewall,
    LiveSession session,
    RuntimeInspector inspector,
    RecentLog recent,
    LogLevelWatcher logSettings,
    ILoggerFactory loggerFactory,
    ILogger<TunnelRunner> logger)
{
    private readonly WindowsProtection _protection = new();
    private XrayTunnelEngine? _xray;
    private ITunnelAllowedIps EngineDestinations => _xray is null ? uapi : XrayAllowedDestinations.Instance;

    // Effective MTU when a config has no explicit value.

    // Proactively refresh the peer handshake/NAT mapping so a lossy underlay can't let the session age out.
    internal const int DefaultKeepaliveSeconds = 25;

    // How long the leftover cleanup may hold bring-up: several times what it costs on a busy machine, and a
    // small share of the 30s the service manager allows a service to report running.
    private static readonly TimeSpan _reconcileBudget = TimeSpan.FromSeconds(8);

    // How long bring-up waits for the session before it to take its changes down.
    private static readonly TimeSpan _turnBudget = TimeSpan.FromSeconds(10);

    /// <summary>
    /// Resolvers the config declares, IPv4 only.
    /// </summary>
    internal static IReadOnlyList<string> ConfigResolvers(string config)
    {
        // The proxy forwards to the tunnel resolver over an IPv4 socket, so an IPv6 resolver (e.g. Cloudflare's
        // 2606:4700:4700::1111, shipped by many configs alongside 1.1.1.1) is unreachable - every failover to it
        // fails instantly with "address incompatible with the requested protocol", turning a single dropped
        // primary datagram into a hard DNS failure.
        return [.. WgConfigEditor.GetDns(config)
            .Where(d => IPAddress.TryParse(d, out var dip) && dip.AddressFamily == AddressFamily.InterNetwork)];
    }

    /// <summary>
    /// Resolvers reached through the tunnel: the config's own, topped up to a distinct pair so DNS survives a
    /// blackholed resolver, not just a dropped datagram.
    /// </summary>
    internal static IReadOnlyList<string> TunnelResolvers(IReadOnlyList<string> configDns)
    {
        var resolvers = configDns.Count > 0 ? new List<string>(configDns) : new List<string> { "1.1.1.1" };
        foreach (var fallback in new[] { "1.1.1.1", "1.0.0.1" })
        {
            if (resolvers.Count >= 2)
            {
                break;
            }

            if (!resolvers.Contains(fallback))
            {
                resolvers.Add(fallback);
            }
        }

        return resolvers;
    }

    /// <summary>
    /// The IPv4 ones among resolvers.
    /// </summary>
    internal static IReadOnlyList<string> V4(IReadOnlyList<string> resolvers) =>
        [.. resolvers.Where(d => IPAddress.TryParse(d, out var dip) && dip.AddressFamily == AddressFamily.InterNetwork)];

    /// <summary>
    /// The resolvers a tunnel routes through itself: every one while it looks names up, none otherwise.
    /// </summary>
    internal static IReadOnlyList<string> RoutedResolvers(IReadOnlyList<string> resolvers, bool holdsResolver, bool carriesNames, bool probesLink)
    {
        return holdsResolver || carriesNames || probesLink ? resolvers : [];
    }

    /// <summary>
    /// Whether a tunnel takes every UDP destination: the rule of the list or of the settings in split mode, on the
    /// tunnel that carries the machine alone.
    /// </summary>
    internal static bool TakesAllUdp(bool split, bool carriesDefault, bool? ofList, bool ofSettings)
    {
        return split && carriesDefault && (ofList ?? ofSettings);
    }

    /// <summary>
    /// Runs the native tunnel service loop.
    /// </summary>
    public async Task RunAsync(string name, CancellationToken ct = default)
    {
        var attempt = DateTime.UtcNow;
        using var turn = await TunnelTurn.TakeAsync(TunnelPaths.TurnFile(name), _turnBudget, passing: true).ConfigureAwait(false);
        if (!turn.Held)
        {
            logger.LogWarning("{Name}: the session before this one has not taken its routes, firewall rules and DNS changes down in {Sec}s, so this one sets up without waiting and may lose them to it",
                name, (int)_turnBudget.TotalSeconds);
        }
        else if (turn.Waited > TimeSpan.Zero)
        {
            logger.LogInformation("{Name}: the session before this one was still taking its routes, firewall rules and DNS changes down, so this one waited {Ms} ms for it",
                name, (int)turn.Waited.TotalMilliseconds);
        }

        try
        {
            if (turn.Held)
            {
                routes.RestoreHostRoutes(name);
                await RoutingCacheRepair.ApplyAsync(store, name).ConfigureAwait(false);
            }

            await RunInnerAsync(name, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex)
        {
            logger.LogInformation(ex, "{Name}: tunnel startup was cancelled", name);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "{Name}: setting up the connection failed ({Reason}); the firewall protection is lifted so the machine keeps working, and nothing goes through the tunnel", name, ex.Message);
            // Bring-up can throw past the session teardown; the machine must never keep a kill-switch it can't reach.
            firewall.Disable();

            var reason = ex is ConnectFailureException cfe ? cfe.Reason : ConnectFailureReason.Unknown;
            try
            {
                var signal = _protection.StartupFailure(ex, attempt);
                if (signal is not null)
                {
                    var key = TunnelPaths.ProtectionKey(name);
                    var value = System.Text.Json.JsonSerializer.Serialize(signal);
                    await store.SetSettingAsync(key, value).ConfigureAwait(false);
                }
            }
            catch (Exception failure)
            {
                logger.LogWarning(failure, "Could not record the component failure");
            }

            try
            {
                var messageKey = TunnelPaths.ConnectMessageKey(name);
                var reasonKey = TunnelPaths.ConnectReasonKey(name);
                var failureReason = reason.ToString();
                await store.SetSettingAsync(messageKey, ex.Message).ConfigureAwait(false);
                await store.SetSettingAsync(reasonKey, failureReason).ConfigureAwait(false);
            }
            catch (Exception failure)
            {
                logger.LogWarning(failure, "Could not record the connection failure");
            }

            throw;
        }
        finally
        {
            _xray?.Dispose();
            _xray = null;
            if (turn.Held)
            {
                routes.RestoreHostRoutes(name);
            }

            await RunningTransportState.ClearAsync(store, name, logger).ConfigureAwait(false);
        }
    }

    private async Task RunInnerAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var connectSw = Stopwatch.StartNew();
        logger.LogInformation("{Name}: setting up the connection", name);
        uapi.Open(name);

        // Bound the cleanup: it runs inside the service manager's start deadline, and a WMI call hung behind a
        // restarting service holds it past that deadline, so the tunnel never reports running at all (#247).
        // Whatever is left behind the agent reverts on its own pass.
        using (logger.Step("reconcile leftovers"))
        {
            // Every tunnel with a service installed is one the agent keeps up - it reaps the strays before it
            // connects - so their records are not leftovers and are left where they are.
            var configurations = await store.ListConfigNamesAsync(ct).ConfigureAwait(false);
            var cleanup = Task.Run(() =>
            {
                var services = InstallerMaintenance.TransientTunnels();
                if (services.Count == 0)
                {
                    return;
                }

                var owners = TunnelDevice.ActiveOwners(services, configurations);
                reconciler.Reconcile(keep: owners);
            }, ct);
            if (await Task.WhenAny(cleanup, Task.Delay(_reconcileBudget)).ConfigureAwait(false) != cleanup)
            {
                logger.LogWarning("cleaning up after an earlier session has taken more than {Sec}s, so the tunnel comes up without waiting for it; leftover routes or DNS settings are reverted on a later pass",
                    (int)_reconcileBudget.TotalSeconds);
            }
        }

        var config = await store.GetConfigTextAsync(name).ConfigureAwait(false)
            ?? throw new ConnectFailureException(ConnectFailureReason.ConfigMissing, $"configuration '{name}' is not stored");
        var dialKey = TunnelPaths.DialEndpointKey(name);
        var dial = await store.GetSettingAsync(dialKey).ConfigureAwait(false);
        if (!string.IsNullOrEmpty(dial))
        {
            await store.RemoveSettingAsync(dialKey).ConfigureAwait(false);
        }

        var nodeKey = TunnelPaths.VpnNodeKey(name);
        var node = await store.GetSettingAsync(nodeKey).ConfigureAwait(false) ?? string.Empty;
        var isXray = XrayClientProfile.IsConfig(config);
        var linked = node.Length > 0;
        var authorityText = config;
        if (linked)
        {
            await store.RemoveSettingAsync(nodeKey).ConfigureAwait(false);
            if (isXray)
            {
                throw new ConnectFailureException(ConnectFailureReason.NoVpnNode, "The linked VPN server is unavailable.");
            }

            config = await LinkedVpn.ResolveAsync(store, name, config, node, CancellationToken.None,
                (context, token) => ConnectNodeAsync(context.DnsEndPoint, dial, token)).ConfigureAwait(false)
                ?? throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "The linked VPN server is unavailable.");
        }

        if (linked && OfferedRoutes.Required(config))
        {
            throw new ConnectFailureException(ConnectFailureReason.ServerRoutesUnavailable, OfferedRoutes.Unavailable);
        }

        var original = config;
        // Log length only - the config carries private keys.
        logger.LogTrace("{Name}: configuration read, {Length} chars [{Elapsed} ms in]", name, config.Length, connectSw.ElapsedMilliseconds);

        // What this tunnel is on the hook for: the default route and the machine's name lookups go to one tunnel,
        // and the agent names which. A machine running a single tunnel hands it both.
        _resolverReady = false;
        var dutiesKey = TunnelPaths.DutiesKey(name);
        var launch = await store.GetSettingAsync(dutiesKey, ct).ConfigureAwait(false);
        var duties = TunnelDuties.Parse(launch);
        var staging = duties == TunnelDuties.Sole && CarrierLaunch.Staging(launch);
        _duties = duties;

        var transport = await store.GetConfigTransportAsync(name).ConfigureAwait(false);
        var authority = await ServerOfferStore.ReadAsync(store, name, authorityText, CancellationToken.None).ConfigureAwait(false);
        var offer = linked ? ServerOffer.None : authority;
        if (!linked)
        {
            var offers = new ServerOffers(store);
            try
            {
                config = await offers.AuthorizeConnectionAsync(name, original, offer, ct).ConfigureAwait(false);
            }
            catch (AdmissionException ex)
            {
                throw new ConnectFailureException(ex.Reason, ex.Message, ex);
            }
        }

        var dnsChoice = await store.GetConfigDnsAsync(name).ConfigureAwait(false);
        var effectiveProfile = ClientProfileSettings.Resolve(name, authorityText, transport, dnsChoice, authority);
        transport = effectiveProfile.Transport;
        var dnsLocked = effectiveProfile.Locked.HasFlag(ProfileChoice.Dns);
        var serverPlan = ServerRoutePlan.Resolve(offer, transport, isXray, duties.HoldsResolver, dnsLocked);
        var serverRoutes = serverPlan is { UseRoutes: true };
        var serverNames = serverPlan is { Resolvers.Length: > 0 };
        dnsChoice = serverPlan?.ApplyDns(effectiveProfile.Dns) ?? effectiveProfile.Dns;
        if (serverPlan is not null && !isXray)
        {
            config = WgConfigEditor.ApplyAllowedIps(config, serverPlan.Addresses);
        }

        if (isXray)
        {
            var profile = XrayClientProfile.Read(config)
                ?? throw new ConnectFailureException(ConnectFailureReason.ConfigInvalid, "This Xray link uses unsupported or invalid settings.");
            var defaults = XrayTunSettings.Resolve(transport);
            var options = serverPlan?.ApplyXray(transport?.XrayTun) ?? transport?.XrayTun;
            _xray = new XrayTunnelEngine(name, profile, defaults, options);
        }

        var selectedProxy = linked || isXray ? null : await ResolveProxyAsync(name).ConfigureAwait(false);
        await RunningTransportState.WriteAsync(store, name, RunningTransportProxy.From(selectedProxy, original), logger).ConfigureAwait(false);
        var proxyTransport = selectedProxy is null ? null : WindowsProxyTransport.For(selectedProxy.Record.Proxy.Transport);
        var useCarrier = selectedProxy is not null;
        if (selectedProxy is not null && proxyTransport is null)
        {
            throw new ConnectFailureException(ConnectFailureReason.TransportRejected, "proxy-platform-unsupported");
        }

        var wsServerIp = useCarrier
            ? await DialAddressAsync(selectedProxy!.Record.Proxy.Host, dial).ConfigureAwait(false)
                ?? throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "The selected proxy has no reachable address.")
            : null;
        var effectiveMtu = _xray?.Settings.Mtu ?? MtuPlan.ResolveForLink(transport, config);
        if (selectedProxy is not null)
        {
            logger.LogDebug("{Name}: the tunnel uses {Transport} at {Host}:{Port} for {Target}:{TargetPort}",
                name, selectedProxy.Record.Proxy.Transport, selectedProxy.Record.Proxy.Host, selectedProxy.Record.Proxy.Port,
                selectedProxy.TargetHost, selectedProxy.TargetPort);
        }

        var geo = serverRoutes ? null : await store.GetActiveTunnelGeoAsync(name, ct).ConfigureAwait(false);
        // The ranges of this tunnel's share, cut around the networks this machine stands in.
        var requested = serverRoutes ? serverPlan!.Addresses : geo?.Routes ?? [];
        var subnets = routes.LocalSubnets();
        var assigned = AssignedRanges(requested, duties.CarriesDefault);
        var aroundLocal = PrivateNetworks.AroundLocal(assigned, subnets);
        var carriedRoutes = aroundLocal.Carried;
        if (aroundLocal.Left.Count > 0)
        {
            logger.LogInformation("{Name}: {Ranges} lie inside a network this machine stands in, so they stay on its own adapter and off the tunnel", name, string.Join(", ", aroundLocal.Left));
        }

        if (aroundLocal.Kept.Count > 0)
        {
            logger.LogInformation("{Name}: {Networks} are networks this machine stands in, so they stay outside the tunnel although a wider range of the list takes it", name, string.Join(", ", aroundLocal.Kept));
        }

        var geoRoutes = new List<string>(carriedRoutes);
        var domains = geo?.Domains ?? [];
        var apps = geo?.Apps ?? [];

        // Routing list owns DNS/exclusions/AllUdp/IPv6/global-proxy when assigned; else per-config defaults.
        // Loaded early because the IPv6 opt-in below gates the v6-strip, and the global-proxy flag decides split.
        var activeRoutingListId = serverRoutes ? null : await store.GetActiveRoutingListIdAsync(name, ct).ConfigureAwait(false);
        var routingSettings = activeRoutingListId is long activeListId
            ? await store.GetRoutingSettingsAsync(activeListId)
            : null;
        // The assigned list's Direct/Block buckets (its Proxy bucket already rode the projection into geo).
        var activeList = activeRoutingListId is long bucketListId
            ? await store.GetRoutingListAsync(bucketListId)
            : null;

        // A program the list names stands for what this machine found for it last; the search runs again behind the
        // connect, and what it finds is put in force on the tunnel standing.
        var namesApps = activeList is not null && AppFinds.NamesOf(activeList.Rules).Count > 0;
        if (activeList is not null)
        {
            activeList = await AppFinds.ExpandListAsync(store, activeList);
        }

        // Global proxy on = full tunnel minus the Direct bucket; off = split (tunnel only the Proxy bucket). A
        // routing list's flag wins over the config's own split; without a list the config's split stands.
        var geoSplit = serverRoutes ? !serverPlan!.Addresses.Contains("0.0.0.0/0") : activeList is not null
            ? !(routingSettings?.UseGlobalProxy ?? false)
            : (geo?.GeoSplit ?? false);

        logger.LogDebug("{Name}: rules loaded - {Routes} address range(s), {Domains} domain(s), {Apps} app(s); only what they name goes through the tunnel: {Split} [{Elapsed} ms in]",
            name, geoRoutes.Count, domains.Count, apps.Count, geoSplit, connectSw.ElapsedMilliseconds);

        // Block bucket applies always: WFP drops the CIDRs, the DNS proxy refuses the domains (NXDOMAIN). The
        // projection carries this tunnel's own share of the list, which the set readdresses rule by rule.
        var blockRoutes = geo?.BlockRoutes ?? activeList?.BlockRoutes ?? [];
        var blockDomains = geo?.BlockDomains ?? activeList?.BlockDomains ?? [];

        // WFP kill-switch: on in both modes. In split it holds a destination off the physical path until its
        // verdict exists - a packet that leaves earlier carries the real address, which is the leak this prevents.
        // Resolved here because the on-demand router needs it before the DNS proxy starts. It blocks the whole
        // machine bar what it permits, so there is one of it and it belongs to the tunnel carrying what no rule
        // sends elsewhere; a second session cannot install its own into a group the first one holds anyway.
        var killSwitch = duties.CarriesDefault;

        // Traffic a rule hands to another tunnel of the set leaves through that tunnel's adapter, and the block
        // below belongs to this one alone: it permits the adapters standing alongside it too.
        var peers = TunnelPaths.Peers(await store.GetSettingAsync(TunnelPaths.PeersKey(name)))
            .Where(peer => !string.Equals(peer, name, StringComparison.Ordinal))
            .ToArray();
        _knownPeers = peers;
        var sharedSession = duties.CarriesDefault && peers.Length == 0;
        var watchDevice = TunnelDevice.NameOf(name);
        _prepared = null;

        // Every bucket is resolved per destination, whatever its size: nothing is materialized at bring-up.
        var listDirect = (geo?.DirectRoutes ?? activeList?.DirectRoutes ?? []).Concat(aroundLocal.Kept).ToList();

        // Route IPv6 only when the config opts in (ConfigTransport.UseIpv6); otherwise the tunnel stays v4-only:
        // AAAA is answered NODATA so clients fall back to A, and the adapter carries no IPv6 address or routes.
        // A partial dual stack would open a v6 leak/blackhole, so the whole v6 path is gated on this one flag.
        // The config owns this because the server behind it may or may not have an IPv6 address.
        var stripV6 = !(_xray?.Settings.Ipv6 ?? Ipv6Plan.Enabled(transport, original));

        // Domain tracking in split mode, and on a tunnel of the set that carries only what names it: there the
        // full tunnel belongs to another one, and a name its own rule matched reaches it by route alone.
        var trackDomains = domains.Count > 0 && (geoSplit || !duties.CarriesDefault);

        // App tracking only in split mode.
        var trackApps = geoSplit;

        // The applications the list keeps direct leave past the tunnel that carries the machine.
        var passApps = (geoSplit || duties.CarriesDefault ? activeList?.DirectApps : null) ?? Array.Empty<string>();

        var appSettings = await settings.LoadAsync();

        // Tunnel resolver = what the config picks for the names through the tunnel, else what its server picked, else
        // the config DNS, reached through the tunnel; add its /32 to routes. The network of the machine answers them
        // past the tunnel where the config picks it.
        var lanResolvers = dns.CaptureUpstream();
        var handlesNames = duties.HoldsResolver || trackDomains;
        var dnsTransport = serverNames ? DnsTransports.Plain : appSettings.DnsTransport;
        var encrypted = DnsTransports.Of(dnsTransport) != DnsTransports.Plain;
        var ipv6 = !stripV6;
        var allowSignal = !isXray && (transport?.AllowSignal ?? true);
        TunnelServices PlanServices(ServerOffer server, bool resolveNames)
        {
            var local = routes.LocalSubnets();
            var hostRoutes = staging || geoSplit || !duties.CarriesDefault;
            var services = TunnelServices.Plan(original, server, dnsChoice, local, lanResolvers, ipv6, allowSignal, resolveNames, useCarrier, encrypted, hostRoutes, serverPlan);
            return _xray?.FakeDnsRange is { } range ? services with { Routes = [.. services.Routes, range] } : services;
        }

        var services = PlanServices(offer, handlesNames);
        var configDns = services.Servers;
        var tunnelResolver = services.Resolvers;
        var routedResolvers = services.Routed;
        var signal = services.Signal;
        var resolverRoutes = new HashSet<string>(services.Routes, StringComparer.Ordinal);
        foreach (var route in services.Routes)
        {
            if (!geoRoutes.Contains(route))
            {
                geoRoutes.Add(route);
            }
        }

        // Inbound access: the ranges traffic may arrive from ride along with the resolver infrastructure, so the
        // tunnel accepts them and the answers go back the same way. Off by default, and never in the reconcilable set.
        var inboundRoutes = TunnelInbound.Of(config, transport, offer);
        IReadOnlyList<string> inboundAddresses = inboundRoutes.Count > 0
            ? TunnelInbound.Hosts(WgConfigEditor.GetAddresses(config))
            : [];
        foreach (var inbound in inboundRoutes)
        {
            resolverRoutes.Add(inbound);
            if (!geoRoutes.Contains(inbound))
            {
                geoRoutes.Add(inbound);
            }
        }

        // Keep list ownership independent of changing service addresses.
        var infrastructure = new HashSet<string>(inboundRoutes, StringComparer.Ordinal);
        // The private networks the configuration itself reaches, less the ones this machine stands in.
        var ownNetworks = geoSplit && !serverRoutes ? PrivateNetworks.ForTunnel(config, subnets) : [];
        // The ranges the list keeps on the adapter beside the infrastructure.
        var listRules = activeList?.Rules ?? geo?.Rules ?? [];
        var standing = StandingRanges.Of(carriedRoutes, listRules, geoSplit, inboundRoutes.Count > 0, ownNetworks, infrastructure);
        if (serverRoutes && geoSplit)
        {
            var named = carriedRoutes.Except(standing.Return).Except(resolverRoutes).ToArray();
            standing = standing with { Named = named };
        }

        var inboundReturn = standing.Return;
        foreach (var route in inboundReturn)
        {
            if (!geoRoutes.Contains(route))
            {
                geoRoutes.Add(route);
            }
        }

        if (inboundRoutes.Count > 0)
        {
            logger.LogInformation("{Name}: access from the tunnel is on for {Ranges}", name, string.Join(", ", inboundRoutes));
        }

        if (inboundReturn.Count > 0)
        {
            logger.LogInformation("{Name}: answers to {Ranges} take the tunnel from the start, so a request that arrives first is answered too", name, string.Join(", ", inboundReturn));
        }

        var listRoutes = carriedRoutes.Where(r => !infrastructure.Contains(r)).ToList();

        // A range a rule names outright stands from the start: it is one line, not a database, and a destination
        // inside it is otherwise reached only by contact the tracker sees, which an echo request never makes.
        // The list names the ranges, the projection says which of them this tunnel carries: one addressed to
        // another server of the set stands on that server's adapter, not on this one.
        var namedRanges = standing.Named;

        if (namedRanges.Count > 0)
        {
            logger.LogInformation("{Name}: {Ranges} take the tunnel from the start", name, string.Join(", ", namedRanges));
        }

        // The networks of the configuration that no rule of the list speaks about.
        var configNetworks = standing.Networks;

        // A direct or block rule holds a network of the configuration off the tunnel on purpose: say so, or the
        // network going quiet by IP looks like a fault of the tunnel.
        var heldOff = ownNetworks.Where(network => PrivateNetworks.Overlaps(network,
            [.. GeoMaterializer.NamedRanges(listRules, RouteRole.Direct), .. GeoMaterializer.NamedRanges(listRules, RouteRole.Block)])).ToList();
        if (heldOff.Count > 0)
        {
            logger.LogInformation("{Name}: {Ranges} stay off the tunnel: a direct or block rule of the list names them, so they keep the physical path", name, string.Join(", ", heldOff));
        }

        if (configNetworks.Count > 0)
        {
            logger.LogInformation("{Name}: {Ranges} are the networks the configuration itself reaches, so they take the tunnel from the start too", name, string.Join(", ", configNetworks));
        }

        // Verdicts take them as well, or a destination inside one is decided by the list alone.
        IReadOnlyList<string> proxyRanges = configNetworks.Count > 0
            ? [.. carriedRoutes, .. configNetworks]
            : carriedRoutes;

        // Split starts with those and the resolver infrastructure, and a database destination earns its /32 on
        // contact. Materializing a geo database up front is what put thousands of routes on the adapter.
        var startupRoutes = geoSplit ? resolverRoutes.Union(standing.All).ToList() : geoRoutes;
        var declaredRoutes = serverRoutes ? carriedRoutes : _xray?.DefaultRoutes ?? WgConfigEditor.GetAllowedIps(config);
        var planned = StartupAllowedIps(geoSplit, declaredRoutes, startupRoutes, services.Routes, stripV6, duties.CarriesDefault);
        var allowedIps = CarrierLaunch.Prepare(planned, staging, out var deferred);
        var carrierPlan = duties == TunnelDuties.None
            ? ServerRoutePlan.Resolve(offer, transport, isXray, true, dnsLocked) : null;
        var changesEngine = carrierPlan is { FakeDns: true } || encrypted && carrierPlan is { Resolvers.Length: > 0 };
        var usesList = activeRoutingListId is not null;
        var carrierRoutes = carrierPlan is { UseRoutes: true } ? carrierPlan.Addresses : declaredRoutes;
        var standbyRoutes = CarrierLaunch.StandbyRoutes(duties, geoSplit, usesList, changesEngine, carrierRoutes, stripV6);
        var standby = standbyRoutes.Count > 0;
        if (standby)
        {
            deferred = standbyRoutes;
        }
        if (stripV6 && !isXray)
        {
            config = Ipv6Plan.ForTunnel(config, false);
        }

        IReadOnlyList<string> fixedRoutes = geoSplit ? inboundRoutes : declaredRoutes;
        if (allowedIps.Count == 0 && !isXray)
        {
            // Taking the default off a tunnel whose configuration names nothing else leaves it with no ranges at
            // all, and the engine refuses to raise it. It stands on its own address instead, ready for a rule.
            allowedIps = OwnNetworks(WgConfigEditor.GetAddresses(config));
            logger.LogInformation("{Name}: nothing is routed through it, so it comes up carrying its own address only", name);
        }

        if (!isXray)
        {
            config = WgConfigEditor.ApplyAllowedIps(config, allowedIps);
        }
        logger.LogDebug("{Name}: the tunnel will accept {Count} address range(s), packet size {Mtu}, carried by a transport proxy: {Carrier} [{Elapsed} ms in]",
            name, allowedIps.Count, effectiveMtu, useCarrier, connectSw.ElapsedMilliseconds);

        // All-UDP catch-all (split-only); from the routing list or the global setting.
        var allUdp = !serverRoutes && TakesAllUdp(geoSplit, duties.CarriesDefault, routingSettings?.AllUdp, appSettings.TunnelAllUdp);

        // Preferred-DNS overrides the system resolvers for non-tunneled names; empty = auto-detect.
        var preferredDnsServers = (await store.GetConfigDnsAsync(name))?.Servers ?? string.Empty;
        var preferredDns = ParseDnsServers(preferredDnsServers);
        // LAN resolver always captured; local names resolve here, not offshore.
        var upstream = preferredDns.Count > 0 ? preferredDns : lanResolvers;
        // Bypass list: routing list's exclusions or per-config. The LAN floor is added unconditionally below.
        string? storedExclusions;
        if (routingSettings is not null)
        {
            storedExclusions = routingSettings.Exclusions;
        }
        else
        {
            var configExclusions = await store.GetConfigExclusionsAsync(name);
            storedExclusions = configExclusions?.Exclusions;
        }

        var (parsedCidrs, parsedExclusionDomains) = ParseExclusions(storedExclusions ?? string.Empty);
        var exclusionDomains = new List<string>(parsedExclusionDomains);
        // Direct bucket (both modes): its domains stay on the local resolver, off the tunnel, overriding a proxy
        // match. Handed to the proxy on its own so an edited list rebuilds it without a fresh tunnel.
        var directDomains = geo?.DirectDomains ?? activeList?.DirectDomains ?? [];
        // Keep LAN DNS suffixes off-tunnel (split-horizon DNS).
        foreach (var suffix in dns.CaptureLocalDnsSuffixes())
        {
            if (!exclusionDomains.Contains(suffix))
            {
                exclusionDomains.Add(suffix);
            }
        }

        // How many of them the adapters advertise.
        var networkSuffixCount = exclusionDomains.Count - parsedExclusionDomains.Count;

        if (exclusionDomains.Count > parsedExclusionDomains.Count)
        {
            logger.LogInformation("names ending in {Suffixes} belong to your own network, so they keep resolving there and never go through the tunnel", string.Join(", ", exclusionDomains.Skip(parsedExclusionDomains.Count)));
        }
        // Keeps the proxy name on the physical resolver.
        if (selectedProxy is not null && !IPAddress.TryParse(selectedProxy.Record.Proxy.Host, out _))
        {
            exclusionDomains.Add(selectedProxy.Record.Proxy.Host);
        }

        // Plain-UDP endpoint: pin it to an IP resolved via the still-clean LAN resolver so the engine does no
        // DNS at bring-up - full tunnel would otherwise resolve the host through the not-yet-up tunnel and die
        // with "No such host". The stored config keeps the hostname; only this in-memory copy carries the IP.
        // Keep the host on-LAN too, so if it stays a hostname the engine resolves it off-tunnel.
        var directEndpoint = _xray is { } xray
            ? (xray.Endpoint.IdnHost, xray.Endpoint.Port)
            : useCarrier ? null : TunnelEndpoint.Parse(WgConfigEditor.GetEndpoint(config));
        var directAddress = directEndpoint is { } parsed
            ? await PinEndpointAsync(name, parsed.Host, dial).ConfigureAwait(false)
            : null;
        if (directEndpoint is { } endpointParts && !IPAddress.TryParse(endpointParts.Host, out _))
        {
            if (!exclusionDomains.Contains(endpointParts.Host))
            {
                exclusionDomains.Add(endpointParts.Host);
            }

            if (directAddress is not null && !isXray)
            {
                config = WgConfigEditor.SetEndpoint(config, new IPEndPoint(directAddress, endpointParts.Port).ToString());
                logger.LogInformation("the server name {Host} was resolved to {Ip} before the tunnel came up and is held there, so it stays reachable once DNS moves into the tunnel", endpointParts.Host, directAddress);
            }
            else if (directAddress is null)
            {
                logger.LogWarning("the server name {Host} could not be resolved before the tunnel came up; the connection will try to resolve it itself and may fail with 'no such host'", endpointParts.Host);
            }
        }

        // Probe for the underlay hop. Read from the endpoint because it keeps an explicit off-tunnel route, so the
        // lookup still answers with the physical gateway after the tunnel's default halves are installed.
        var peerTransports = "null";
        IReadOnlyCollection<PeerTransport> xrayTransports = [];
        var xrayEndpointRoutes = new List<string>();
        if (_xray is { } engine)
        {
            if (directAddress is null)
            {
                throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "No address of the Xray server is reachable.");
            }

            var servers = new Dictionary<Uri, string> { [engine.Endpoint] = directAddress.ToString() };
            foreach (var server in engine.Servers)
            {
                if (server == engine.Endpoint)
                {
                    continue;
                }

                ct.ThrowIfCancellationRequested();
                var address = await DialAddressAsync(server.IdnHost, dial).ConfigureAwait(false);
                if (address is null)
                {
                    throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, $"Could not resolve Xray outbound {server.IdnHost}.");
                }

                servers.Add(server, address.ToString());
                var prefix = address.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
                xrayEndpointRoutes.Add($"{address}/{prefix}");
            }

            await engine.PrepareAsync(servers, allowedIps, tunnelResolver, routes, logger, ct).ConfigureAwait(false);
            xrayTransports = PeerTransports.Xray(servers);
            peerTransports = PeerTransports.DescribeXray(xrayTransports);
        }
        else if (directAddress is not null && directEndpoint is { } direct)
        {
            peerTransports = PeerTransports.DescribeAmnezia(directAddress, direct.Port);
        }

        var underlayProbe = wsServerIp ?? directAddress;
        var separateProbe = underlayProbe is not null
            && (underlayProbe.AddressFamily == AddressFamily.InterNetworkV6 || IPAddress.IsLoopback(underlayProbe));
        var routingProbe = separateProbe ? IPAddress.Parse("192.0.2.1") : underlayProbe;

        // Bypass floor = the connected subnets, always: a full tunnel with the kill-switch must never
        // blackhole the local LAN, and a split tunnel honours the same manual list. Stored exclusions add to
        // the floor, they never replace it.
        var exclusionCidrs = new List<string>(routes.DefaultExclusionEntries());
        // A geoip country rule brings tens of thousands of entries; a scan per entry is quadratic.
        var seenCidrs = new HashSet<string>(exclusionCidrs, StringComparer.Ordinal);
        foreach (var cidr in parsedCidrs)
        {
            if (seenCidrs.Add(cidr))
            {
                exclusionCidrs.Add(cidr);
            }
        }

        foreach (var cidr in xrayEndpointRoutes)
        {
            if (seenCidrs.Add(cidr))
            {
                exclusionCidrs.Add(cidr);
            }
        }

        // The own network's resolvers outside the ranges kept off the tunnel keep their own path in a full tunnel, and
        // in a split one as well where the names through the tunnel are left to them: a range of the list may cover them.
        var lanResolverRoutes = geoSplit && !services.Network ? new List<string>() : OffLinkResolvers(lanResolvers, services.Network ? routedResolvers : [.. tunnelResolver, .. routedResolvers], exclusionCidrs);
        foreach (var cidr in lanResolverRoutes)
        {
            if (seenCidrs.Add(cidr))
            {
                exclusionCidrs.Add(cidr);
            }
        }

        if (lanResolverRoutes.Count > 0)
        {
            logger.LogInformation("{Name}: your own network's resolvers {Resolvers} stand outside the networks this machine is in, so they are reached past the tunnel and the names kept off it keep resolving", name, string.Join(", ", lanResolverRoutes));
        }

        var directDns = _xray?.DirectDns;
        var directDnsRoute = directDns is null ? null : $"{directDns}/{(directDns.AddressFamily == AddressFamily.InterNetwork ? 32 : 128)}";
        if (directDnsRoute is not null && seenCidrs.Add(directDnsRoute))
        {
            exclusionCidrs.Add(directDnsRoute);
        }

        // The Direct bucket is not materialized here at all: each of its prefixes becomes a host route on contact.

        // Adjacent prefixes fold into one another, cutting both the route table and the WFP filter set.
        var bypassCidrs = CidrAggregator.Aggregate(exclusionCidrs);
        if (bypassCidrs.Count < exclusionCidrs.Count)
        {
            logger.LogInformation("{From} address ranges kept out of the tunnel were merged into {To}, which shortens the route table and the firewall rules", exclusionCidrs.Count, bypassCidrs.Count);
        }

        IReadOnlyList<string> redirectServers = [];

        var localIsLan = geoSplit && !(serverRoutes && serverNames);
        var localResolver = localIsLan
            ? (upstream.Count > 0 ? upstream : tunnelResolver)
            : tunnelResolver;

        // One tracker shared by DNS and app paths; created before the tracker starts so its loop stops with the session.
        using var sessionCts = CancellationTokenSource.CreateLinkedTokenSource(ct);

        // The VPNs of other programs keep their adapters, the ranges they lead and the way to their servers beside this
        // tunnel.
        var otherVpns = appSettings.OtherVpn ? new OtherVpnKeeper(name, routes, firewall, logger, duties.CarriesDefault) : null;
        if (otherVpns is not null)
        {
            await otherVpns.ScanAsync(sessionCts.Token);
        }

        // Verdict path for a database-sized Direct bucket: nothing is installed at connect, and a destination earns
        // its host route on first contact - from a DNS answer, or from an ETW connect event when it never resolved.
        // The proxy bucket is passed too: it decides precedence on an overlap, and in split it marks the addresses a
        // proxy range would otherwise pull into the tunnel. Built before the tracker, which consults it before
        // routing a resolved name into the tunnel.
        var synReset = new SynSentReset(name, loggerFactory.CreateLogger<SynSentReset>());
        var destinationKey = isXray ? XrayAllowedDestinations.Tunnel : WgConfigEditor.GetPeerPublicKey(config);
        var destinations = EngineDestinations;
        var applier = new RouteApplier(
            routes,
            firewall,
            destinations,
            name,
            destinationKey,
            () => routingProbe is null ? (null, 0u) : routes.EndpointHop(routingProbe),
            killSwitch,
            synReset);
        // The probe attributes each live connection to its process, so a matched app's destination is never taken
        // for ordinary traffic and settled onto the physical path.
        var liveDestinations = new TcpTableProbe();
        // The resolver addresses are handed over as pinned: a list range that covers one would otherwise make the
        // cache own its route and reclaim it as idle, because the agent's own queries are attributed to no process.
        // Nothing an earlier session held survives into this one: its verdicts were taken under the list of its own
        // time, and its routes would outlive the interface they were installed on.
        if (session.Cache is { Size: > 0 } previous)
        {
            logger.LogInformation("{Name}: {Count} address(es) held by the previous session are released; this one decides every destination again by the list in force now", name, previous.Size);
            previous.RemoveAll();
        }

        session.Clear();
        // The inbound ranges join the resolvers outside the cache: a Direct rule covering the tunnel network would
        // otherwise pull the answers onto the physical path.
        var initialPins = services.Pins(geoSplit);
        var pinnedRoutes = new List<string>(initialPins);
        pinnedRoutes.AddRange(inboundRoutes);
        // What the rules and the connection itself send through the tunnel stays open to the programs the list
        // keeps direct.
        _throughPinned = [.. pinnedRoutes];
        _throughRanges = proxyRanges;
        _throughTunnel = [.. proxyRanges, .. _throughPinned];
        // The server and the own network's resolvers keep the routes set up for them.
        var bypassed = new List<string>(lanResolverRoutes);
        bypassed.AddRange(xrayEndpointRoutes);
        if (directDnsRoute is not null)
        {
            bypassed.Add(directDnsRoute);
        }
        if (underlayProbe is { AddressFamily: AddressFamily.InterNetwork } serverAddress)
        {
            bypassed.Add($"{serverAddress}/32");
        }

        pinnedRoutes.AddRange(bypassed);

        _standingBasis = new StandingBasis(geoSplit, ownNetworks, infrastructure, [.. pinnedRoutes], inboundRoutes, inboundAddresses);
        _standing = standing;
        pinnedRoutes.AddRange(inboundReturn);
        var routing = new RoutingCache(applier, liveDestinations, geoSplit, proxyRanges, listDirect, blockRoutes, appSettings.RouteTtlSeconds, loggerFactory.CreateLogger<RoutingCache>(), pinnedRoutes, duties.CarriesDefault);
        var tunnelAddresses = _xray?.Addresses ?? WgConfigEditor.GetAddresses(config);
        var expectedAddresses = TunnelAddressCheck.Expected(tunnelAddresses);
        routing.Spare(expectedAddresses);
        var adapterIndex = default(uint?);
        uint? TunnelInterface() => adapterIndex ??= routes.FindTunnelIndex(name);
        SetRangeOwners(routing, standing, peers, TunnelInterface);
        RefreshAppNetworks(routes, routing, null);
        // What the previous session used most is taken back from the store: the verdicts an address settled are
        // taken again under the list in force now, and each takes its path with the connection.
        if (!serverRoutes)
        {
            var rememberedApps = geoSplit ? apps : passApps;
            var memory = new StoredRouteMemory(store, name, rememberedApps, domains, directDomains, blockDomains);
            routing.SetMemory(memory);
        }

        // The tunnel that holds the leak protection routes a dropped datagram to an address no list names into itself.
        var flows = default(NetworkFlowTracker);
        if (allUdp && killSwitch)
        {
            routing.SetDatagramRule(address => flows?.TakeDatagram(address) ?? false);
        }

        session.SetCache(routing);
        session.SetBypassed(bypassed);
        session.SetPlan(RoutingMode(geoSplit, activeList is not null), activeList?.Name ?? string.Empty,
            allowedIps);
        // The agent answers the UI from its own process, where these caches do not exist, and a rule change is
        // announced the same way instead of being polled for.
        var runningPeer = DescribePeer(node, original, config);
        var signalOpened = false;
        var firewallReady = Task.CompletedTask;
        var guardSettled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ownership = new CarrierOwnership(!staging && !standby);
        var promotion = default(Lazy<Task<bool>>);
        var demotion = default(Func<CancellationToken, Task<RuntimeSnapshotPipe.CarrierDemotion>>);
        var roleLifetime = default(CancellationTokenSource);
        var standbyHandlesNames = handlesNames;
        var reversible = standby && carrierPlan is null;

        var changes = new SemaphoreSlim(1, 1);
        var peerKeyForServices = WgConfigEditor.GetPeerPublicKey(original);
        bool UpdateResolverRoutes(bool carriesDomains)
        {
            var required = _duties.HoldsResolver || carriesDomains;
            if (required == handlesNames)
            {
                return true;
            }

            if (destinationKey is null || routing is null || _standingBasis is not { } basis)
            {
                return false;
            }

            var next = PlanServices(offer, required);
            if (!RefreshRoutes(name, destinationKey, routing, basis, fixedRoutes, services, next))
            {
                return false;
            }

            services = next;
            handlesNames = required;
            return true;
        }

        async Task<string> ChangeAsync(string op, CancellationToken ct)
        {
            await changes.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (op is RuntimeSnapshotPipe.OpRules or RuntimeSnapshotPipe.OpPrepareRules)
                {
                    if (serverRoutes)
                    {
                        return await ConfirmServerRulesAsync(store, name, ct).ConfigureAwait(false);
                    }

                    var prepareOnly = op == RuntimeSnapshotPipe.OpPrepareRules;
                    var changed = await ChangeRulesAsync(routing, name, prepareOnly, UpdateResolverRoutes, ct).ConfigureAwait(false);
                    return changed ? "ok" : "-";
                }

                if (linked || peerKeyForServices is null || _standingBasis is not { } basis)
                {
                    return "-";
                }

                var fresh = await ServerOfferStore.ReadAsync(store, name, original, ct).ConfigureAwait(false);
                if (!fresh.Ours || fresh.Routes?.Revision != offer.Routes?.Revision)
                {
                    return "-";
                }

                var next = PlanServices(fresh, handlesNames);
                var newSignal = !TunnelSignal.Same(services.Signal, next.Signal);
                if (newSignal)
                {
                    await firewallReady.WaitAsync(ct).ConfigureAwait(false);
                }

                ct.ThrowIfCancellationRequested();
                if (!RefreshRoutes(name, peerKeyForServices, routing, basis, fixedRoutes, services, next))
                {
                    return "-";
                }

                if (newSignal)
                {
                    firewall.UpdateSignal(next.Signal);
                    if (next.Signal is { } place)
                    {
                        signalOpened = InboundFirewall.AllowSignal(name, place, logger);
                    }
                    else if (signalOpened)
                    {
                        InboundFirewall.RemoveSignal(name, logger);
                        signalOpened = false;
                    }
                }

                if (session.Proxy?.UpdateTunnel(next.Resolvers, next.Network) == true && _duties.HoldsResolver)
                {
                    dns.FlushCache();
                }

                offer = fresh;
                services = next;
                return "ok";
            }
            finally
            {
                changes.Release();
            }
        }

        var hotspot = default(HotspotGateway);
        var gatewayLoop = Task.CompletedTask;
        var gatewayDecided = false;
        Task<string> HandleRuntimeAsync(string op, CancellationToken ct)
        {
            if (op == RuntimeSnapshotPipe.OpLogSettings)
            {
                return logSettings.ReplyAsync(ct);
            }

            if (op == RuntimeSnapshotPipe.OpPrepareHotspot)
            {
                var decided = Volatile.Read(ref gatewayDecided);
                var current = Volatile.Read(ref hotspot);
                current?.PrepareSharing();
                var required = current is not null || !decided;
                var status = new RuntimeSnapshotPipe.HotspotPreparation(required);
                var result = System.Text.Json.JsonSerializer.Serialize(status);
                return Task.FromResult(result);
            }

            if (op == RuntimeSnapshotPipe.OpGateway)
            {
                var snapshot = Volatile.Read(ref hotspot)?.Snapshot();
                var appPid = _appGateway?.Pid;
                var status = new GatewaySession(Environment.ProcessId, appPid, snapshot);
                var reply = System.Text.Json.JsonSerializer.Serialize(status);
                return Task.FromResult(reply);
            }

            if (op is RuntimeSnapshotPipe.OpKnownNames or RuntimeSnapshotPipe.OpHandoff)
            {
                var source = session.Tracker;
                if (source is not null && !source.WarmStartCompleted.IsCompleted)
                {
                    return Task.FromResult("null");
                }

                if (op == RuntimeSnapshotPipe.OpHandoff)
                {
                    var held = routing.Snapshot();
                    var destinations = FleetHandoff.Destinations(source, held);
                    var reply = System.Text.Json.JsonSerializer.Serialize(destinations);
                    return Task.FromResult(reply);
                }

                var known = source?.SnapshotNames() ?? new KnownNames(0, []);
                var json = System.Text.Json.JsonSerializer.Serialize(known);
                return Task.FromResult(json);
            }

            if (op is RuntimeSnapshotPipe.OpOffer or RuntimeSnapshotPipe.OpRules or RuntimeSnapshotPipe.OpPrepareRules)
            {
                return ChangeAsync(op, ct);
            }

            if (op == RuntimeSnapshotPipe.OpDemoteCarrier)
            {
                return ReportDemotionAsync(ct);
            }

            if (op is RuntimeSnapshotPipe.OpVpnPeer or RuntimeSnapshotPipe.OpGuardedVpnPeer
                or RuntimeSnapshotPipe.OpActivateCarrier or RuntimeSnapshotPipe.OpProtectCarrier or RuntimeSnapshotPipe.OpCheckStandby)
            {
                return ReportVpnPeerAsync(op, ct);
            }

            if (op == RuntimeSnapshotPipe.OpPeerTransports)
            {
                return Task.FromResult(peerTransports);
            }

            if (op == RuntimeSnapshotPipe.OpXrayState)
            {
                var state = _xray?.State ?? "starting";
                var payload = System.Text.Json.JsonSerializer.Serialize(state);
                return Task.FromResult(payload);
            }

            if (op == RuntimeSnapshotPipe.OpCancelStartup)
            {
                sessionCts.Cancel();
                return Task.FromResult("ok");
            }

            return ServeAsync(op, routing, name, ct);
        }

        async Task<string> ReportDemotionAsync(CancellationToken ct)
        {
            var release = Volatile.Read(ref demotion);
            var result = release is null
                ? RuntimeSnapshotPipe.CarrierDemotion.Unsupported
                : await release(ct).ConfigureAwait(false);
            return System.Text.Json.JsonSerializer.Serialize(result);
        }

        async Task ActivateAsync(CarrierOwnership current, CancellationToken token)
        {
            await changes.WaitAsync(token).ConfigureAwait(false);
            try
            {
                if (current != ownership || current.Activation.Task.IsCompleted || !firewall.Enabled
                    || sessionCts.IsCancellationRequested || _xray is { State: "stalled" })
                {
                    return;
                }

                if (TunnelInterface() is not { } index || destinationKey is null)
                {
                    return;
                }

                var installed = TunnelServices.Apply([], deferred, _ => false,
                    added => destinations.AddAllowedIps(name, destinationKey, added),
                    route => routes.AddTunnelCidr(route, index),
                    route => routes.RemoveTunnelCidr(route, index),
                    retired => destinations.RemoveAllowedIps(name, destinationKey, retired));
                if (!installed)
                {
                    logger.LogWarning("{Name}: could not activate the default routes", name);
                    return;
                }

                if (!dns.CommitTransfer(name))
                {
                    foreach (var route in deferred)
                    {
                        routes.RemoveTunnelCidr(route, index);
                    }

                    destinations.RemoveAllowedIps(name, destinationKey, deferred);
                    return;
                }

                if (standby)
                {
                    routing.Promote();
                    planned = [.. session.ConfigRoutes.Union(deferred, StringComparer.Ordinal)];
                }

                var mode = RoutingMode(geoSplit, activeList is not null);
                var list = activeList?.Name ?? string.Empty;
                session.SetPlan(mode, list, planned);
                current.Activation.TrySetResult();
            }
            finally
            {
                changes.Release();
            }
        }

        async Task<string> ReportVpnPeerAsync(string op, CancellationToken ct)
        {
            var requireGuard = op != RuntimeSnapshotPipe.OpVpnPeer;
            var ready = !requireGuard || await guardSettled.Task.WaitAsync(ct).ConfigureAwait(false);
            var stalled = _xray is { State: "stalled" };
            if (op == RuntimeSnapshotPipe.OpCheckStandby && _xray is { } standbyEngine)
            {
                var carrying = ready && await standbyEngine.CheckStandbyAsync(name, routes, logger, ct).ConfigureAwait(false);
                stalled |= !carrying;
            }

            var request = op == RuntimeSnapshotPipe.OpActivateCarrier;
            var current = Volatile.Read(ref ownership);
            var upgrade = Volatile.Read(ref promotion);
            if (ready && request && upgrade is not null && _xray is not { State: "stalled" })
            {
                ready = await upgrade.Value.WaitAsync(ct).ConfigureAwait(false);
            }

            if (current != Volatile.Read(ref ownership))
            {
                return "null";
            }

            var promoted = upgrade is { IsValueCreated: true } && upgrade.Value.IsCompletedSuccessfully && upgrade.Value.Result;
            var carriesDefault = killSwitch || promoted;
            if (ready && carriesDefault && firewall.Enabled && request && !current.Activation.Task.IsCompleted)
            {
                current.Authorization.TrySetResult();
                if (_resolverReady && DnsConfigurator.OwnsRedirect(name))
                {
                    await ActivateAsync(current, ct).ConfigureAwait(false);
                }
            }

            var armed = ready && firewall.Enabled;
            if (armed && carriesDefault && op == RuntimeSnapshotPipe.OpProtectCarrier)
            {
                current.Protect = true;
                if (current.Activation.Task.IsCompletedSuccessfully && redirectServers.Count > 0)
                {
                    await current.ResolverStarted.Task.WaitAsync(ct).ConfigureAwait(false);
                }
            }

            if (current != Volatile.Read(ref ownership))
            {
                return "null";
            }

            var resolverReady = requireGuard && armed && carriesDefault && _resolverReady && DnsConfigurator.OwnsRedirect(name);
            var active = current.Activation.Task.IsCompletedSuccessfully;
            var protectedService = false;
            if (requireGuard && armed && carriesDefault && current.Protect && active)
            {
                var readyToServe = redirectServers.Count == 0 || resolverReady;
                protectedService = readyToServe && !sessionCts.IsCancellationRequested && firewall.ConfirmCarrier();
                armed = protectedService;
            }

            var report = runningPeer with
            {
                Guarded = armed && carriesDefault,
                Split = geoSplit || !carriesDefault,
                CanPromote = armed && upgrade is { IsValueCreated: false } && !stalled,
                Stalled = stalled || _xray is { State: "stalled" },
                RoutesReady = requireGuard && armed && (!carriesDefault || active),
                ResolverReady = resolverReady,
                ServiceProtected = protectedService,
                StandbyAdapterLuid = armed && !carriesDefault ? firewall.StandbyAdapterLuid : 0,
            };
            return System.Text.Json.JsonSerializer.Serialize(report);
        }

        _ = Task.Run(() => RuntimeSnapshotPipe.ServeAsync(name, HandleRuntimeAsync, logger, sessionCts.Token));
        _ = ProtectionPipe.ServeAsync(name, _protection, logger, sessionCts.Token);
        var idleRouteRecheck = TimeSpan.FromSeconds(30);
        _ = Task.Run(() => routing.RunAsync(sessionCts.Token, idleRouteRecheck));
        _ = Task.Run(() => routing.PumpAsync(sessionCts.Token));
        var ranges = routing.RangeCounts;
        logger.LogInformation("{Name}: routing rules ready - {Proxy} range(s) go through the tunnel, {Direct} stay outside it, {Block} are refused; each address is decided when it is first used and forgotten after {Ttl} s unused",
            name, ranges.Proxy, ranges.Direct, ranges.Block, routing.TtlSeconds);

        // Tracker when there's live work or a routing list drives the split.
        DomainTracker? tracker = null;
        if (trackDomains || trackApps || allUdp || (geoSplit && activeRoutingListId is not null))
        {
            var peer = destinationKey;
            if (peer is not null)
            {
                // Started after the geo-domain sink is attached to avoid a rebuild race.
                // With lazy ranges the tracker owns only what it installs: the advertised set at bring-up is the
                // resolver infrastructure and the ranges the rules name, and a database category is decided per
                // destination by the cache.
                var trackerStatic = geoSplit ? startupRoutes : geoRoutes;
                var trackerList = geoSplit ? standing.All.ToList() : listRoutes;
                tracker = new DomainTracker(store, routes, destinations, loggerFactory.CreateLogger<DomainTracker>(), name, peer, trackerStatic, trackerList, appSettings.RouteTtlSeconds, stripV6, routing, synReset);
                tracker.SetServices(services.Routes);
                session.SetTracker(tracker);
                routing.SetAdoptionCheck(tracker.Holds);
            }
        }

        _processImages = new ProcessImages();
        var matcher = default(AppMatcher);
        var appDns = default(AppDnsTracker);
        var passDns = default(AppDnsTracker);
        if (trackApps && tracker is not null)
        {
            matcher = new AppMatcher(apps, loggerFactory.CreateLogger<AppMatcher>(), _processImages);
            _appMatcher = matcher;
            matcher.ReportRuleProblems();
            appDns = new AppDnsTracker(matcher, loggerFactory.CreateLogger<AppDnsTracker>(), WatchSession.Name(WatchSession.Names, sharedSession, watchDevice));
            routing.SetAppMatch(matcher.MatchesDevicePath);
            liveDestinations.SetAppMatch(matcher.MatchPids);
        }

        if (geoSplit || duties.CarriesDefault)
        {
            var directMatcher = new AppMatcher(passApps, loggerFactory.CreateLogger<AppMatcher>(), _processImages, past: true);
            _directAppMatcher = directMatcher;
            directMatcher.ReportRuleProblems();
            routing.SetDirectAppMatch(directMatcher.MatchesDevicePath);
            liveDestinations.SetDirectAppMatch(directMatcher.MatchPids);
            routing.AppDestination += address => synReset.AbortOwnedThroughTunnel([address], directMatcher.MatchPids);
            passDns = new AppDnsTracker(directMatcher, loggerFactory.CreateLogger<AppDnsTracker>(), WatchSession.Name(WatchSession.Names + "-direct", sharedSession, watchDevice), past: true);
        }

        var blockRules = ApplicationRules(activeList, RouteRole.Block);
        var blockLogger = loggerFactory.CreateLogger<AppMatcher>();
        var blockMatcher = new AppMatcher(blockRules, blockLogger, _processImages);
        using var applicationBlocks = new ApplicationBlockRefresh(blockMatcher, firewall.BlockApplications, logger);
        _applicationBlocks = applicationBlocks;

        // Sessions of the named applications are taken onto an adapter of their own, where each is decided knowing
        // which program opened it. A routing table names no program, so this is the only place the rule can hold
        // for one application without holding for every other that shares the address.
        if (trackApps && matcher is { HasMatchers: true } && AppGateway.Wanted())
        {
            // The carrier's address is kept out of the adapter beside the local networks.
            var keptOut = new List<string>(exclusionCidrs);
            if (underlayProbe is { } underlay)
            {
                keptOut.Add(underlay + "/32");
            }

            _appGateway = AppGateway.TryStart(
                TunnelDevice.NameOf(name),
                apps,
                matcher.Owned,
                GeoIpRanges.Build(carriedRoutes),
                GeoIpRanges.Build(listDirect),
                GeoIpRanges.Build(blockRoutes),
                keptOut,
                effectiveMtu,
                loggerFactory.CreateLogger<AppGateway>());
            if (_appGateway is not null && WgConfigEditor.GetPeerPublicKey(config) is { } peerKey)
            {
                // A session taken onto the adapter leaves through the tunnel without the cache having decided its
                // address first, so the peer has to accept what was never advertised for it. The engine answers only
                // once its own pipe stands, which is why this waits for it instead of being said here and now.
                _ = Task.Run(async () =>
                {
                    for (var attempt = 0; attempt < CarryEverythingTries; attempt++)
                    {
                        try
                        {
                            uapi.AddAllowedIps(TunnelDevice.NameOf(name), peerKey, ["0.0.0.0/0"]);
                            logger.LogInformation("{Name}: the peer carries every destination while the applications ride their own adapter", name);
                            return;
                        }
                        catch (Exception ex)
                        {
                            if (attempt == CarryEverythingTries - 1)
                            {
                                logger.LogWarning(ex, "{Name}: the peer would not take the whole range, so the carried applications reach only what the rules advertised", name);
                                return;
                            }

                            await Task.Delay(CarryEverythingWaitMs, sessionCts.Token);
                        }
                    }
                }, sessionCts.Token);
            }
        }

        // An app that reaches bare addresses has no name to resolve, so each of them is learned by watching the app
        // fail once. Remembering them turns that into a one-off: they are routed at the next bring-up, and the
        // moment one of them reappears the rest go with it.
        var appMemory = default(AppDestinationMemory);
        if (matcher is not null && tracker is not null)
        {
            var memoryLogger = loggerFactory.CreateLogger<AppDestinationMemory>();
            appMemory = new AppDestinationMemory(store, tracker, name, apps, memoryLogger);
            routing.AppDestination += appMemory.Note;
            tracker.SetAppDestinationSink(appMemory.Note);
            tracker.SetAppMemoryCheck(appMemory.Holds);
        }

        // The names the network of the machine answers leave by the routing table, over plain DNS, and follow it when
        // the machine moves to another network.
        var networkAnswers = services.Network;
        var trackedDomains = trackDomains ? domains : [];
        var proxy = StartProxy(trackedDomains, blockDomains, stripV6, localIsLan, tunnelResolver, localResolver, lanResolvers, exclusionDomains, directDomains, tracker, appDns, passDns, routing, duties.HoldsResolver, TunnelInterface, dnsTransport, appSettings.RouteTtlSeconds, networkAnswers, serverPlan);
        session.SetProxy(proxy);

        // The names kept on the own network with these suffixes.
        IReadOnlyList<string> LocalsWith(IReadOnlyList<string> suffixes)
        {
            var locals = new List<string>(parsedExclusionDomains);
            foreach (var suffix in suffixes)
            {
                if (!locals.Contains(suffix))
                {
                    locals.Add(suffix);
                }
            }

            locals.AddRange(exclusionDomains.Skip(parsedExclusionDomains.Count + networkSuffixCount));
            return locals;
        }

        if (proxy is not null && otherVpns is not null)
        {
            var resolvers = dns.CaptureSuffixResolvers();
            var pools = SuffixPools(resolvers);
            proxy.UpdateSuffixPools(pools);
        }

        var localFollows = localIsLan && preferredDns.Count == 0;
        var bySuffix = otherVpns is not null;
        void RefreshLan()
        {
            ReadLan(name, proxy, LocalsWith, localFollows, bySuffix, routing, tracker);
        }

        _ = Task.Run(() => FollowLanAsync(RefreshLan, sessionCts.Token));

        // Keeps the other VPNs squared with the tunnel as they come and go; a destination one of them leads now is
        // decided again, so a host route of the cache does not hold it on the tunnel.
        if (otherVpns is not null)
        {
            otherVpns.Changed = () =>
            {
                var released = routing?.ReleaseLedElsewhere(address => routes.OwnPath(address) is not null) ?? 0;
                if (released > 0)
                {
                    logger.LogInformation("{Name}: {Count} destination(s) another VPN leads now were released from the routing cache and are decided again on their next packet", name, released);
                }
            };
            _ = Task.Run(() => otherVpns.FollowAsync(sessionCts.Token));
        }

        // This machine looks addresses up through one tunnel, so a name matched by a rule riding another one
        // never reaches that one. The holder learns who owns which names and hands each over; the owner looks
        // it up and carries the addresses. A machine keeping one tunnel has nobody standing alongside.
        _lent = null;
        if (peers.Length > 0)
        {
            await AdoptLentAsync(name, sessionCts.Token).ConfigureAwait(false);
            if (!duties.HoldsResolver && domains.Count > 0)
            {
                // The holder may have read the sets before this tunnel wrote its own, so it is told again.
                foreach (var peer in peers)
                {
                    _ = Task.Run(() => RuntimeSnapshotPipe.Send(peer, RuntimeSnapshotPipe.OpLent, logger));
                }
            }
        }

        // The clients of the access point go out under the rules of this machine: what they open is terminated
        // on an adapter of ours and opened again here, so the routing table decides it and the sharing NAT does
        // not. The gateway follows the point up and down, and goes away with this session. There is one adapter
        // for it on a machine, and it belongs to the tunnel carrying what no rule sends elsewhere - that is the
        // path a shared client's traffic takes.
        // An address the system got for a name in place of a real one, the way a corporate resolver answers a blocked
        // site, goes into the same gateway: its connections are opened again by the name they carry, behind the
        // tunnel where the rules send that name.
        var substituted = new SubstitutedAddresses();
        void PrepareGateway(DnsProxy resolver)
        {
            if (routing is null)
            {
                return;
            }

            var gatewayLogger = loggerFactory.CreateLogger<HotspotGateway>();
            var guard = HotspotGateway.CreateGuard(gatewayLogger);
            var outboundLogger = loggerFactory.CreateLogger<NamedProxyOutbound>();
            var outbound = new NamedProxyOutbound(resolver, substituted, TunnelInterface,
                () => routingProbe is null ? 0u : routes.EndpointHop(routingProbe).InterfaceIndex,
                outboundLogger, guard);
            resolver.SetSubstituted(substituted);
            var gateway = new HotspotGateway(name, resolver, routes, firewall, outbound, effectiveMtu, routing.Note,
                gatewayLogger, store, substituted, _protection.Gateway, guard);
            Volatile.Write(ref hotspot, gateway);
        }

        if (proxy is not null && duties.CarriesDefault)
        {
            PrepareGateway(proxy);
        }

        Volatile.Write(ref gatewayDecided, true);

        // Per-app DNS: a name queried by a matched app resolves through the tunnel and routes its answer. On
        // learn, drop the proxy's pre-mark answer AND flush the OS resolver cache so the app's retry re-queries
        // through the proxy instead of Dnscache's cached pre-mark result (mirrors the geo live-add flush). The
        // flush is coalesced because a chatty app learns many names.
        if (proxy is not null && appDns is not null)
        {
            // A promoted domain takes the same path as an ETW-learned name: apps with their own resolver (Chromium)
            // never reach DNS-Client, so their domains are learned from the traffic they generate.
            if (tracker is not null)
            {
                tracker.DomainPromoted += appDns.MarkName;
            }

            var learnFlush = new SemaphoreSlim(0, 1);
            appDns.NameLearned += learnedName =>
            {
                proxy.InvalidateName(learnedName);
                try
                {
                    learnFlush.Release();
                }
                catch (SemaphoreFullException)
                {
                }
            };
            _ = Task.Run(async () =>
            {
                try
                {
                    while (!sessionCts.Token.IsCancellationRequested)
                    {
                        await learnFlush.WaitAsync(sessionCts.Token);
                        // Collapse a burst of newly-learned names into one flush.
                        await Task.Delay(500, sessionCts.Token);
                        while (learnFlush.Wait(0))
                        {
                        }

                        dns.FlushCache();
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
            appDns.Watch(sessionCts.Token);
        }

        // An ask reported only after the answer went out still routes what the name answered with, for the next try.
        if (proxy is not null && passDns is not null)
        {
            passDns.NameLearned += proxy.PassKnown;
            passDns.Watch(sessionCts.Token);
        }

        if (tracker is not null)
        {
            _ = Task.Run(() => tracker.RunAsync(sessionCts.Token));
        }

        if (proxy?.BoundV4 is not null)
        {
            redirectServers = [proxy.BoundV4.ToString()];
        }
        else if (duties.HoldsResolver)
        {
            // Loopback :53 busy - fall back to direct resolvers.
            redirectServers = configDns.Count > 0 ? configDns : upstream;
            logger.LogWarning("the local IPv4 DNS listener is unavailable; the resolvers are used directly and rules by address remain active");
        }

        logger.LogDebug("{Name}: name handling {State}, domain tracking {Tracker} [{Elapsed} ms in]",
            name, proxy?.BoundV4 is not null ? $"listening on {proxy.BoundV4}" : "unavailable", tracker is not null ? "on" : "off", connectSw.ElapsedMilliseconds);

        // Strip DNS from config; we apply it on the adapter ourselves.
        if (!isXray)
        {
            config = WgConfigEditor.RemoveDns(config);
        }

        // Defer the DNS redirect until the peer first answers. The proxy is already bound, but until the tunnel
        // is up it can only answer tunnel-routed names once the handshake lands; redirecting up front strands the
        // box's resolver for the whole dial when the endpoint never answers (a censored or unreachable server).
        // Mirror the kill-switch's deferral so a dial that never handshakes leaves the OS resolver working.
        var applied = false;
        var dnsApplyTask = Task.CompletedTask;
        void StartResolver(bool transfer, CancellationToken token)
        {
            applied = true;
            if (transfer)
            {
                dns.BeginTransfer(name);
            }

            var learner = proxy is null ? null : new DnsAnswerLearner(proxy, ForeignTo(name, underlayProbe), loggerFactory.CreateLogger<DnsAnswerLearner>());
            var current = ownership;
            var servers = redirectServers;
            dnsApplyTask = Task.Run(async () =>
            {
                await current.Authorization.Task.WaitAsync(token).ConfigureAwait(false);
                await ApplyDnsWhenTunnelUpAsync(name, servers, proxy, learner, appSettings.LocalDoh, current.ResolverStarted, token).ConfigureAwait(false);
            });
        }

        if (redirectServers.Count > 0 && duties.HoldsResolver)
        {
            StartResolver(staging, sessionCts.Token);
        }
        else if (!duties.HoldsResolver)
        {
            // The machine has one resolver and another tunnel holds it, so this one is reached by address alone.
            logger.LogInformation("{Name}: another tunnel receives DNS queries and forwards matching names to this tunnel", name);
        }

        if (stripV6 && redirectServers.Count > 0)
        {
            // Set a v4 resolver on the v4-only adapter.
            _ = Task.Run(() => ConfigureTunnelAdapterDnsAsync(name, redirectServers, sessionCts.Token));
        }

        // Exclude wstunnel's real server IP, not the loopback endpoint.
        var endpoint = underlayProbe;
        var excluded = endpoint is not null && routes.AddEndpointExclusion(name, endpoint);

        // Keep the LAN and any manual exclusions direct in both modes (RFC1918 floor + stored list). In split
        // mode the tunnelled geo routes are more specific, so longest-prefix-match keeps them on the tunnel.
        var lanExcluded = routes.AddLanExclusions(name, dualStack: !stripV6, bypassCidrs, otherVpns is null ? null : otherVpns.Leads);
        logger.LogDebug("{Name}: routes in place - the server {Endpoint} is kept outside the tunnel: {Excluded}, your own network too: {Lan} [{Elapsed} ms in]",
            name, endpoint?.ToString() ?? "none", excluded, lanExcluded, connectSw.ElapsedMilliseconds);

        // The servers of the other VPNs stay reachable past this tunnel, like its own.
        otherVpns?.Probe(routingProbe);
        otherVpns?.Square();

        // The rule takes the ranges the tunnel carries, so the address of the machine is open to them alone.
        var inboundOpened = InboundFirewall.Allow(name, inboundAddresses,
            [.. inboundRoutes.Concat(inboundReturn).Distinct(StringComparer.OrdinalIgnoreCase)], logger);

        // The signal of the server reaches the port the agent listens on, from the server alone.
        signalOpened = signal is not null && InboundFirewall.AllowSignal(name, signal, logger);

        var underlayAppPath = isXray ? XrayProcess.Executable : proxyTransport?.UnderlayExecutable;
        var dualStack = !stripV6;
        var blockInbound = inboundRoutes.Count == 0;
        var armToken = sessionCts.Token;
        firewallReady = Task.Run(() => ArmFirewallAsync(name, killSwitch, dualStack, underlayAppPath, bypassCidrs, peers,
            endpoint, routing, blockInbound, signal, otherVpns, guardSettled, armToken, xrayTransports));

        async Task<bool> PromoteAsync()
        {
            await changes.WaitAsync(armToken).ConfigureAwait(false);
            try
            {
                if (proxy is null || !firewall.Enabled || destinationKey is null)
                {
                    return false;
                }

                proxy.BindLocal();
                if (ServeProxy(proxy) is null || proxy.BoundV4 is null)
                {
                    return false;
                }

                serverPlan = carrierPlan;
                dnsChoice = serverPlan?.ApplyDns(effectiveProfile.Dns) ?? effectiveProfile.Dns;
                if (!UpdateResolverRoutes(true))
                {
                    return false;
                }

                proxy.UpdateTunnel(services.Resolvers, services.Network);
                _duties = TunnelDuties.Sole;
                applier.SetCarrier(true);
                otherVpns?.SetCarrier(true);
                var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                await ArmFirewallAsync(name, true, dualStack, underlayAppPath, bypassCidrs, _knownPeers,
                    endpoint, routing, blockInbound, services.Signal, otherVpns, settled, armToken).ConfigureAwait(false);
                var guarded = await settled.Task.ConfigureAwait(false);
                if (!guarded || !firewall.Enabled || armToken.IsCancellationRequested)
                {
                    return false;
                }

                if (reversible)
                {
                    roleLifetime = CancellationTokenSource.CreateLinkedTokenSource(armToken);
                }

                var roleToken = roleLifetime?.Token ?? armToken;
                redirectServers = [proxy.BoundV4.ToString()];
                StartResolver(true, roleToken);
                if (stripV6)
                {
                    var servers = redirectServers;
                    _ = Task.Run(() => ConfigureTunnelAdapterDnsAsync(name, servers, roleToken));
                }

                PrepareGateway(proxy);
                if (hotspot is { } gateway)
                {
                    gatewayLoop = Task.Run(() => gateway.RunAsync(roleToken));
                }

                return true;
            }
            finally
            {
                changes.Release();
            }
        }

        async Task<RuntimeSnapshotPipe.CarrierDemotion> DemoteAsync(CancellationToken ct)
        {
            var token = sessionCts.Token;
            await changes.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (_duties == TunnelDuties.None && roleLifetime is null)
                {
                    return RuntimeSnapshotPipe.CarrierDemotion.Done;
                }

                if (!ownership.Activation.Task.IsCompletedSuccessfully || DnsConfigurator.OwnsRedirect(name)
                    || roleLifetime is not { } role || proxy is null || destinationKey is null || routing is null
                    || TunnelInterface() is not { } index)
                {
                    return RuntimeSnapshotPipe.CarrierDemotion.Pending;
                }

                await role.CancelAsync().ConfigureAwait(false);
                try
                {
                    await dnsApplyTask.ConfigureAwait(false);
                }
                catch (OperationCanceledException ex) when (role.IsCancellationRequested)
                {
                    logger.LogDebug(ex, "{Name}: name service stopped after carrier transfer", name);
                }

                await gatewayLoop.ConfigureAwait(false);
                _resolverReady = false;
                Volatile.Write(ref hotspot, null);
                proxy.UnbindLocal();
                proxy.SetSubstituted(null);
                session.SetDnsListener(proxy.Listener);
                session.SetSystemNames(string.Empty);
                redirectServers = [];
                applied = false;

                foreach (var route in deferred)
                {
                    routes.RemoveTunnelCidr(route, index);
                }

                if (!RouteManager.CarrierRoutesRemoved(name))
                {
                    return RuntimeSnapshotPipe.CarrierDemotion.Pending;
                }

                if (!destinations.RemoveAllowedIps(name, destinationKey, deferred))
                {
                    return RuntimeSnapshotPipe.CarrierDemotion.Unsupported;
                }

                _duties = TunnelDuties.None;
                if (!UpdateResolverRoutes(standbyHandlesNames))
                {
                    return RuntimeSnapshotPipe.CarrierDemotion.Pending;
                }

                proxy.UpdateTunnel(services.Resolvers, services.Network);
                routing.Demote();
                applier.SetCarrier(false);
                otherVpns?.SetCarrier(false);
                var settled = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                await ArmFirewallAsync(name, false, dualStack, underlayAppPath, bypassCidrs, _knownPeers,
                    endpoint, routing, blockInbound, services.Signal, otherVpns, settled, token, xrayTransports).ConfigureAwait(false);
                if (!await settled.Task.ConfigureAwait(false))
                {
                    return RuntimeSnapshotPipe.CarrierDemotion.Pending;
                }

                planned = [.. session.ConfigRoutes.Except(deferred, StringComparer.Ordinal)];
                var mode = RoutingMode(geoSplit, activeList is not null);
                var list = activeList?.Name ?? string.Empty;
                session.SetPlan(mode, list, planned);
                var upgrade = new Lazy<Task<bool>>(PromoteAsync);
                Volatile.Write(ref promotion, upgrade);
                var waiting = new CarrierOwnership(activated: false);
                Volatile.Write(ref ownership, waiting);
                role.Dispose();
                roleLifetime = null;
                return RuntimeSnapshotPipe.CarrierDemotion.Done;
            }
            finally
            {
                changes.Release();
            }
        }

        // Re-flush after the adapter appears to drop bring-up-window poison.
        if (applied)
        {
            _ = Task.Run(() => FlushDnsWhenTunnelUpAsync(name, proxy, sessionCts.Token));
            // Lazy model: nothing is pre-resolved or restored at connect (no DB warm start). The in-memory
            // rule-backed cache is populated purely on demand per DNS query; a matched name resolves through
            // the tunnel resolver on first use and self-heals (re-resolve + evict) while actively used. This
            // also avoids the old "seed storm" that saturated the tunnel DNS path at connect.
            // (DnsProxy.SeedRoutesAsync is kept for easy revert but intentionally not invoked.)
        }

        // Flow tracker: routes matched apps' TCP+UDP remotes by ETW signaling (not DNS); not a using to avoid racing
        // Task.Run. It also feeds the routing cache, which needs no app matcher - that is how an address reached
        // without a DNS lookup earns its Direct route.
        if ((tracker is not null && (matcher is not null || allUdp)) || routing is not null)
        {
            var flowTracker = new NetworkFlowTracker(matcher, tracker, allUdp, !stripV6, endpoint, loggerFactory.CreateLogger<NetworkFlowTracker>(), routing is null ? null : routing.Note, _processImages,
                address => substituted.Contains(address) || routes.HeldByAnother(address, TunnelInterface()),
                Addresses([.. localResolver, .. lanResolvers]),
                WatchSession.Name(WatchSession.Flows, sharedSession, watchDevice),
                address => routes.HolderOf(address, TunnelInterface()) is { } holder ? peers.FirstOrDefault(peer => routes.FindTunnelIndex(peer) == holder) : null,
                _directAppMatcher, routing is null ? null : routing.NoteDirectApplication);
            flows = flowTracker;
            // A released destination must lose its dedupe record too, or the next packet to it is skipped and the
            // route never comes back.
            tracker?.SetForgetSink(flowTracker.Forget);
            _ = Task.Run(() => flowTracker.RunAsync(sessionCts.Token));
        }

        async Task WaitForXrayProbeAsync(CancellationToken token)
        {
            await WaitForTunnelAddressAsync(name, token).ConfigureAwait(false);
            if (!killSwitch && peers.Length > 0)
            {
                await guardSettled.Task.WaitAsync(token).ConfigureAwait(false);
            }
        }

        var carrier = default(IProxyTransportSession);
        var blockRefresh = Task.CompletedTask;
        var appMemoryTask = Task.CompletedTask;
        try
        {
            if (appMemory is not null)
            {
                appMemoryTask = Task.Run(() => appMemory.RunAsync(sessionCts.Token));
            }

            if (hotspot is { } gateway)
            {
                var token = sessionCts.Token;
                gatewayLoop = Task.Run(() => gateway.RunAsync(token));
            }

            if (standby)
            {
                var upgrade = new Lazy<Task<bool>>(PromoteAsync);
                Volatile.Write(ref promotion, upgrade);
                if (reversible)
                {
                    Volatile.Write(ref demotion, DemoteAsync);
                }
            }

            if ((isXray || endpoint?.AddressFamily == AddressFamily.InterNetworkV6) && !excluded)
            {
                throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "The endpoint has no route beside the tunnel.");
            }

            applicationBlocks.Install();
            blockRefresh = applicationBlocks.RunAsync(sessionCts.Token);
            if (selectedProxy is not null && proxyTransport is not null && wsServerIp is not null)
            {
                var start = new ProxyTransportStart(selectedProxy, wsServerIp, name, original, store, logger,
                    _protection.WebSocketAccessChanged);
                carrier = await StartCarrierAsync(proxyTransport, start, sessionCts.Token).ConfigureAwait(false);
                _protection.StartingCarrier = false;
            }
            if (carrier is not null)
            {
                config = WgConfigEditor.SetEndpoint(config, $"127.0.0.1:{carrier.LocalPort}");
                logger.LogInformation("{Name}: the transport carrier listens locally on port {Port}", name, carrier.LocalPort);
                if (carrier.Exit is { } exit)
                {
                    _ = WatchCarrierAsync(name, exit, sessionCts.Token);
                }
            }

            if (_xray is { } core)
            {
                routes.LeaveToSystem(expectedAddresses);
                var token = sessionCts.Token;
                await core.RunAsync(name, routes, adapterToken => WaitForAdapterAsync(name, adapterToken),
                    WaitForXrayProbeAsync, logger, token).ConfigureAwait(false);
                return;
            }

            config = WgConfigEditor.SetMtu(config, effectiveMtu);
            // Keep the peer handshake/NAT state warm so a lossy underlay doesn't let the session age out into a
            // forced re-dial; only injected when the imported config didn't already specify its own keepalive.
            config = WgConfigEditor.EnsurePersistentKeepalive(config, DefaultKeepaliveSeconds);
            logger.LogInformation("{Name}: packet size set to {Mtu} and a keepalive every {Keepalive}s, so a quiet link is not dropped by the provider", name, effectiveMtu, DefaultKeepaliveSeconds);

            // Leaves out the fields the engine has no parser for.
            config = WgConfigEditor.RemoveInterfaceFields(config, WireGuardEngine.UnknownFields, out var unknown);
            if (unknown.Count > 0)
            {
                logger.LogWarning("{Name}: the tunnel engine of this build does not know {Fields}, so they were left out of the config it is given; a server that requires them will not answer", name, string.Join(", ", unknown));
            }

            logger.LogInformation("{Name}: everything is prepared in {Elapsed} ms, starting the tunnel", name, connectSw.ElapsedMilliseconds);
            var adapterAddresses = TunnelAddressCheck.Expected(WgConfigEditor.GetAddresses(config));
            routes.LeaveToSystem(adapterAddresses);
            var addressToken = sessionCts.Token;
            _ = TunnelAddressCheck.RunAsync(name, adapterAddresses, uapi.ReadStartupPeerAsync, logger, addressToken);

            try
            {
                sessionCts.Token.ThrowIfCancellationRequested();
                WireGuardEngine.RunTunnelService(config, TunnelDevice.NameOf(name));
                await ReportEngineExitAsync(name).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not (ConnectFailureException or OperationCanceledException))
            {
                throw new ConnectFailureException(ConnectFailureReason.AdapterStartFailed, ex.Message, ex);
            }
        }
        finally
        {
            logger.LogInformation("{Name}: the session ended after {Elapsed} ms; removing its routes, firewall rules and DNS changes", name, connectSw.ElapsedMilliseconds);
            uapi.Close(name);
            var cleanup = new SessionCleanup(logger, name);
            await cleanup.RunAsync("the state of the session", async () =>
            {
                proxy?.MarkEnding();
                // Cancel before disabling: arming re-checks the token after Enable, so a late arm undoes itself.
                sessionCts.Cancel();
                await changes.WaitAsync().ConfigureAwait(false);
                changes.Release();
                session.Clear();
                _appGateway?.Dispose();
                _appGateway = null;
                _appMatcher = null;
                _directAppMatcher = null;
                _applicationBlocks = null;
                _processImages = null;
            }).ConfigureAwait(false);
            if (hotspot is not null)
            {
                await cleanup.RunAsync("the gateway", () => gatewayLoop).ConfigureAwait(false);
            }

            roleLifetime?.Dispose();

            if (appMemory is not null)
            {
                routing!.AppDestination -= appMemory.Note;
                await cleanup.RunAsync("the saved application addresses", () => appMemoryTask).ConfigureAwait(false);
            }

            if (tracker is not null)
            {
                await cleanup.RunAsync("the saved domain addresses", tracker.PendingWrites).ConfigureAwait(false);
            }

            if (routing is not null)
            {
                // Written out before the entries go, so the next session starts from the destinations this one used.
                await cleanup.RunAsync("the saved destinations of the routing list", () => routing.PersistAsync(CancellationToken.None));
            }

            cleanup.Run("the routes of the routing list", () =>
            {
                // Before the engine closes, so the host routes go away with their permits still known.
                routing?.RemoveAll();
                // The queued withdrawals go with the device, which closed with the service.
                uapi.DropWithdrawals();
            });
            await cleanup.RunAsync("the application block refresh", () => blockRefresh).ConfigureAwait(false);
            cleanup.Run("the firewall protection", firewall.Disable);

            if (carrier is not null)
            {
                await cleanup.RunAsync("the transport carrier", () => carrier.DisposeAsync().AsTask()).ConfigureAwait(false);
            }

            if (applied)
            {
                await cleanup.RunAsync("the DNS changes", async () =>
                {
                    // Let a deferred apply that is mid-flight finish (or observe the cancel) before reverting, so it
                    // cannot re-point DNS after the restore. Restore is a no-op when the handshake never landed.
                    try
                    {
                        await dnsApplyTask;
                    }
                    catch (OperationCanceledException)
                    {
                    }

                    dns.Restore(name);
                    // Flush so cached tunnel-routed IPs don't outlive the tunnel.
                    dns.FlushCache();
                });
            }

            if (excluded)
            {
                cleanup.Run("the route to the server", () => routes.RemoveEndpointExclusion(name, endpoint!));
            }

            if (otherVpns is not null)
            {
                cleanup.Run("the routes to the servers of other VPNs", otherVpns.Release);
            }

            if (lanExcluded)
            {
                cleanup.Run("the routes kept out of the tunnel", () => routes.RemoveLanExclusions(name));
            }

            if (inboundOpened)
            {
                cleanup.Run("the inbound firewall rule", () => InboundFirewall.Remove(name, logger));
            }

            if (signalOpened)
            {
                cleanup.Run("the firewall rule of the disconnect signal", () => InboundFirewall.RemoveSignal(name, logger));
            }

            cleanup.Done();
        }
    }

    internal static RuntimeSnapshotPipe.VpnPeer DescribePeer(string node, string original, string config) =>
        new(node, WgConfigEditor.GetEndpoint(original), WgConfigEditor.GetPeerPublicKey(original),
            WgConfigEditor.GetAddresses(config), WgConfigEditor.GetDns(config), WgConfigEditor.GetRekeyAfterSeconds(original), false);

    internal static async ValueTask<Stream> ConnectNodeAsync(DnsEndPoint point, string? dial, CancellationToken ct)
    {
        var address = TunnelEndpoint.Read(dial, point.Host.Trim('[', ']'))
            ?? throw new IOException("The selected VPN endpoint has changed.");
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
        var stream = default(NetworkStream);
        try
        {
            await socket.ConnectAsync(new IPEndPoint(address, point.Port), ct).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            return stream;
        }
        finally
        {
            if (stream is null)
            {
                socket.Dispose();
            }
        }
    }

    private async Task<ResolvedTransportProxy?> ResolveProxyAsync(string name)
    {
        try
        {
            var catalog = TransportProxyCatalog.For(store);
            var payload = await store.GetSettingAsync(TunnelPaths.ProxyAttemptKey(name)).ConfigureAwait(false);
            if (!string.IsNullOrEmpty(payload) && System.Text.Json.JsonSerializer.Deserialize<ProxyReference>(payload) is { } reference)
            {
                return await catalog.ResolveCandidateAsync(name, reference).ConfigureAwait(false);
            }

            return await catalog.ResolveAsync(name).ConfigureAwait(false);
        }
        catch (TransportProxyFault ex)
        {
            throw new ConnectFailureException(ProxyFailureReason(ex.Code), ex.Message, ex);
        }
    }

    internal async Task<IProxyTransportSession> StartCarrierAsync(
        IWindowsProxyTransport transport,
        ProxyTransportStart start,
        CancellationToken ct)
    {
        if (!WsCarrier.LoopbackCarries())
        {
            throw new ConnectFailureException(ConnectFailureReason.LoopbackBlocked, "The local UDP carrier is blocked.");
        }

        try
        {
            _protection.Carrier = transport.Component;
            if (transport.Component == ProtectedComponent.WebSocket)
            {
                _protection.StartingCarrier = true;
            }

            await TransportProxyProbes.EnsureTargetAsync(start.Proxy, start.Address, ct).ConfigureAwait(false);
            _protection.StartingCarrier = true;
            return await transport.StartAsync(start, ct).ConfigureAwait(false);
        }
        catch (TransportProxyFault ex)
        {
            throw new ConnectFailureException(ProxyFailureReason(ex.Code), ex.Message, ex);
        }
        catch (Exception ex) when (ex is System.ComponentModel.Win32Exception or IOException)
        {
            throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "The transport proxy carrier did not start.", ex);
        }
    }

    internal static ConnectFailureReason ProxyFailureReason(string code) => TransportProxyProbes.FailureReason(code);

    private async Task WatchCarrierAsync(
        string name,
        Task<ProxyTransportExit> exit,
        CancellationToken ct)
    {
        try
        {
            var failure = await exit.WaitAsync(ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            var messageKey = TunnelPaths.ConnectMessageKey(name);
            var reasonKey = TunnelPaths.ConnectReasonKey(name);
            var reason = ProxyFailureReason(failure.Fault);
            var message = failure.Code is { } code ? $"The transport proxy carrier stopped with exit code {code}."
                : "The transport proxy session stopped.";
            await store.SetSettingAsync(messageKey, message, ct).ConfigureAwait(false);
            var reasonText = reason.ToString();
            await store.SetSettingAsync(reasonKey, reasonText, ct).ConfigureAwait(false);
            var manager = new ServiceManager();
            for (var attempt = 0; attempt < 10 && manager.QueryState(name) is not ("STOPPED" or "ABSENT"); attempt++)
            {
                ct.ThrowIfCancellationRequested();
                manager.StopQuiet(name);
                await Task.Delay(500, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name}: the stopped transport proxy could not end its tunnel", name);
        }
    }

    // Names the error the engine ended the service with and leaves it for the agent.
    private async Task ReportEngineExitAsync(string name)
    {
        var (win32, specific) = ServiceExit.Read(TunnelPaths.ServiceName(name));
        var fault = ServiceExit.Describe(win32, specific);
        if (fault.Length == 0)
        {
            return;
        }

        logger.LogError("{Name}: the tunnel engine stopped by itself with {Fault}; the tunnel is down until the next attempt", name, fault);
        try
        {
            await store.SetSettingAsync(TunnelPaths.ConnectMessageKey(name), fault).ConfigureAwait(false);
            await store.SetSettingAsync(TunnelPaths.ConnectReasonKey(name), nameof(ConnectFailureReason.EngineStopped)).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name}: the error of the engine could not be saved, so the next attempt may be reported as an unreachable server", name);
        }
    }

    private DnsProxy? StartProxy(
        IReadOnlyList<GeoDomain> domains,
        IReadOnlyList<GeoDomain> blockDomains,
        bool stripV6,
        bool localIsLan,
        IReadOnlyList<string> tunnelUpstream,
        IReadOnlyList<string> localUpstream,
        IReadOnlyList<string> lanUpstream,
        IReadOnlyList<string> localDomains,
        IReadOnlyList<GeoDomain> directDomains,
        DomainTracker? tracker,
        AppDnsTracker? appDns,
        AppDnsTracker? passDns,
        RoutingCache? routing,
        bool listen,
        Func<uint?> tunnelInterface,
        string dnsTransport,
        int routeTtlSeconds,
        bool networkAnswers,
        ServerRoutePlan? serverPlan)
    {
        var fallback = IPAddress.Parse("1.1.1.1");
        var tunnelIp = ParseFirst(tunnelUpstream, fallback);
        var tunnelSecondary = tunnelUpstream.Count > 1 && IPAddress.TryParse(tunnelUpstream[1], out var ts) ? ts : null;
        var localIp = ParseFirst(localUpstream, tunnelIp);
        var (lanIp, lanPool) = LanResolvers(lanUpstream);
        var logger = loggerFactory.CreateLogger<DnsProxy>();
        var proxy = new DnsProxy(domains, blockDomains, tunnelIp, localIp, lanIp, lanPool, localIsLan, localDomains, directDomains, tracker, logger, stripV6, tunnelSecondary, appDns, routing, listen, tunnelInterface, dnsTransport, passDns, networkAnswers,
            tunnelResolver: _xray?.DnsResolver, directDns: _xray?.DirectDns, fakeDnsRange: _xray?.FakeDnsRange,
            directResolver: _xray?.DirectDnsResolver, serverPools: serverPlan?.Pools);
        proxy.SetRouteTtl(routeTtlSeconds);
        if (!listen)
        {
            // It answers the holder of the machine's lookups over the pipe, so it serves no socket of its own.
            return proxy;
        }

        return ServeProxy(proxy);
    }

    private DnsProxy? ServeProxy(DnsProxy proxy)
    {
        session.SetDnsListener(proxy.Listener);
        if (proxy.BoundV4 is null)
        {
            return null;
        }

        var thread = new Thread(proxy.Serve)
        {
            IsBackground = true,
        };
        thread.Start();
        return proxy;
    }

    /// <summary>
    /// The own network's IPv4 resolvers outside the ranges kept off the tunnel and apart from the tunnel's own, as
    /// host routes.
    /// </summary>
    internal static List<string> OffLinkResolvers(IReadOnlyList<string> resolvers, IReadOnlyCollection<string> tunnelResolvers, IReadOnlyList<string> keptOff)
    {
        var hosts = new List<string>();
        foreach (var server in resolvers)
        {
            if (!IPAddress.TryParse(server, out var ip)
                || ip.AddressFamily != AddressFamily.InterNetwork
                || IPAddress.IsLoopback(ip)
                || tunnelResolvers.Contains(ip.ToString())
                || RouteManager.IsWithinSubnets(ip, keptOff))
            {
                continue;
            }

            var host = $"{ip}/32";
            if (!hosts.Contains(host))
            {
                hosts.Add(host);
            }
        }

        return hosts;
    }

    // The addresses among the given servers.
    private static IEnumerable<IPAddress> Addresses(IEnumerable<string> servers)
    {
        foreach (var server in servers)
        {
            if (IPAddress.TryParse(server, out var address))
            {
                yield return address;
            }
        }
    }

    // The first of the own network's resolvers and the IPv4 ones the proxy races.
    private static (IPAddress? First, List<IPAddress> Pool) LanResolvers(IReadOnlyList<string> servers)
    {
        var first = servers.Count > 0 && IPAddress.TryParse(servers[0], out var parsed) ? parsed : null;
        var pool = servers
            .Select(s => IPAddress.TryParse(s, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork ? ip : null)
            .Where(ip => ip is not null)
            .Select(ip => ip!)
            .ToList();
        return (first, pool);
    }

    private static IPAddress ParseFirst(IReadOnlyList<string> servers, IPAddress fallback)
    {
        return servers.Count > 0 && IPAddress.TryParse(servers[0], out var ip) ? ip : fallback;
    }

    private static IReadOnlyList<string> ParseDnsServers(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return [];
        }

        return [.. value
            .Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Where(s => IPAddress.TryParse(s, out _))];
    }

    private static (IReadOnlyList<string> Cidrs, IReadOnlyList<string> Domains) ParseExclusions(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return ([], []);
        }

        var cidrs = new List<string>();
        var domains = new List<string>();
        foreach (var token in value.Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slash = token.IndexOf('/');
            var host = slash >= 0 ? token[..slash] : token;
            if (IPAddress.TryParse(host, out var ip))
            {
                var maxPrefix = ip.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
                if (slash < 0)
                {
                    cidrs.Add($"{host}/{maxPrefix}"); // bare IP -> host route
                }
                else if (int.TryParse(token[(slash + 1)..], out var prefix) && prefix >= 0 && prefix <= maxPrefix)
                {
                    cidrs.Add($"{host}/{prefix}");
                }

                // Malformed prefix is dropped.
            }
            else
            {
                domains.Add(token);
            }
        }

        return (cidrs, domains);
    }

    // The lookup runs before the process reports itself running, so it is held inside the service manager's
    // patience: a set coming up points the machine's names at a tunnel that has not answered yet, and there an
    // unbounded lookup costs the whole start window.
    private static readonly TimeSpan _resolveBudget = TimeSpan.FromSeconds(6);

    private async Task<IPAddress?> PinEndpointAsync(string name, string host, string? dial)
    {
        var deadline = DateTimeOffset.UtcNow + _resolveBudget;
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var live = await DialAddressAsync(host, dial).ConfigureAwait(false);
            if (live is not null)
            {
                return live;
            }

            if (DateTimeOffset.UtcNow >= deadline)
            {
                break;
            }

            await Task.Delay(400).ConfigureAwait(false);
        }

        var stored = await store.GetSettingAsync(TunnelPaths.EndpointIpKey(name)).ConfigureAwait(false);
        var cached = TunnelEndpoint.Read(stored, host) ?? (IPAddress.TryParse(stored, out var legacy) ? legacy : null);
        if (cached is not null)
        {
            logger.LogInformation("the server name {Host} did not resolve now, so the address {Ip} that worked last time is used", host, cached);
        }

        return cached;
    }

    private async Task<IPAddress?> DialAddressAsync(string host, string? dial) =>
        TunnelEndpoint.Read(dial, host)
        ?? TunnelEndpoint.Ordered(await TunnelEndpoint.ResolveAsync(host, CancellationToken.None).ConfigureAwait(false)).FirstOrDefault(routes.ReachesBeside);

    internal static IReadOnlyList<string> StartupAllowedIps(
        bool split,
        IReadOnlyList<string> declared,
        IReadOnlyList<string> startup,
        IReadOnlyList<string> services,
        bool stripV6,
        bool carriesDefault)
    {
        var allowed = AllowedIpsResolver.Build(split, declared, startup);
        if (!split)
        {
            var extra = carriesDefault ? services : startup;
            allowed = [.. allowed.Union(extra, StringComparer.Ordinal)];
        }

        if (stripV6)
        {
            allowed = [.. allowed.Where(route => !route.Contains(':'))];
        }

        return SplitDefaultRoutes(allowed, carriesDefault);
    }

    internal static IReadOnlyList<string> AssignedRanges(
        IReadOnlyList<string> ranges,
        bool carriesDefault)
    {
        if (carriesDefault)
        {
            return ranges;
        }

        return [.. ranges.Where(range => range.Trim() is not (
            "0.0.0.0/0" or "::/0" or "0.0.0.0/1" or "128.0.0.0/1" or "::/1" or "8000::/1"))];
    }

    /// <summary>
    /// Splits the carrier's default routes and excludes them from standby tunnels.
    /// </summary>
    internal static IReadOnlyList<string> SplitDefaultRoutes(
        IReadOnlyList<string> allowedIps,
        bool carriesDefault)
    {
        var assigned = AssignedRanges(allowedIps, carriesDefault);
        var result = new List<string>();
        foreach (var cidr in assigned)
        {
            switch (cidr.Trim())
            {
                case "0.0.0.0/0":
                    result.Add("0.0.0.0/1");
                    result.Add("128.0.0.0/1");
                    break;
                case "::/0":
                    result.Add("::/1");
                    result.Add("8000::/1");
                    break;
                default:
                    result.Add(cidr);
                    break;
            }
        }

        return [.. result.Distinct(StringComparer.Ordinal)];
    }

    /// <summary>
    /// The networks the tunnel's own interface addresses sit in: what it carries when nothing else is routed
    /// through it.
    /// </summary>
    internal static IReadOnlyList<string> OwnNetworks(IReadOnlyList<string> addresses)
    {
        var networks = new List<string>();
        foreach (var address in addresses)
        {
            var slash = address.IndexOf('/');
            if (!IPAddress.TryParse(slash < 0 ? address : address[..slash], out var ip))
            {
                continue;
            }

            var bits = ip.AddressFamily == AddressFamily.InterNetwork ? 32 : 128;
            var prefix = slash >= 0 && int.TryParse(address[(slash + 1)..], out var declared) && declared >= 0 && declared <= bits
                ? declared
                : bits;
            var octets = ip.GetAddressBytes();
            for (var index = 0; index < octets.Length; index++)
            {
                var kept = Math.Clamp(prefix - (index * 8), 0, 8);
                octets[index] &= (byte)(kept == 0 ? 0 : 0xFF << (8 - kept));
            }

            var network = $"{new IPAddress(octets)}/{prefix}";
            if (!networks.Contains(network))
            {
                networks.Add(network);
            }
        }

        return networks;
    }

    private async Task ConfigureTunnelAdapterDnsAsync(
        string name,
        IReadOnlyList<string> servers,
        CancellationToken ct)
    {
        try
        {
            if (await WaitForAdapterAsync(name, ct).ConfigureAwait(false) is { } index)
            {
                ct.ThrowIfCancellationRequested();
                dns.SetAdapter(index, servers);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task FlushDnsWhenTunnelUpAsync(string name, DnsProxy? proxy, CancellationToken ct)
    {
        try
        {
            if (await WaitForAdapterAsync(name, ct).ConfigureAwait(false) is null)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();
            proxy?.ClearCache();
            dns.FlushCache();
            await Task.Delay(2000, ct).ConfigureAwait(false);
            proxy?.ClearCache();
            dns.FlushCache();
        }
        catch (OperationCanceledException)
        {
        }
    }

    // How long the proxy has to answer its own health query, and how often the answer is asked for again.
    private volatile bool _resolverReady;
    private const int DnsProbeTimeoutMs = 2000;
    private static readonly TimeSpan AddressSettleLimit = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan DnsProbeRetryDelay = TimeSpan.FromSeconds(15);
    // How often the proxy the adapters point at is asked, and how many silent answers in a row give them back.
    private static readonly TimeSpan DnsWatchInterval = TimeSpan.FromSeconds(10);
    private const int DnsWatchStrikes = 2;

    // Applies the host DNS redirect once the peer first answers, then flushes so pre-redirect answers are
    // re-queried through the proxy. Before the handshake the OS keeps its own resolvers, so a dial that never
    // completes cannot strand the machine's DNS; the teardown reverts whatever this applied.
    private async Task ApplyDnsWhenTunnelUpAsync(
        string name,
        IReadOnlyList<string> redirectServers,
        DnsProxy? proxy,
        DnsAnswerLearner? learner,
        string localDoh,
        TaskCompletionSource started,
        CancellationToken ct)
    {
        void PublishResolver(bool ready)
        {
            _resolverReady = ready;
            if (ready)
            {
                started.TrySetResult();
            }
        }

        // Reads the answers the system gets past the proxy while the adapters keep their own resolvers.
        var learning = default(CancellationTokenSource);
        var proxyAddress = proxy?.BoundV4;
        using var doh = new LocalDohGuard(name, localDoh, proxyAddress ?? IPAddress.Loopback, loggerFactory.CreateLogger<LocalDohGuard>());
        try
        {
            await WaitForHandshakeAsync(name, ct);
            await WaitForTunnelAddressAsync(name, ct).ConfigureAwait(false);

            if (proxyAddress is null)
            {
                while (!RedirectDns(name, redirectServers))
                {
                    await Task.Delay(DnsProbeRetryDelay, ct).ConfigureAwait(false);
                }

                PublishResolver(true);
                return;
            }

            // Ask the proxy before handing it every lookup on this machine: pointing the adapters at a resolver
            // that answers nothing leaves the machine with no DNS at all. Keep asking, so a proxy that starts
            // answering later still gets the redirect, and one that falls silent gives the adapters back.
            var redirected = false;
            var released = false;
            var misses = 0;
            var encrypted = false;
            if (proxy is not null && doh.Eager)
            {
                encrypted = await TakeNamesOverHttpsAsync(doh, proxy, name, redirectServers, redirected, ct).ConfigureAwait(false);
                redirected = encrypted;
                PublishResolver(redirected);
                if (encrypted)
                {
                    await Task.Delay(DnsWatchInterval, ct).ConfigureAwait(false);
                }
            }

            while (true)
            {
                if (redirected && !DnsConfigurator.OwnsRedirect(name))
                {
                    _resolverReady = false;
                    if (TunnelPaths.DnsStateFiles().Any())
                    {
                        await Task.Delay(DnsWatchInterval, ct).ConfigureAwait(false);
                        continue;
                    }

                    redirected = false;
                }

                // Once the system asks over HTTPS, a plain query of our own proves nothing about its path.
                var answered = encrypted
                    ? await DnsHealthProbe.SystemAnswersAsync(ct).ConfigureAwait(false)
                    : await DnsHealthProbe.ServiceAnswersAsync(proxyAddress, DnsProbeTimeoutMs, ct).ConfigureAwait(false);
                if (answered)
                {
                    misses = 0;
                    if (!redirected)
                    {
                        learning?.Cancel();
                        learning?.Dispose();
                        learning = null;
                        redirected = RedirectDns(name, redirectServers);
                        PublishResolver(redirected);
                        if (redirected && released)
                        {
                            logger.LogInformation("{Name}: the name proxy on {Address} answers again, so name lookups go through it once more and rules by domain apply", name, proxyAddress);
                        }
                    }
                }
                else
                {
                    misses++;
                    // Plain 53 may have been taken before this tunnel even came up, so the takeover is tried
                    // whether or not the adapters ever pointed here.
                    if (misses >= DnsWatchStrikes && proxy is not null && !encrypted
                        && await TakeNamesOverHttpsAsync(doh, proxy, name, redirectServers, redirected, ct).ConfigureAwait(false))
                    {
                        encrypted = true;
                        redirected = true;
                        PublishResolver(true);
                        released = false;
                        misses = 0;
                    }
                    else if (redirected && misses >= DnsWatchStrikes)
                    {
                        _resolverReady = false;
                        using (logger.Step("restore DNS + flush cache"))
                        {
                            dns.Restore(name);
                            dns.FlushCache();
                        }

                        redirected = false;
                        released = true;
                        learning ??= StartLearning(name, learner, ct);
                        if (await DnsHealthProbe.AnswersAsync(proxyAddress, DnsProbeTimeoutMs, ct).ConfigureAwait(false))
                        {
                            logger.LogWarning("{Name}: the system's lookups to the name proxy on {Address} stopped getting answers while a local UDP query still succeeds; the adapters got their own resolvers back, and until the lookups get through again rules by domain follow the answers Windows reports", name, proxyAddress);
                        }
                        else
                        {
                            logger.LogWarning("{Name}: the system's lookups to the name proxy on {Address} stopped getting answers, so the adapters got their own resolvers back; until it answers again rules by domain follow the answers Windows reports", name, proxyAddress);
                        }
                    }
                    else if (!redirected && !released && misses == 1)
                    {
                        learning ??= StartLearning(name, learner, ct);
                        if (await DnsHealthProbe.AnswersAsync(proxyAddress, DnsProbeTimeoutMs, ct).ConfigureAwait(false))
                        {
                            logger.LogWarning("{Name}: the system's lookups to the name proxy on {Address} get no answer while a local UDP query still succeeds; the adapters keep their own resolvers and rules by domain follow the answers Windows reports", name, proxyAddress);
                        }
                        else
                        {
                            logger.LogWarning("{Name}: the name proxy on {Address} does not answer the system's lookups, so the adapters keep their own resolvers; rules by domain follow the answers Windows reports", name, proxyAddress);
                        }
                    }
                    else
                    {
                        logger.LogDebug("{Name}: the name proxy on {Address} still answers nothing (attempt {Attempt})", name, proxyAddress, misses);
                    }
                }

                await Task.Delay(redirected ? DnsWatchInterval : DnsProbeRetryDelay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            learning?.Cancel();
            learning?.Dispose();
        }
    }

    // Puts the name proxy on HTTPS, points the adapters at it and keeps that only if the system's lookups
    // come back answered.
    private async Task<bool> TakeNamesOverHttpsAsync(LocalDohGuard doh, DnsProxy proxy, string name, IReadOnlyList<string> redirectServers, bool redirected, CancellationToken ct)
    {
        if (!doh.Serve(proxy.AnswerAsync))
        {
            return false;
        }

        if (redirected)
        {
            dns.FlushCache();
        }
        else if (!RedirectDns(name, redirectServers))
        {
            return false;
        }

        if (await doh.ConfirmAsync(DnsHealthProbe.SystemAnswersAsync, ct).ConfigureAwait(false))
        {
            session.SetSystemNames(doh.State);
            return true;
        }

        if (!redirected)
        {
            using (logger.Step("restore DNS + flush cache"))
            {
                dns.Restore(name);
                dns.FlushCache();
            }
        }

        return false;
    }

    // Starts reading the answers the system gets past the name proxy; null without a learner.
    private CancellationTokenSource? StartLearning(string name, DnsAnswerLearner? learner, CancellationToken ct)
    {
        if (learner is null)
        {
            return null;
        }

        var learning = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _ = Task.Run(() => learner.RunAsync(learning.Token), CancellationToken.None);
        logger.LogDebug("{Name}: reading the answers Windows reports for name lookups while they go past the name proxy", name);
        return learning;
    }

    // Whether the system reaches an address through an adapter other than the carrier's and this tunnel's.
    private Func<IPAddress, bool> ForeignTo(string name, IPAddress? carrier)
    {
        return address =>
        {
            var hop = RouteManager.UnderlayHop(address).InterfaceIndex;
            var carrierHop = carrier is null ? hop : RouteManager.UnderlayHop(carrier).InterfaceIndex;
            return hop != 0 && hop != carrierHop && hop != routes.FindTunnelIndex(name);
        };
    }

    // Points the adapters at the proxy and clears the answers cached before.
    private bool RedirectDns(
        string name,
        IReadOnlyList<string> redirectServers)
    {
        using (logger.Step("apply DNS + flush cache"))
        {
            if (!dns.Apply(name, redirectServers))
            {
                return false;
            }

            dns.FlushCache();
        }

        var servers = string.Join(",", redirectServers);
        logger.LogDebug("{Name}: the server answered, so name lookups now go to {Servers} and the cached ones were cleared", name, servers);
        return true;
    }

    // How long the adapters settle after a change before their resolvers are read, and when they are read once more.
    private static readonly TimeSpan[] LanRereadDelays = [TimeSpan.FromSeconds(2), TimeSpan.FromSeconds(15)];

    internal static void RefreshAppNetworks(
        ITunnelRoutes adapters,
        RoutingCache routing,
        DomainTracker? tracker)
    {
        var subnets = adapters.LocalSubnets();
        routing.Stand(subnets);
        tracker?.ReleaseLocalAppIps();
    }

    private static async Task FollowLanAsync(Action readLan, CancellationToken ct)
    {
        var changed = new SemaphoreSlim(0, 1);
        void OnChanged(object? sender, EventArgs e)
        {
            try
            {
                changed.Release();
            }
            catch (SemaphoreFullException)
            {
            }
        }

        NetworkChange.NetworkAddressChanged += OnChanged;
        try
        {
            while (true)
            {
                await changed.WaitAsync(ct).ConfigureAwait(false);
                var step = 0;
                while (step < LanRereadDelays.Length)
                {
                    await Task.Delay(LanRereadDelays[step], ct).ConfigureAwait(false);
                    if (changed.Wait(0))
                    {
                        step = 0;
                        continue;
                    }

                    readLan();
                    step++;
                }
            }
        }
        catch (OperationCanceledException)
        {
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnChanged;
        }
    }

    private void ReadLan(
        string name,
        DnsProxy? proxy,
        Func<IReadOnlyList<string>, IReadOnlyList<string>> locals,
        bool localFollows,
        bool bySuffix,
        RoutingCache routing,
        DomainTracker? tracker)
    {
        try
        {
            RefreshAppNetworks(routes, routing, tracker);
            if (proxy is null)
            {
                return;
            }

            var resolvers = dns.CaptureUpstream();
            var suffixes = dns.CaptureLocalDnsSuffixes();
            var (first, pool) = LanResolvers(resolvers);
            var pooled = bySuffix && proxy.UpdateSuffixPools(SuffixPools(dns.CaptureSuffixResolvers()));
            if (!proxy.UpdateLan(first, pool, localFollows, locals(suffixes)) && !pooled)
            {
                return;
            }

            dns.FlushCache();
            logger.LogInformation("{Name}: the adapters changed, so your own network's names now go to {Resolvers} and its suffixes are {Suffixes}; the tunnel was not reconnected",
                name, resolvers.Count > 0 ? string.Join(",", resolvers) : "(none)", suffixes.Count > 0 ? string.Join(", ", suffixes) : "(none)");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name}: local routes and DNS settings could not be refreshed after the adapters changed", name);
        }
    }

    // The resolvers of the adapter each suffix belongs to, as the proxy takes them.
    private static IReadOnlyList<(string Suffix, IReadOnlyList<IPAddress> Pool)> SuffixPools(IReadOnlyList<(string Suffix, IReadOnlyList<string> Servers)> captured)
    {
        var pools = new List<(string Suffix, IReadOnlyList<IPAddress> Pool)>();
        foreach (var (suffix, servers) in captured)
        {
            var pool = new List<IPAddress>();
            foreach (var server in servers)
            {
                if (IPAddress.TryParse(server, out var address) && address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)
                {
                    pool.Add(address);
                }
            }

            if (pool.Count > 0)
            {
                pools.Add((suffix, pool));
            }
        }

        return pools;
    }

    // What this tunnel is on the hook for, and the names the ones standing alongside carry.
    private sealed class CarrierOwnership
    {
        public readonly TaskCompletionSource Authorization = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource Activation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public readonly TaskCompletionSource ResolverStarted = new(TaskCreationOptions.RunContinuationsAsynchronously);
        public volatile bool Protect;

        /// <summary>
        /// ctor
        /// </summary>
        public CarrierOwnership(bool activated)
        {
            if (activated)
            {
                Authorization.TrySetResult();
                Activation.TrySetResult();
            }
        }
    }

    private TunnelDuties _duties = TunnelDuties.Sole;
    private readonly SemaphoreSlim _peerUpdates = new(1, 1);
    // Столько раз спрашиваем движок, прежде чем оставить приложения с тем, что объявили правила.
    private const int CarryEverythingTries = 15;
    private const int CarryEverythingWaitMs = 2000;

    private FleetLentNames? _lent;
    private AppGateway? _appGateway;
    // The matcher the running session routes applications by, so an edited rule reaches it without a reconnect.
    private AppMatcher? _appMatcher;
    private AppMatcher? _directAppMatcher;
    private ApplicationBlockRefresh? _applicationBlocks;

    // The ranges that stay open on the tunnel adapter to the programs the list keeps direct: the ones the
    // connection itself holds there, and those with what the rules send through the tunnel.
    private IReadOnlyList<string> _throughRanges = [];
    private IReadOnlyList<string> _throughPinned = [];
    private IReadOnlyList<string> _throughTunnel = [];
    // The bring-up facts the standing ranges of an edited list are worked out from.
    private StandingBasis? _standingBasis;
    private StandingRanges _standing = StandingRanges.None;
    private ProcessImages? _processImages;

    private const int FirewallArmAttempts = 4;
    private static readonly TimeSpan FirewallArmRetryDelay = TimeSpan.FromSeconds(2);


    // Re-decides the routing cache's verdicts after a live list edit. Separate from the domain tracker: that one
    // only runs in split mode, while the cache owns the Direct and Block buckets in both. The current generation
    // is seeded first so the freshly built rule set is not dropped and reinstalled on the first tick.
    // Answers the agent: the cache snapshot it renders, or a rule change it just persisted.
    private async Task<string> ServeAsync(string op, RoutingCache routing, string tunnelName, CancellationToken ct)
    {
        if (op == RuntimeSnapshotPipe.OpLent)
        {
            return await AdoptLentAsync(tunnelName, ct).ConfigureAwait(false) ? "ok" : "-";
        }

        if (op == RuntimeSnapshotPipe.OpPeers)
        {
            var adopted = await AdoptPeersAsync(tunnelName, ct).ConfigureAwait(false);
            return adopted ? "ok" : "-";
        }

        if (op.StartsWith(RuntimeSnapshotPipe.OpCarry, StringComparison.Ordinal))
        {
            var asked = op.Split('\t');
            var wanted = asked.Length > 1 ? asked[1] : string.Empty;
            var carried = session.Proxy is { } lender && wanted.Length > 0
                ? await lender.CarryAsync(wanted)
                : [];
            return carried.Count > 0 ? string.Join(',', carried) : "-";
        }

        if (op == RuntimeSnapshotPipe.OpTtl)
        {
            await ApplyTtlAsync(routing, ct);
            return "ok";
        }

        if (op == RuntimeSnapshotPipe.OpCounts)
        {
            return System.Text.Json.JsonSerializer.Serialize(inspector.Counts());
        }

        if (op == RuntimeSnapshotPipe.OpSessions)
        {
            return inspector.Sessions().ToPayload();
        }

        if (op == RuntimeSnapshotPipe.OpProtection)
        {
            var signal = _protection.Current;
            if (!signal.Pending)
            {
                signal = signal with { Component = _protection.Carrier };
            }
            return System.Text.Json.JsonSerializer.Serialize(signal);
        }

        if (op == RuntimeSnapshotPipe.OpDnsListener)
        {
            return System.Text.Json.JsonSerializer.Serialize(session.DnsListener is { } listener
                ? listener with { Encrypted = session.SystemNames.Length > 0 } : null);
        }

        if (op == RuntimeSnapshotPipe.OpRecent)
        {
            var rows = recent.Snapshot();
            return rows.Count == 0 ? "-" : RecentLog.ToPayload(rows);
        }

        if (op.StartsWith(RuntimeSnapshotPipe.OpProbe, StringComparison.Ordinal))
        {
            var asked = op.Split('\t');
            var report = await ProbeRoute.RunAsync(
                routing,
                asked.Length > 1 ? asked[1] : string.Empty,
                asked.Length > 2 && asked[2].Length > 0 ? asked[2] : ProbePaths.Auto,
                asked.Length > 3 ? asked[3] : string.Empty,
                asked.Length > 4 && asked[4] == RuntimeSnapshotPipe.OwnUpload,
                ct);
            logger.LogInformation("probe: {Header}", report.Render().Split('\n')[0].Trim());
            return report.ToPayload();
        }

        return inspector.Sessions().ToPayload();
    }

    // Re-reads which tunnel standing alongside carries which names. Only the one holding this machine's
    // lookups answers: every name arrives there, and it is where they are handed over.
    // Squares the leak protection with the tunnels standing alongside: one that came up after it was armed is let
    // through, one that left is taken back out. Only the tunnel carrying the machine holds a block of its own.
    private async Task<bool> AdoptPeersAsync(string name, CancellationToken ct)
    {
        if (!_duties.CarriesDefault)
        {
            return true;
        }

        await _peerUpdates.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var alongside = new List<uint>();
            var active = new List<string>();
            var key = TunnelPaths.AdapterPeersKey(name);
            var adapters = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
            var peers = TunnelPaths.Peers(adapters);
            foreach (var peer in peers)
            {
                if (!string.Equals(peer, name, StringComparison.Ordinal) && routes.FindTunnelIndex(peer) is { } sibling)
                {
                    alongside.Add(sibling);
                    active.Add(peer);
                }
            }

            if (_resolverReady && session.Proxy is { } resolver && resolver.TakeIPv6Listener())
            {
                session.SetDnsListener(resolver.Listener);
            }

            var (added, removed) = firewall.PermitAlongside(alongside);
            var endpoints = await PeerTransports.ReadAsync(active, ReadTransportsAsync, ct).ConfigureAwait(false);
            firewall.PermitPeerTransports(endpoints);
            if (added > 0 || removed > 0)
            {
                logger.LogInformation("{Name}: the set changed, so {Added} tunnel(s) of it are now let through its leak protection and {Removed} no longer are", name, added, removed);
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name}: the leak protection could not be squared with the tunnels standing alongside, so what a rule sends to one of them stays blocked until the next connect", name);
            return false;
        }
        finally
        {
            _peerUpdates.Release();
        }

        Task<PeerTransports?> ReadTransportsAsync(string peer, CancellationToken token) =>
            RuntimeSnapshotPipe.ReadPeerTransportsAsync(peer, logger, token);
    }

    private async Task<bool> AdoptLentAsync(string name, CancellationToken ct)
    {
        if (session.Proxy is not { } proxy)
        {
            return false;
        }

        try
        {
            var lent = _lent;
            if (lent is not null)
            {
                await lent.ReloadAsync(ct).ConfigureAwait(false);
                proxy.RefreshLentNames();
            }
            else
            {
                var log = loggerFactory.CreateLogger<FleetLentNames>();
                lent = new FleetLentNames(store, name, log);
                await lent.ReloadAsync(ct).ConfigureAwait(false);
                proxy.SetLentNames(lent.Owner, lent.CarryAsync);
                _lent = lent;
            }

            if (_duties.HoldsResolver)
            {
                dns.FlushCache();
            }

            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name}: what the tunnels standing alongside carry could not be read, so a rule by name riding one of them does not apply until the next connect", name);
            return false;
        }
    }

    // Re-reads the stored lifetime and hands it to what already holds routes. The store is the one both processes
    // share, so the agent persists the value and this only adopts it.
    private async Task ApplyTtlAsync(RoutingCache routing, CancellationToken ct)
    {
        try
        {
            var current = await settings.LoadAsync(ct);
            routing.SetTtl(current.RouteTtlSeconds);
            session.Tracker?.SetTtl(current.RouteTtlSeconds);
            session.Proxy?.SetRouteTtl(current.RouteTtlSeconds);
            // The system asks again for what it holds under the previous lifetime.
            dns.FlushCache();
            logger.LogInformation("an address unused for {Ttl} s is now forgotten and decided again on the next contact", current.RouteTtlSeconds);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the new address lifetime could not be applied; the previous one stays in force until reconnect");
        }
    }

    // How many programs a list keeps direct are refused the tunnel adapter at most, and how many ranges stay open
    // to them.
    private const int OffTunnelImages = 256;
    private const int OpenRanges = 2048;

    // Refuses the tunnel adapter to the programs the list keeps direct, but for what a rule or the connection
    // itself sends through the tunnel.
    private void KeepOffTunnel(string tunnelName)
    {
        if (_directAppMatcher is not { } matcher)
        {
            return;
        }

        var through = _throughTunnel;
        var (programs, ranges) = firewall.KeepOffTunnel(matcher.Images(OffTunnelImages), [.. through.Take(OpenRanges)]);
        logger.LogInformation("{Tunnel}: {Programs} program(s) the list keeps direct are refused the tunnel adapter, so nothing of theirs rides the tunnel but what {Ranges} range(s) of the rules and of the connection itself send through it: an address one of them opens for the first time is refused until its route past the tunnel stands, a second or two", tunnelName, programs, ranges);
        if (through.Count > OpenRanges)
        {
            logger.LogWarning("{Tunnel}: the rules send {Count} range(s) through the tunnel and only the first {Kept} stay open to the programs the list keeps direct, so an address of the rest is refused to them", tunnelName, through.Count, OpenRanges);
        }
    }

    // Takes the ranges the edited rules send through the tunnel; true when what stays open to the programs the
    // list keeps direct has changed.
    private bool Opens(IReadOnlyList<string> tunneled)
    {
        _throughRanges = tunneled;
        IReadOnlyList<string> through = [.. tunneled, .. _throughPinned];
        if (through.SequenceEqual(_throughTunnel, StringComparer.Ordinal))
        {
            return false;
        }

        _throughTunnel = through;
        return true;
    }

    private static IReadOnlyList<string> ApplicationRules(RoutingList? list, RouteRole role)
    {
        return list?.Rules.Where(rule => rule.Kind == GeoRuleKind.App && rule.Role == role).Select(rule => rule.Value).ToList() ?? [];
    }

    private bool ApplyAppRules(RoutingCache routing, RoutingList? list, string tunnelName)
    {
        var proxyRules = ApplicationRules(list, RouteRole.Proxy);
        var directRules = ApplicationRules(list, RouteRole.Direct);
        var blockRules = ApplicationRules(list, RouteRole.Block);
        var tunnel = _appMatcher?.Reload(proxyRules) == true;
        var direct = _directAppMatcher?.Reload(directRules) == true;
        if (tunnel || direct)
        {
            session.Proxy?.RefreshApplications(tunnel, direct);
        }

        var block = _applicationBlocks?.Reload(blockRules) == true;
        if (!tunnel && !direct && !block)
        {
            return false;
        }

        routing.ReleaseApplicationClaims();
        dns.FlushCache();
        logger.LogInformation("{Tunnel}: application rules are in force without reconnecting", tunnelName);
        return true;
    }

    // The bring-up facts the standing ranges are worked out from: the mode, the configuration's own networks, the
    // infrastructure, what the cache holds outside it and the inbound access.
    private sealed record StandingBasis(bool Split, IReadOnlyList<string> OwnNetworks, IReadOnlySet<string> Infrastructure, IReadOnlyList<string> Pinned, IReadOnlyList<string> InboundRoutes, IReadOnlyList<string> InboundAddresses);

    private bool RefreshRoutes(
        string name,
        string peer,
        RoutingCache routing,
        StandingBasis basis,
        IReadOnlyList<string> fixedRoutes,
        TunnelServices previous,
        TunnelServices next)
    {
        var sameResolvers = basis.Split || previous.Routed.SequenceEqual(next.Routed);
        if (sameResolvers && previous.Routes.SequenceEqual(next.Routes))
        {
            return true;
        }

        var tracker = session.Tracker;
        var index = routes.FindTunnelIndex(name);
        if (index is null)
        {
            return false;
        }

        bool Retained(string route) => fixedRoutes.Contains(route)
            || basis.Infrastructure.Contains(route) || _standing.All.Contains(route)
            || tracker?.KeepsRoute(route) == true;

        var servicePins = next.Pins(basis.Split);
        var pinned = new List<string>(servicePins);
        pinned.AddRange(basis.InboundRoutes);
        var through = pinned.ToArray();
        pinned.AddRange(session.Bypassed);
        var protection = pinned.Concat(_standing.Return).ToList();
        var previousPins = routing.PinnedRoutes;
        var combined = protection.Union(previousPins).ToList();
        routing.Pin(combined);
        var destinations = EngineDestinations;
        destinations.FlushWithdrawals();

        void Withdraw(IReadOnlyList<string> retired)
        {
            if (!destinations.RemoveAllowedIps(name, peer, retired))
            {
                logger.LogWarning("{Name}: the engine could not withdraw {Count} obsolete service prefixes", name, retired.Count);
            }
        }

        var applied = TunnelServices.Apply(previous.Routes, next.Routes, Retained,
            added => destinations.AddAllowedIps(name, peer, added),
            route => routes.AddTunnelCidr(route, index.Value),
            route => routes.RemoveTunnelCidr(route, index.Value),
            Withdraw);
        if (!applied)
        {
            routing.Pin(previousPins);
            logger.LogWarning("{Name}: could not install the new service routes", name);
            return false;
        }

        tracker?.SetServices(next.Routes);
        _standingBasis = basis with { Pinned = pinned };
        _throughPinned = through;
        routing.Pin(protection);
        if (Opens(_throughRanges))
        {
            KeepOffTunnel(name);
        }

        var retired = previous.Routes.Where(route => !Retained(route));
        var updated = session.ConfigRoutes.Except(retired).Union(next.Routes).ToList();
        session.SetPlan(session.Mode, session.ListName, updated);
        logger.LogInformation("{Name}: applied the service routes without reconnecting", name);
        return true;
    }

    private void Restand(RoutingCache routing, string tunnelName, StandingRanges? standing)
    {
        if (_standingBasis is not { } basis || standing is null)
        {
            return;
        }

        routing.Pin([.. basis.Pinned, .. standing.Return]);
        if (basis.InboundRoutes.Count > 0 && !new HashSet<string>(_standing.Return, StringComparer.Ordinal).SetEquals(standing.Return))
        {
            InboundFirewall.Allow(tunnelName, basis.InboundAddresses, [.. basis.InboundRoutes.Concat(standing.Return).Distinct(StringComparer.OrdinalIgnoreCase)], logger);
        }

        _standing = standing;
    }

    // The ranges the tracker squares the adapter with: in split what the list keeps standing, in a full tunnel every carried range outside the infrastructure.
    private IReadOnlyList<string>? Squared(IReadOnlyList<string> carried, StandingRanges? standing)
    {
        if (_standingBasis is not { } basis || standing is null)
        {
            return null;
        }

        return basis.Split ? standing.All : [.. carried.Where(range => !basis.Infrastructure.Contains(range))];
    }

    // Applies the buckets by name to the destinations already in use. A rule by name reaches an address only
    // through a lookup, and an address that is already carrying traffic is never looked up again: its client holds
    // the answer. So the names each held address was resolved from are read here and their verdict is applied
    // straight to it, which is what makes an edit take effect on a running download.
    private void ApplyNameRules(RoutingCache routing, IReadOnlyList<RoutingCache.Held> held)
    {
        if (session.Proxy is not { } proxy || session.Tracker is not { } tracker)
        {
            return;
        }

        var applied = 0;
        foreach (var entry in held)
        {
            // An adopted address belongs to a tracked name, and the tracker applies the list to it itself.
            if (entry.Adopted)
            {
                continue;
            }

            var verdict = RouteVerdict.None;
            var tunneled = default(string);
            foreach (var domain in tracker.NamesOf(entry.Address.ToString()))
            {
                var byName = proxy.NameVerdict(domain);
                if (byName == RouteVerdict.Block)
                {
                    verdict = byName;
                    break;
                }

                if (byName == RouteVerdict.Direct)
                {
                    verdict = byName;
                }

                if (byName == RouteVerdict.Proxy)
                {
                    tunneled ??= domain;
                }
            }

            if (verdict is RouteVerdict.Direct or RouteVerdict.Block)
            {
                routing.Note(entry.Address, verdict);
                applied++;
                continue;
            }

            // Hands the tracker the address of a name the edit sends into the tunnel and resets what left without it.
            if (tunneled is not null && routing.Classify(entry.Address) != RouteVerdict.Proxy)
            {
                tracker.Add(tunneled, [entry.Address.ToString()], late: true);
                applied++;
            }
        }

        if (applied > 0)
        {
            logger.LogInformation("{Count} address(es) in use are decided by a rule by name and were moved onto the path it asks for, without waiting for their traffic to stop", applied);
        }
    }

    private async Task ArmFirewallAsync(
        string name,
        bool killSwitch,
        bool dualStack,
        string? underlayAppPath,
        IReadOnlyList<string> extraLanCidrs,
        IReadOnlyList<string> peers,
        IPAddress? endpoint,
        RoutingCache? routing,
        bool blockInbound,
        SignalPlace? signal,
        OtherVpnKeeper? otherVpns,
        TaskCompletionSource<bool> guardSettled,
        CancellationToken ct,
        IReadOnlyCollection<PeerTransport>? standbyTransports = null)
    {
        try
        {
            var index = await WaitForAdapterAsync(name, ct);
            if (index is null)
            {
                logger.LogWarning("{Name}: the tunnel adapter never appeared, so the leak protection could not be set up; if the tunnel does come up, traffic may leave past it", name);
                return;
            }

            var refresh = peers.Select(peer => RuntimeSnapshotPipe.RefreshPeerAdaptersAsync(peer, logger, ct));
            await Task.WhenAll(refresh).ConfigureAwait(false);

            if (killSwitch)
            {
                // The kill-switch protects an established tunnel, not the dial: a server that never answers
                // would otherwise firewall the machine off for the whole attempt (#208).
                logger.LogDebug("{Name}: the leak protection waits for the server's first answer, so a server that never replies cannot cut this machine off the network", name);
                await WaitForHandshakeAsync(name, ct).ConfigureAwait(false);
            }

            var alongside = new List<uint>();
            foreach (var peer in peers)
            {
                if (routes.FindTunnelIndex(peer) is { } sibling)
                {
                    alongside.Add(sibling);
                }
            }

            if (alongside.Count > 0)
            {
                logger.LogInformation("{Name}: {Count} other tunnel(s) of the set are let through its leak protection, so what a rule sends to them is not blocked here", name, alongside.Count);
            }

            // Soft block only where a verdict is still coming: without the cache nothing would ever unblock the retry.
            var (armed, attempts) = await ArmRetry.RunAsync(
                () => Arm(index.Value, killSwitch, dualStack, underlayAppPath, extraLanCidrs, alongside, routing is not null, endpoint, blockInbound, signal, ct),
                FirewallArmAttempts,
                FirewallArmRetryDelay,
                attempt => logger.LogWarning("the leak protection did not take on attempt {Attempt}, usually because a previous session is still letting go of it; retrying in {Delay}s", attempt, FirewallArmRetryDelay.TotalSeconds),
                ct).ConfigureAwait(false);
            if (armed)
            {
                // Arming rebuilds the filter set, so host permits from the previous generation are gone with it.
                routing?.Reinstall();
                KeepOffTunnel(name);
                otherVpns?.Square();
                if (!killSwitch)
                {
                    var endpoints = standbyTransports ?? [];
                    firewall.PermitStandbyDuringRecovery(endpoints);
                }
                else if (peers.Count > 0)
                {
                    await AdoptPeersAsync(name, ct).ConfigureAwait(false);
                }

                // A destination dropped before its verdict exists is announced by the drop itself; nothing else
                // sees it, because the send that would raise a connect or datagram event never happens.
                if (routing is not null && !firewall.WatchDrops(routing.Report))
                {
                    logger.LogWarning("{Name}: the firewall does not report what it blocks on this system, so an address reached without a name lookup - an app with a hard-coded address - stays blocked instead of being routed", name);
                }

                guardSettled.TrySetResult(true);
            }
            else
            {
                logger.LogError("{Name}: the leak protection did not take after {Attempts} attempts; the tunnel is running unprotected, so if it drops, traffic goes out in the clear - reconnect to restore it", name, attempts);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Name}: setting up the leak protection failed; the tunnel runs without it until the next reconnect", name);
        }
        finally
        {
            guardSettled.TrySetResult(false);
        }
    }

    // Installs the filters and returns whether they survived. The session cancels before the teardown disables,
    // so a set that lands after it undoes itself here.
    private bool Arm(uint index, bool killSwitch, bool dualStack, string? underlayAppPath, IReadOnlyList<string> extraLanCidrs, IReadOnlyList<uint> alongside, bool softBlock, IPAddress? endpoint, bool blockInbound, SignalPlace? signal, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var armed = firewall.Enable(index, killSwitch, dualStack, underlayAppPath, extraLanCidrs, alongside, softBlock, endpoint, blockInbound, signal);
        if (ct.IsCancellationRequested)
        {
            firewall.Disable();
            return false;
        }

        return armed;
    }

    // Waits for the tunnel adapter.
    private async Task<uint?> WaitForAdapterAsync(string name, CancellationToken ct)
    {
        using var changes = new TunnelNetworkChanges(watchAddresses: false);
        var watch = Stopwatch.StartNew();
        var limit = TimeSpan.FromSeconds(30);
        var retry = TimeSpan.FromMilliseconds(500);
        while (watch.Elapsed < limit)
        {
            ct.ThrowIfCancellationRequested();
            if (routes.FindTunnelIndex(name) is { } index)
            {
                return index;
            }

            var remaining = limit - watch.Elapsed;
            await changes.WaitAsync(remaining, ct, retry).ConfigureAwait(false);
        }

        return null;
    }

    // Waits until the tunnel adapter's addresses leave duplicate address detection, for a few seconds at most.
    private async Task WaitForTunnelAddressAsync(string name, CancellationToken ct)
    {
        using var changes = new TunnelNetworkChanges();
        var adapter = TunnelDevice.NameOf(name);
        var watch = Stopwatch.StartNew();
        while (true)
        {
            ct.ThrowIfCancellationRequested();
            changes.FindAdapter(adapter);
            if (routes.TunnelAddressesSettled(name))
            {
                logger.LogDebug("{Name}: the tunnel's address is ready for name lookups [{Elapsed} ms]", name, watch.ElapsedMilliseconds);
                return;
            }

            var remaining = AddressSettleLimit - watch.Elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                logger.LogWarning("{Name}: the tunnel's address is still being checked for duplicates after {Seconds} s, so name lookups are handed to the tunnel anyway", name, AddressSettleLimit.TotalSeconds);
                return;
            }

            await changes.WaitAsync(remaining, ct).ConfigureAwait(false);
        }
    }

    // Waits for the peer to answer. No deadline: the session token ends the wait when the attempt is torn down.
    private async Task WaitForHandshakeAsync(string name, CancellationToken ct)
    {
        if (_xray is { } engine)
        {
            await engine.WaitForPeerAsync(ct).ConfigureAwait(false);
            return;
        }

        while (uapi.TryGetLastHandshake(name) is not > 0)
        {
            await Task.Delay(500, ct);
        }
    }

    // How the session routes, for the journal that reports on it.
    private static string RoutingMode(bool split, bool hasList)
    {
        if (split)
        {
            return SessionReport.ModeSplit;
        }

        return hasList ? SessionReport.ModeFull : SessionReport.ModeOff;
    }
}
