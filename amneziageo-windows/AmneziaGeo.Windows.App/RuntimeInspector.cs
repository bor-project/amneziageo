using System.Globalization;
using System.Text;
using System.Text.Json;

using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;

using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Renders the configuration a tunnel runs on - or would run on at the next connect - and the cached values
/// behind it. Reads the live device over UAPI while the tunnel is up.
/// </summary>
internal sealed class RuntimeInspector(SettingsStore settings, UapiClient uapi, LiveSession session, WindowsFirewall firewall, ILogger<RuntimeInspector> logger)
{
    // Destinations one session report lists; the rest is counted, not named.
    private const int MaxSessionRows = AmneziaGeo.Ipc.SessionReport.MaxRows;

    // Prefixes printed at most, per config line and per device peer; a geo split puts thousands on one tunnel.
    private const int MaxAllowedIps = 500;

    // Stands in for anything that must not leave the agent.
    private const string Masked = "***";

    private const int KeyWidth = 18;

    /// <summary>
    /// The transport the resolver behind the tunnel is reached over, and why that one; empty while no tunnel
    /// holds this machine's lookups.
    /// </summary>
    public string NameTransport => session.Proxy?.NameTransport ?? string.Empty;

    /// <summary>
    /// What the system reaches the name proxy by, empty while it reaches it on plain 53.
    /// </summary>
    public string SystemNames => session.SystemNames;

    /// <summary>
    /// Renders the effective configuration report. Applied reads the live device, otherwise the report covers
    /// what the next connect would use.
    /// </summary>
    public async Task<string> RenderAsync(
        IStateStore store,
        string config,
        bool applied,
        CancellationToken ct,
        bool archive = false)
    {
        var text = new StringBuilder();
        var configText = await store.GetConfigTextAsync(config, ct) ?? string.Empty;
        var transport = await store.GetConfigTransportAsync(config, ct);
        var geo = await store.GetActiveTunnelGeoAsync(config, ct);
        var listId = await store.GetActiveRoutingListIdAsync(config, ct);
        var list = listId is long bucketId ? await store.GetRoutingListAsync(bucketId, ct) : null;
        var routing = listId is long settingsId ? await store.GetRoutingSettingsAsync(settingsId, ct) : null;
        var materialization = await store.GetActiveRoutingListMaterializationAsync(config, ct);
        var app = await settings.LoadAsync(ct);
        var split = list is not null ? !(routing?.UseGlobalProxy ?? false) : geo?.GeoSplit ?? false;
        var isXray = XrayClientProfile.IsConfig(configText);

        Section(text, "state");
        Row(text, "source", applied ? "applied" : "planned");
        Row(text, "config", config);

        Section(text, "routing");
        Row(text, "mode", split ? "split" : "global proxy");
        Row(text, "routing list", list is null ? "-" : $"{list.Name} (id {list.Id})");
        Row(text, "generation", materialization is null ? "-" : materialization.Generation.ToString(CultureInfo.InvariantCulture));
        Row(text, "all udp", (split && (routing?.AllUdp ?? app.TunnelAllUdp)) ? "on" : "off");
        Row(text, "proxy", $"{geo?.Routes.Count ?? 0} ranges, {geo?.Domains.Count ?? 0} domains");
        Row(text, "direct", $"{(geo?.DirectRoutes ?? list?.DirectRoutes)?.Count ?? 0} ranges, {(geo?.DirectDomains ?? list?.DirectDomains)?.Count ?? 0} domains");
        Row(text, "block", $"{(geo?.BlockRoutes ?? list?.BlockRoutes)?.Count ?? 0} ranges, {(geo?.BlockDomains ?? list?.BlockDomains)?.Count ?? 0} domains");
        Row(text, "resolution", "on demand (nothing materialized at connect)");
        Row(text, "route ttl", $"{session.Cache?.TtlSeconds ?? app.RouteTtlSeconds} s idle");
        Row(text, "cache", Held(config, applied));
        Row(text, "apps", split
            ? (geo?.Apps.Count ?? 0).ToString(CultureInfo.InvariantCulture)
            : $"{(list?.DirectApps.Count ?? 0).ToString(CultureInfo.InvariantCulture)} kept direct");
        var exclusions = routing?.Exclusions ?? (await store.GetConfigExclusionsAsync(config, ct))?.Exclusions;
        Row(text, "exclusions", Oneline(exclusions));

        if (archive)
        {
            Section(text, "transport");
            var endpoint = ProfileImport.Address(configText);
            Row(text, "endpoint", endpoint);
            return text.ToString();
        }

        if (isXray)
        {
            var profile = XrayClientProfile.Read(configText);
            AppendXray(text, config, profile, transport, applied);
            return text.ToString();
        }

        var device = applied ? ReadDevice(config) : null;
        Section(text, "transport");
        Row(text, "carrier", Carrier(configText, transport, await ServerOfferStore.ReadAsync(store, config, configText, ct)));
        Row(text, "mtu", MtuPlan.ResolveForLink(transport, configText).ToString(CultureInfo.InvariantCulture)
            + " (" + MtuModes.Text(transport?.MtuMode ?? MtuMode.Auto) + ")");
        Row(text, "ipv6", Ipv6Modes.Text(Ipv6Modes.Of(transport)) + " -> " + (Ipv6Plan.Enabled(transport, configText) ? "on" : "off"));
        Row(text, "endpoint", WgConfigEditor.GetEndpoint(configText) ?? "-");
        Row(text, "config dns", Join(WgConfigEditor.GetDns(configText)));
        Row(text, "config allowed", Join(WgConfigEditor.GetAllowedIps(configText)));

        Section(text, $"config {config}");
        text.Append(Effective(configText, transport, geo, split, device));
        text.Append('\n');

        if (applied)
        {
            Section(text, "device");
            if (device is null)
            {
                Row(text, "device", "unreachable");
            }
            else
            {
                AppendDevice(text, device);
            }
        }

        return text.ToString();
    }

    private static void AppendXray(
        StringBuilder text,
        string config,
        XrayClientProfile? profile,
        ConfigTransport? transport,
        bool applied)
    {
        Section(text, "transport");
        Row(text, "carrier", "Xray TUN");
        if (profile is null)
        {
            Row(text, "profile", "invalid");
            return;
        }

        var (protocol, network, security) = profile.PrimaryOutbound;
        Row(text, "protocol", Oneline(protocol));
        Row(text, "transport", Oneline(network));
        Row(text, "security", Oneline(security));
        var endpoints = profile.Servers.Select(server => $"{server.Host}:{server.Port}").ToArray();
        Row(text, "endpoint", endpoints[0]);
        if (endpoints.Length > 1)
        {
            var peers = string.Join(", ", endpoints.Skip(1));
            Row(text, "other endpoints", peers);
        }

        var settings = XrayTunSettings.Resolve(transport);
        var mtu = settings.Mtu.ToString(CultureInfo.InvariantCulture);
        var options = transport?.XrayTun ?? XrayTunOptions.Default;
        var dns = options.UseJsonDns ? "custom TUN JSON"
            : options.UseProfileDns ? "profile resolver"
            : profile.Json?.HasDns == true ? "imported JSON"
            : options.UsesCoreDns ? "Xray"
            : "agent";

        Section(text, "profile settings");
        Row(text, "mtu", mtu);
        Row(text, "ipv6", settings.Ipv6 ? "on" : "off");
        Row(text, "dns source", dns);
        var fakeDns = options.FakeDns.ToString();
        Row(text, "fake DNS", fakeDns);
        var sniffing = options.Sniffing.ToString();
        Row(text, "sniffing mode", sniffing);

        if (applied)
        {
            Section(text, "device");
            var name = TunnelDevice.NameOf(config);
            Row(text, "adapter", name);
            var adapter = NetworkAdapters.All().FirstOrDefault(item => item.Name == name);
            var status = adapter?.OperationalStatus.ToString() ?? "missing";
            Row(text, "adapter status", status);
        }
    }

    /// <summary>
    /// Whether this process is the one running the tunnel; the agent process holds no caches of its own.
    /// </summary>
    public bool HasLiveSession => session.Cache is not null || session.Tracker is not null;

    /// <summary>
    /// How much the running tunnel holds right now.
    /// </summary>
    public sealed record LiveCounts(int Entries, int Routed, int Domains, bool DropWatch, int DropEvents);

    /// <summary>
    /// Live counts of this process's tunnel; zeroes when it runs none.
    /// </summary>
    public LiveCounts Counts()
    {
        var drops = firewall.DropWatch;
        return new LiveCounts(session.Cache?.Size ?? 0, session.Cache?.Active ?? 0,
            session.Tracker?.Snapshot().Count ?? 0, drops.Watching, drops.Events);
    }

    /// <summary>
    /// The destinations the tunnel decides for, rendered one row per line for the support archive.
    /// </summary>
    public string HeldText(string config)
    {
        return HeldText(HeldSessions(config));
    }

    /// <summary>
    /// A session report rendered one row per line for the support archive.
    /// </summary>
    public static string HeldText(AmneziaGeo.Ipc.SessionReport report)
    {
        return report.Sessions.Count == 0 ? "the tunnel holds nothing right now" : report.Render();
    }

    /// <summary>
    /// What the tunnel decides for right now, freshest first: one row per address, with the name it was resolved
    /// by, the path it takes and what settled it. Nothing here relays connections, so no row counts bytes.
    /// </summary>
    public AmneziaGeo.Ipc.SessionReport Sessions()
    {
        var mode = session.Mode.Length > 0 ? session.Mode : AmneziaGeo.Ipc.SessionReport.ModeOff;
        var rows = new List<AmneziaGeo.Ipc.LiveSession>();
        var undecided = 0;
        if (mode == AmneziaGeo.Ipc.SessionReport.ModeOff)
        {
            foreach (var range in session.ConfigRoutes)
            {
                rows.Add(new AmneziaGeo.Ipc.LiveSession(range, "proxy",
                    Path: AmneziaGeo.Ipc.LiveSession.PathTunnel,
                    Reason: AmneziaGeo.Ipc.LiveSession.ReasonConfig));
            }
        }
        else
        {
            var tracked = session.Tracker?.Snapshot() ?? [];
            var owners = Owners(tracked);
            var routed = session.Tracker?.AppRoutes() ?? new Dictionary<string, (bool Datagrams, int IdleSeconds)>(StringComparer.Ordinal);
            var split = session.Cache?.Split ?? true;
            var listed = new HashSet<string>(StringComparer.Ordinal);
            foreach (var held in session.Cache?.Snapshot() ?? [])
            {
                var address = held.Address.ToString();
                listed.Add(address);
                var row = HeldRows.Of(held, split, Owner(address, held.Adopted, owners), held.Adopted && owners.ContainsKey(address),
                    routed.TryGetValue(address, out var route) ? route.Datagrams : null);
                if (row.Verdict == AmneziaGeo.Ipc.LiveSession.Undecided)
                {
                    undecided++;
                }

                rows.Add(row);
            }

            // A name keeps its own route, so its addresses belong here even where the cache holds none of them.
            foreach (var domain in tracked)
            {
                foreach (var ip in domain.Ips)
                {
                    if (listed.Add(ip))
                    {
                        rows.Add(new AmneziaGeo.Ipc.LiveSession(ip, "proxy", IdleSeconds: domain.IdleSeconds,
                            Name: domain.Domain, Path: AmneziaGeo.Ipc.LiveSession.PathTunnel,
                            Reason: AmneziaGeo.Ipc.LiveSession.ReasonResolved,
                            LeftSeconds: Math.Max(domain.TtlSeconds - domain.IdleSeconds, 0)));
                    }
                }
            }

            // An address routed for a matched app or for all-UDP holds its route whether the cache met it or not.
            foreach (var pair in routed)
            {
                if (listed.Add(pair.Key))
                {
                    undecided++;
                    rows.Add(HeldRows.OfRouted(pair.Key, pair.Value.Datagrams, pair.Value.IdleSeconds, Owner(pair.Key, false, owners)));
                }
            }
        }

        var past = new HashSet<string>(session.Bypassed, StringComparer.Ordinal);
        foreach (var range in session.Cache?.PinnedRoutes ?? [])
        {
            rows.Add(HeldRows.OfStanding(range, past.Contains(range)));
        }

        var tunnel = 0;
        var direct = 0;
        var block = 0;
        foreach (var row in rows)
        {
            switch (row.Route)
            {
                case AmneziaGeo.Ipc.LiveSession.PathTunnel:
                    tunnel++;
                    break;
                case AmneziaGeo.Ipc.LiveSession.PathDirect:
                    direct++;
                    break;
                case AmneziaGeo.Ipc.LiveSession.PathBlock:
                    block++;
                    break;
                default:
                    break;
            }
        }

        // A row without a clock is one of the standing ranges, so it sits under what the session actually met.
        return new AmneziaGeo.Ipc.SessionReport(
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [.. rows.OrderBy(row => row.IdleSeconds < 0 ? int.MaxValue : row.IdleSeconds).Take(MaxSessionRows)],
            rows.Count,
            undecided,
            0,
            tunnel,
            direct,
            block,
            mode,
            session.ListName);
    }

    // Which name holds each adopted address: the freshest one, the way the cache row reports its clock.
    private static Dictionary<string, string> Owners(IReadOnlyList<(string Domain, IReadOnlyList<string> Ips, int IdleSeconds, int TtlSeconds)> tracked)
    {
        var owners = new Dictionary<string, string>(StringComparer.Ordinal);
        var idle = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var domain in tracked)
        {
            foreach (var ip in domain.Ips)
            {
                if (!idle.TryGetValue(ip, out var known) || domain.IdleSeconds < known)
                {
                    owners[ip] = domain.Domain;
                    idle[ip] = domain.IdleSeconds;
                }
            }
        }

        return owners;
    }

    // The name the address was resolved by: the owning domain for an adopted one, otherwise what any resolution
    // answered with it. Two names are shown, the rest counted - a CDN address answers a dozen.
    private string Owner(string address, bool adopted, Dictionary<string, string> owners)
    {
        if (adopted && owners.TryGetValue(address, out var owner))
        {
            return owner;
        }

        var names = session.Tracker?.NamesOf(address) ?? [];
        return names.Count switch
        {
            0 => string.Empty,
            1 or 2 => string.Join(", ", names),
            _ => $"{names[0]}, {names[1]} +{(names.Count - 2).ToString(CultureInfo.InvariantCulture)}",
        };
    }

    /// <summary>
    /// The same, read from the service process when the tunnel runs there.
    /// </summary>
    public AmneziaGeo.Ipc.SessionReport HeldSessions(string config)
    {
        if (HasLiveSession)
        {
            return Sessions();
        }

        var served = RuntimeSnapshotPipe.Send(config, RuntimeSnapshotPipe.OpSessions, logger);
        return served is { Length: > 0 }
            ? AmneziaGeo.Ipc.SessionReport.Parse(served)
            : AmneziaGeo.Ipc.SessionReport.Empty;
    }

    // What the running tunnel holds. Read from this process when it runs the tunnel, otherwise from the service
    // process over the runtime pipe.
    private string Held(string config, bool applied)
    {
        if (!applied)
        {
            return "-";
        }

        var counts = HasLiveSession ? Counts() : Remote(config);
        if (counts is null)
        {
            return "tunnel service did not answer";
        }

        var drops = counts.DropWatch ? $"drop watch on, {counts.DropEvents} events" : "drop watch off";
        return $"{counts.Entries} entries, {counts.Routed} routed, {counts.Domains} domains, {drops}";
    }

    private LiveCounts? Remote(string config)
    {
        var served = RuntimeSnapshotPipe.Send(config, RuntimeSnapshotPipe.OpCounts, logger);
        if (served is not { Length: > 0 })
        {
            return null;
        }

        try
        {
            return JsonSerializer.Deserialize<LiveCounts>(served);
        }
        catch (JsonException ex)
        {
            logger.LogDebug(ex, "runtime counts: unreadable reply for {Tunnel}", config);
            return null;
        }
    }

    // Underlay the tunnel rides: plain UDP, or wstunnel to its front. Path and credentials stay masked.
    private static string Carrier(string configText, ConfigTransport? transport, ServerOffer offer)
    {
        if (transport?.UseWebSocket != true || WsEndpoint.Of(configText, offer, transport) is not { } ws)
        {
            return "udp";
        }

        var token = ws.PathPrefix.Length == 0 ? string.Empty : $", path {Masked}";
        var auth = ws.Credentials.Length == 0 ? string.Empty : $", auth {Masked}";
        return $"websocket {ws.Display()}{token}{auth}";
    }

    // The config text the engine is handed at connect: the stored file with the v6 strip, the resolved AllowedIPs,
    // the effective MTU and the injected keepalive applied. A live device supplies what the connect decides at
    // runtime - the pinned or carrier-rewritten endpoint and the prefixes actually loaded.
    private static string Effective(string configText, ConfigTransport? transport, TunnelGeo? geo, bool split, string? device)
    {
        var stripV6 = !Ipv6Plan.Enabled(transport, configText);
        var text = configText.Replace("\r\n", "\n", StringComparison.Ordinal);
        var live = DeviceAllowedIps(device);
        var allowed = live.Count > 0
            ? live.Select(entry => entry.Cidr).ToList()
            : PlannedAllowedIps(text, geo, split, stripV6);
        var shown = allowed.Count > MaxAllowedIps ? allowed.Take(MaxAllowedIps).ToList() : allowed;

        if (stripV6)
        {
            text = Ipv6Plan.ForTunnel(text, false);
        }

        text = WgConfigEditor.ApplyAllowedIps(text, shown);
        // The agent applies the resolvers on the adapter itself, so the file it hands over carries no DNS.
        text = WgConfigEditor.RemoveDns(text);
        text = WgConfigEditor.SetMtu(text, MtuPlan.ResolveForLink(transport, text));
        text = WgConfigEditor.EnsurePersistentKeepalive(text, TunnelRunner.DefaultKeepaliveSeconds);

        var endpoint = DeviceEndpoint(device);
        if (endpoint is not null)
        {
            text = WgConfigEditor.SetEndpoint(text, endpoint);
        }

        return Note(allowed.Count, shown.Count) + Redact(text);
    }

    // What the next connect would load. Split advertises the resolver infrastructure and nothing else - every proxy
    // destination earns its /32 on contact, so this set is near-empty by design. Full tunnel keeps its own halves.
    private static IReadOnlyList<string> PlannedAllowedIps(string configText, TunnelGeo? geo, bool split, bool stripV6)
    {
        var routes = split ? new List<string>() : new List<string>(geo?.Routes ?? []);
        if (split)
        {
            foreach (var resolver in TunnelRunner.TunnelResolvers(TunnelRunner.ConfigResolvers(configText)))
            {
                var route = $"{resolver}/32";
                if (!routes.Contains(route))
                {
                    routes.Add(route);
                }
            }
        }

        var allowed = AllowedIpsResolver.Build(split, WgConfigEditor.GetAllowedIps(configText), routes);
        if (stripV6)
        {
            allowed = [.. allowed.Where(entry => !entry.Contains(':'))];
        }

        return TunnelRunner.SplitDefaultRoutes(allowed, carriesDefault: true);
    }

    // Header comments: what the file leaves out, and whether the prefix line was cut.
    private static string Note(int total, int shown)
    {
        var dns = "# handed to the engine as-is; DNS is applied on the adapter, not through the file\n";
        return total > shown ? $"{dns}# AllowedIPs cut to {shown} of {total} entries\n" : dns;
    }

    // The engine's live view, or null when the device is unreachable.
    private string? ReadDevice(string config)
    {
        try
        {
            return uapi.Get(config);
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "runtime inspector: device unreachable");
            return null;
        }
    }

    // Live device state: everything the engine reports, keys masked, one row per prefix under the peer that
    // carries it. A country rule puts thousands on one peer, so the tail past the cap is reported as a count.
    private static void AppendDevice(StringBuilder text, string state)
    {
        var allowed = 0;
        foreach (var line in state.Split('\n'))
        {
            var entry = line.Trim();
            var split = entry.IndexOf('=');
            if (split <= 0)
            {
                continue;
            }

            var key = entry[..split];
            var value = entry[(split + 1)..];
            if (key == "allowed_ip")
            {
                allowed++;
                if (allowed <= MaxAllowedIps)
                {
                    Row(text, "  allowed ip", value);
                }

                continue;
            }

            if (key == "public_key")
            {
                AppendAllowedTail(text, allowed);
                allowed = 0;
                Row(text, "peer", ToBase64(value));
                continue;
            }

            Row(text, PeerKey(key), Format(key, value));
        }

        AppendAllowedTail(text, allowed);
    }

    // Closes a peer's prefix list when it ran past the cap.
    private static void AppendAllowedTail(StringBuilder text, int allowed)
    {
        if (allowed > MaxAllowedIps)
        {
            Row(text, "  allowed ips", string.Create(CultureInfo.InvariantCulture, $"{MaxAllowedIps} of {allowed} shown"));
        }
    }

    // Endpoint the live device dials: the pinned IP, or the local carrier port when wstunnel is in front.
    private static string? DeviceEndpoint(string? state)
    {
        foreach (var line in (state ?? string.Empty).Split('\n'))
        {
            var entry = line.Trim();
            if (entry.StartsWith("endpoint=", StringComparison.Ordinal))
            {
                return entry["endpoint=".Length..];
            }
        }

        return null;
    }

    // Prefixes the live device carries, tagged with the peer that owns them.
    private static IReadOnlyList<(string Peer, string Cidr)> DeviceAllowedIps(string? state)
    {
        if (state is null)
        {
            return [];
        }

        var result = new List<(string, string)>();
        var peer = "-";
        foreach (var line in state.Split('\n'))
        {
            var entry = line.Trim();
            if (entry.StartsWith("public_key=", StringComparison.Ordinal))
            {
                peer = ToBase64(entry["public_key=".Length..]);
            }
            else if (entry.StartsWith("allowed_ip=", StringComparison.Ordinal))
            {
                result.Add((peer, entry["allowed_ip=".Length..]));
            }
        }

        return result;
    }

    // Peer fields are indented under the peer that owns them.
    private static string PeerKey(string key)
    {
        return key switch
        {
            "preshared_key" or "endpoint" or "persistent_keepalive_interval" or "last_handshake_time_sec"
                or "last_handshake_time_nsec" or "rx_bytes" or "tx_bytes" or "protocol_version" => $"  {key}",
            _ => key,
        };
    }

    private static string Format(string key, string value)
    {
        return key switch
        {
            "private_key" or "preshared_key" => Masked,
            "last_handshake_time_sec" => Handshake(value),
            "rx_bytes" or "tx_bytes" => Bytes(value),
            _ => value,
        };
    }

    private static string Handshake(string value)
    {
        if (!long.TryParse(value, out var seconds) || seconds <= 0)
        {
            return "never";
        }

        var moment = DateTimeOffset.FromUnixTimeSeconds(seconds).ToLocalTime();
        var age = (int)(DateTimeOffset.Now - moment).TotalSeconds;
        return $"{moment:yyyy-MM-dd HH:mm:ss} ({age} s ago)";
    }

    private static string Bytes(string value)
    {
        if (!long.TryParse(value, out var bytes))
        {
            return value;
        }

        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double scaled = bytes;
        var unit = 0;
        while (scaled >= 1024 && unit < units.Length - 1)
        {
            scaled /= 1024;
            unit++;
        }

        return string.Create(CultureInfo.InvariantCulture, $"{scaled:0.#} {units[unit]}");
    }

    private static string ToBase64(string hex)
    {
        try
        {
            return Convert.ToBase64String(Convert.FromHexString(hex));
        }
        catch (FormatException)
        {
            return hex;
        }
    }

    // Key lines never leave the agent.
    private static string Redact(string config)
    {
        var lines = config.Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var result = new StringBuilder();
        foreach (var line in lines)
        {
            var split = line.IndexOf('=');
            var key = split > 0 ? line[..split].Trim() : string.Empty;
            var secret = key.Equals("PrivateKey", StringComparison.OrdinalIgnoreCase)
                || key.Equals("PresharedKey", StringComparison.OrdinalIgnoreCase)
                || key.Equals("# AmneziaGeo Proxy List", StringComparison.OrdinalIgnoreCase);
            result.Append(secret ? $"{key} = {Masked}" : line).Append('\n');
        }

        return result.ToString();
    }

    private static string Join(IReadOnlyList<string> values)
    {
        return values.Count == 0 ? "-" : string.Join(", ", values);
    }

    private static string Oneline(string? value)
    {
        var text = (value ?? string.Empty).Replace("\r\n", " ", StringComparison.Ordinal).Replace('\n', ' ').Trim();
        return text.Length == 0 ? "-" : text;
    }

    private static void Section(StringBuilder text, string title)
    {
        if (text.Length > 0)
        {
            text.Append('\n');
        }

        text.Append('[').Append(title).Append("]\n");
    }

    private static void Row(StringBuilder text, string key, string value)
    {
        text.Append(key.PadRight(KeyWidth)).Append(value).Append('\n');
    }
}
