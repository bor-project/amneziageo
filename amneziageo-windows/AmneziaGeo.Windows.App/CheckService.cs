using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;

using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App.Fleet;

using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Runs the diagnostic checks and keeps their answers where the support archive picks them up. A run is stored
/// whole rather than logged: the capture floor is errors by default, so a healthy run would leave no trace at all.
/// </summary>
internal sealed class CheckService(AgentControl control, RuntimeInspector inspector, LiveSession session, SqliteLogStore logStore, FleetLive live, UapiClient uapi, ILogger<CheckService> logger)
{
    /// <summary>
    /// Runs the ladder from the local gateway out to a download, and returns the measured legs with the verdict.
    /// Nothing here watches per-destination traffic, so the destination to time the tunnel against is the one
    /// the caller names.
    /// </summary>
    public async Task<IpcAck> ChannelAsync(IStateStore store, string config, string source, CancellationToken ct)
    {
        if (string.IsNullOrEmpty(config))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NoConfigSelected"));
        }

        var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? string.Empty;
        var connected = Connected(config);
        var (_, split) = await ActiveListAsync(store, config, ct).ConfigureAwait(false);
        var transport = await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
        var offers = new ServerOffers(store);
        var carrier = await ProbeCarrierAsync(store, config, text, transport, ct).ConfigureAwait(false);
        var speed = await offers.SpeedAsync(config, text, ct).ConfigureAwait(false);
        var endpoint = await ResolveAsync(carrier.Host, ct).ConfigureAwait(false);
        // In the mode each server carries its own control.
        var standing = live.Of(config) ?? control;
        var link = standing.Link;
        var peer = connected ? uapi.TryGetPeerStatus(config) : null;
        var targets = LinkLossProbe.PeerTargets(WgConfigEditor.GetAddresses(text));
        var riding = connected ? await RidingAsync(store, config, targets, ct).ConfigureAwait(false) : config;
        var options = new ChannelProbeOptions(
            config,
            connected,
            PhysicalPath.Gateway(endpoint),
            endpoint,
            targets,
            LinkLossProbe.BeyondTargets(WgConfigEditor.GetDns(text)),
            !split,
            true,
            connected ? HandshakeSeconds(peer, standing) : -1,
            connected ? link.HandshakesPerMinute : -1,
            peer?.RxBytes ?? -1,
            peer?.TxBytes ?? -1,
            SourceHost: source,
            ConfiguredMtu: MtuPlan.ResolveForLink(transport, text),
            CarrierPort: carrier.Port,
            TunnelSpeedUrl: ServerOffers.Download(speed, true),
            DirectSpeedUrl: ServerOffers.Download(speed, false),
            Churning: connected && link.Churning,
            RekeySeconds: connected ? link.RekeySeconds : -1,
            ChurnPerMinute: LinkHealth.ChurnPerMinuteFor(WgConfigEditor.GetRekeyAfterSeconds(text)),
            Counters: connected ? _ => Task.FromResult<TunnelCounters?>(Counters(riding)) : null,
            Carried: connected ? (address, _) => Task.FromResult(Rides(riding, address)) : null);

        var report = await ChannelProbe.RunAsync(options, ct).ConfigureAwait(false);
        await RecordAsync(report.Render(), report.Culprit.Length > 0, report.Advice, ct).ConfigureAwait(false);
        return new IpcAck(true, report.ToPayload());
    }

    /// <summary>
    /// Measures every saved server with the legs that cost only echoes, and names the one to be on.
    /// </summary>
    public async Task<IpcAck> ServersAsync(IStateStore store, CancellationToken ct)
    {
        var servers = new List<SweepServer>();
        foreach (var name in await store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) ?? string.Empty;
            var transport = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            var carrier = await ProbeCarrierAsync(store, name, text, transport, ct).ConfigureAwait(false);
            servers.Add(new SweepServer(
                name,
                await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
                carrier.Port,
                Connected(name)));
        }

        var live = servers.FirstOrDefault(server => server.Live);
        var full = live is not null && !(await ActiveListAsync(store, live.Name, ct).ConfigureAwait(false)).Split;
        var report = await ServerSweep
            .RunAsync(servers, new SweepOptions(PhysicalPath.Gateway(live?.Address), live is not null, full), ct)
            .ConfigureAwait(false);

        await RecordAsync(report.Render(), report.VerdictKey != CheckVerdicts.SweepBest, null, ct).ConfigureAwait(false);
        return new IpcAck(true, report.ToPayload());
    }

    /// <summary>
    /// Меряет серверы для карточек каталога: тот же залп, что у свипа, но мимо туннеля, разом и без записи в
    /// журнал проверок. Первой строкой идёт путь замера: ушёл ли он мимо туннеля и держит ли туннель дефолт.
    /// </summary>
    public async Task<IpcAck> ProbeServersAsync(IStateStore store, CancellationToken ct)
    {
        var servers = new List<SweepServer>();
        foreach (var name in await store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) ?? string.Empty;
            var transport = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            var carrier = await ProbeCarrierAsync(store, name, text, transport, ct).ConfigureAwait(false);
            servers.Add(new SweepServer(
                name,
                await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
                carrier.Port,
                Connected(name)));
        }

        var live = servers.FirstOrDefault(server => server.Live);
        var carriesDefault = live is not null && !(await ActiveListAsync(store, live.Name, ct).ConfigureAwait(false)).Split;
        var payload = await CardProbe.RunAsync(servers, carriesDefault, PhysicalPath.Bypass(), ct).ConfigureAwait(false);
        return new IpcAck(true, payload);
    }

    /// <summary>
    /// Says what the running tunnels show right now, a row each, and keeps their echoes at the watched pace.
    /// </summary>
    public IpcAck LookAtLink()
    {
        var rows = new List<string>();
        foreach (var (name, member) in live.All())
        {
            if (member.Watch() is { } shown)
            {
                rows.Add(shown.ToRow(name));
            }
        }

        if (rows.Count == 0 && control.Running && (control.RunningTarget ?? control.Target) is { Length: > 0 } bound && control.Watch() is { } now)
        {
            rows.Add(now.ToRow(bound));
        }

        return new IpcAck(true, string.Join('\n', rows));
    }

    internal LinkLossProbe? LinkProbe(string name)
    {
        var member = live.Of(name);
        if (member is not null)
        {
            return member.Probe;
        }

        var bound = control.RunningTarget ?? control.Target;
        return control.Running && string.Equals(bound, name, StringComparison.Ordinal) ? control.Probe : null;
    }

    /// <summary>
    /// Says why one address, name, application or category goes where it goes.
    /// </summary>
    public async Task<IpcAck> TargetAsync(IStateStore store, string config, string target, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return new IpcAck(false, "check-target requires a domain, an address, an app token or a geo rule");
        }

        var (list, split) = await ActiveListAsync(store, config, ct).ConfigureAwait(false);
        var held = Held(config);
        // A probe nothing answers is counted on the tunnel that carries its address, as the ladder counts its peer.
        var probes = new TargetProbes(
            address => held.GetValueOrDefault(address.ToString()),
            Trace: Connected(config) ? (address, token) => TraceAsync(store, config, address, token) : null);
        var targetInspector = CreateTargetInspector(list, split);
        var report = await targetInspector.InspectAsync(target, config, probes, ct).ConfigureAwait(false);
        var text = report.Render();
        var blamed = report.VerdictKey != TargetVerdicts.Proxy;
        await RecordAsync(text, blamed, null, ct).ConfigureAwait(false);
        var payload = report.ToPayload();
        return new IpcAck(true, payload);
    }

    internal static TargetInspector CreateTargetInspector(RoutingList? list, bool split)
    {
        var apps = list is { Apps.Count: > 0 } ? AppScope.Additive : AppScope.None;
        return new TargetInspector(list, split, apps, directApps: true);
    }

    /// <summary>
    /// Measures one destination over the path asked for. The routing cache holds the address there for the run
    /// and puts it back under its rules afterwards, so a probe leaves the routing as it found it.
    /// </summary>
    public async Task<IpcAck> ProbeAsync(IStateStore store, string config, string target, string path, string uploadUrl, CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(target))
        {
            return new IpcAck(false, "probe-target requires a domain or an address");
        }

        if (!Connected(config) && path != ProbePaths.Bypass)
        {
            var refused = TargetProbe.Refused(target, path, ProbeVerdicts.NotConnected);
            await RecordProbeAsync(refused, ct).ConfigureAwait(false);
            return new IpcAck(true, refused.ToPayload());
        }

        var (upload, own) = await UploadAsync(store, config, path, uploadUrl, ct).ConfigureAwait(false);

        // The cache that decides where an address goes belongs to the process running the tunnel; when that is
        // the tunnel's own service, the run is handed over to it whole.
        var report = Connected(config) && !inspector.HasLiveSession
            ? await HandOverAsync(config, target, path, upload, own, ct).ConfigureAwait(false)
            : await ProbeRoute.RunAsync(session.Cache, target, path, upload, own, ct).ConfigureAwait(false);
        await RecordProbeAsync(report, ct).ConfigureAwait(false);
        return new IpcAck(true, report.ToPayload());
    }

    // Where the send leg uploads to, and whether that is the server of the config.
    private static async Task<(string Url, bool Own)> UploadAsync(
        IStateStore store, string config, string path, string chosen, CancellationToken ct)
    {
        if (chosen.Length > 0 || string.IsNullOrEmpty(config))
        {
            return (chosen, false);
        }

        var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);

        return ServerOffers.Upload(chosen, await new ServerOffers(store).SpeedAsync(config, text, ct).ConfigureAwait(false), path);
    }

    // Hands the run to the tunnel's service process and reads its report back.
    private async Task<ProbeReport> HandOverAsync(
        string config, string target, string path, string uploadUrl, bool own, CancellationToken ct)
    {
        var served = await Task.Run(
            () => RuntimeSnapshotPipe.Send(config, RuntimeSnapshotPipe.Probe(target, path, uploadUrl, own), logger),
            ct).ConfigureAwait(false);
        return served is { Length: > 0 }
            ? ProbeReport.Parse(served, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds())
            : TargetProbe.Refused(target, path, ProbeVerdicts.PathUnavailable);
    }

    // Stores the probe in its own journal, which the capture floor never reaches, and puts its closing line in
    // the agent log where a reader following the tunnel sees it in context.
    private async Task RecordProbeAsync(ProbeReport report, CancellationToken ct)
    {
        var rendered = report.Render().TrimEnd();
        logStore.AppendProbe(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rendered);
        await logStore.FlushAsync(ct).ConfigureAwait(false);
        var rows = rendered.Split('\n');
        logger.LogInformation("probe: {Header}", rows[0].Trim());
        logger.LogInformation("probe: {Verdict}", rows[^1].Trim());
    }

    // Stores the whole run in the checks table - the capture floor never reaches it - and puts its closing line
    // in the agent log too, where a reader following the tunnel will see it in context. An MTU that does not fit
    // the measured path is warned about on its own: it survives whoever the run blames.
    private async Task RecordAsync(string rendered, bool blamed, MtuAdvice? advice, CancellationToken ct)
    {
        logStore.AppendCheck(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rendered.TrimEnd());
        await logStore.FlushAsync(ct).ConfigureAwait(false);
        if (advice is not null)
        {
            logger.LogWarning("check: {Advice}", advice.Describe());
        }

        var closing = rendered.TrimEnd().Split('\n')[^1].Trim();
        if (blamed)
        {
            logger.LogWarning("check: {Verdict}", closing);
            return;
        }

        logger.LogInformation("check: {Verdict}", closing);
    }

    // Seconds since the peer last answered, as the engine says at this moment; the step the screen is fed stands
    // in where the engine does not answer.
    private static int HandshakeSeconds(UapiClient.PeerStatus? peer, AgentControl standing)
    {
        return peer is { HandshakeSec: > 0 } answered
            ? (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - answered.HandshakeSec)
            : standing.HandshakeAge;
    }

    // The tunnel the system routes the first probe to the far end through, or the configuration itself when the
    // route leads to no tunnel.
    private static async Task<string> RidingAsync(IStateStore store, string config, IReadOnlyList<string> targets, CancellationToken ct)
    {
        var target = targets
            .Select(one => IPAddress.TryParse(one, out var parsed) ? parsed : null)
            .FirstOrDefault(one => one is { AddressFamily: AddressFamily.InterNetwork });
        if (target is null)
        {
            return config;
        }

        var index = RouteManager.UnderlayHop(target).InterfaceIndex;
        var device = NetworkAdapters.All().FirstOrDefault(adapter => Carries(adapter, index))?.Name;
        if (device is null)
        {
            return config;
        }

        foreach (var name in await store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            if (string.Equals(TunnelDevice.NameOf(name), device, StringComparison.Ordinal))
            {
                return name;
            }
        }

        return config;
    }

    // A counted burst of echoes to an address, read on the tunnel the system routes it into, or on the configuration
    // itself where the route leads to no tunnel.
    private async Task<TunnelTrace?> TraceAsync(IStateStore store, string config, IPAddress address, CancellationToken ct)
    {
        var riding = await RidingAsync(store, config, [address.ToString()], ct).ConfigureAwait(false);
        return await ChannelProbe.TraceAsync(address, _ => Task.FromResult<TunnelCounters?>(Counters(riding)), ct).ConfigureAwait(false);
    }

    // Whether the system routes an address into the adapter of the tunnel given. A far end a rule of the list keeps
    // beside the tunnel is routed to the physical adapter instead; a route or an adapter nothing can read counts as
    // carried, and the leg is measured as before.
    private static bool Rides(string config, IPAddress address)
    {
        var index = RouteManager.UnderlayHop(address).InterfaceIndex;
        var device = TunnelDevice.NameOf(config);
        var adapter = NetworkAdapters.All().FirstOrDefault(one => one.Name == device);
        return index == 0 || adapter is null || Carries(adapter, index);
    }

    // Whether the adapter holds the interface index given.
    private static bool Carries(NetworkInterface adapter, uint index)
    {
        try
        {
            return (uint)adapter.GetIPProperties().GetIPv4Properties().Index == index;
        }
        catch (Exception ex) when (ex is NetworkInformationException or InvalidOperationException)
        {
            return false;
        }
    }

    // What the tunnel of the config has carried so far: its adapter as the system counts it, its engine as the
    // peer counts it.
    private TunnelCounters Counters(string config)
    {
        var handed = -1L;
        var returned = -1L;
        var device = TunnelDevice.NameOf(config);
        foreach (var adapter in NetworkAdapters.All())
        {
            if (adapter.Name != device)
            {
                continue;
            }

            try
            {
                var statistics = adapter.GetIPStatistics();
                handed = statistics.UnicastPacketsSent + statistics.NonUnicastPacketsSent;
                returned = statistics.UnicastPacketsReceived + statistics.NonUnicastPacketsReceived;
            }
            catch (Exception ex) when (ex is NetworkInformationException or PlatformNotSupportedException)
            {
            }

            break;
        }

        var peer = uapi.TryGetPeerStatus(config);
        return new TunnelCounters(handed, returned, peer?.TxBytes ?? -1, peer?.RxBytes ?? -1);
    }

    private bool Connected(string config)
    {
        // In the mode each server carries its own control; with the flag off the set publishes none.
        return live.Of(config) is { } member
            ? member.Running
            : control.Running && string.Equals(control.RunningTarget ?? control.Target, config, StringComparison.Ordinal);
    }

    // The list the tunnel decides by: the one the running tunnel materialized, else the one the next connect uses.
    private static async Task<(RoutingList? List, bool Split)> ActiveListAsync(IStateStore store, string config, CancellationToken ct)
    {
        var listId = await store.GetActiveRoutingListIdAsync(config, ct).ConfigureAwait(false)
            ?? (await ConfigRouting.AllowedAsync(store, config, ct).ConfigureAwait(false)
                ? await ConfigRouting.SelectedListAsync(store, config, ct).ConfigureAwait(false)
                : null);
        var list = listId is long id && await store.GetRoutingListAsync(id, ct).ConfigureAwait(false) is { } stored
            ? await AppFinds.ExpandListAsync(store, stored, ct).ConfigureAwait(false)
            : null;
        var routing = listId is long settings ? await store.GetRoutingSettingsAsync(settings, ct).ConfigureAwait(false) : null;
        var geo = await store.GetActiveTunnelGeoAsync(config, ct).ConfigureAwait(false);
        return (list, list is not null ? !(routing?.UseGlobalProxy ?? false) : geo?.GeoSplit ?? false);
    }

    private static async Task<(string Host, int Port)> ProbeCarrierAsync(
        IStateStore store,
        string config,
        string text,
        ConfigTransport? transport,
        CancellationToken ct)
    {
        var xray = XrayClientProfile.Read(text);
        if (xray is not null)
        {
            return XrayCarrier(xray);
        }

        var offer = await ServerOfferStore.ReadAsync(store, config, text, ct).ConfigureAwait(false);
        var host = ConfigServices.Host(text);
        var direct = transport?.UseWebSocket == true && WsEndpoint.Of(text, offer, transport) is { } front
            ? (front.Host, front.Port)
            : (host, 0);
        return await ServerOffers.ProbeEndpointAsync(store, config, direct, ct).ConfigureAwait(false);
    }

    internal static (string Host, int Port) XrayCarrier(XrayClientProfile profile)
    {
        var (protocol, transport, security) = profile.PrimaryOutbound;
        var tcpProtocol = protocol.ToLowerInvariant() is "vless" or "vmess" or "trojan";
        var network = transport.ToLowerInvariant();
        var tcpTransport = network is "raw" or "tcp" or "ws" or "websocket" or "httpupgrade" or "grpc"
            || ((network is "xhttp" or "splithttp") && security.Equals("reality", StringComparison.OrdinalIgnoreCase));
        return (profile.Endpoint.IdnHost, tcpProtocol && tcpTransport ? profile.Endpoint.Port : 0);
    }

    // One address for a host, as the tunnel resolves it.
    private static async Task<string?> ResolveAsync(string host, CancellationToken ct)
    {
        if (host.Length == 0)
        {
            return null;
        }

        if (IPAddress.TryParse(host, out var parsed))
        {
            return parsed.ToString();
        }

        try
        {
            var addresses = await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            return addresses.FirstOrDefault(one => one.AddressFamily == AddressFamily.InterNetwork)?.ToString();
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or OperationCanceledException)
        {
            return null;
        }
    }

    // What the running tunnel holds per address, read from this process or from the service that owns it.
    private Dictionary<string, HeldRoute> Held(string config)
    {
        var map = new Dictionary<string, HeldRoute>(StringComparer.Ordinal);
        foreach (var row in inspector.HeldSessions(config).Sessions)
        {
            map[row.Host] = new HeldRoute(Role(row), row.Describe(), row.Reason == AmneziaGeo.Ipc.LiveSession.ReasonApp);
        }

        return map;
    }

    // The role the installed path amounts to; the verdict answers for a row that installed nothing.
    private static RoleToken Role(AmneziaGeo.Ipc.LiveSession row)
    {
        return row.Route switch
        {
            AmneziaGeo.Ipc.LiveSession.PathTunnel => RoleToken.Proxy,
            AmneziaGeo.Ipc.LiveSession.PathDirect => RoleToken.Direct,
            AmneziaGeo.Ipc.LiveSession.PathBlock => RoleToken.Block,
            _ => RoleToken.None,
        };
    }
}
