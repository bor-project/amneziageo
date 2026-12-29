using System.Diagnostics;
using System.Globalization;
using System.Text;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Dal;

internal static class ConnectionReport
{
    private const string Unknown = "unknown";
    private const string Unsupported = "unsupported";

    private static string Flag(bool? value) => value switch
    {
        true => "on",
        false => "off",
        _ => Unknown,
    };

    internal static void AppendSettings(StringBuilder sb, BundleConnections? connections)
    {
        sb.AppendLine("[connections]");
        sb.AppendLine($"snapshot UTC:    {DateTimeOffset.UtcNow:O}");
        if (connections is null)
        {
            sb.AppendLine("agent settings:  unknown");
            return;
        }

        var reboot = connections.SurviveReboot.HasValue ? Flag(connections.SurviveReboot) : Unsupported;
        var coexist = connections.OtherVpn.HasValue ? Flag(connections.OtherVpn) : Unsupported;
        var notifications = connections.Notifications.ToString().ToLowerInvariant();
        sb.AppendLine($"connection mode: {(connections.MultiServer ? "multiple" : "single")}");
        sb.AppendLine($"survive reboot:  {reboot}");
        sb.AppendLine($"reconnect:       {Flag(connections.Reconnect)}");
        sb.AppendLine($"retry interval:  {connections.RetrySeconds}s");
        sb.AppendLine($"other VPN:       {coexist}");
        sb.AppendLine($"notifications:   {notifications}");
        sb.AppendLine();
    }

    internal static async Task AppendProfileAsync(
        StringBuilder sb,
        IStateStore store,
        BundleSources sources,
        DiagnosticAliases aliases,
        string name,
        TransportProxyState? proxies,
        CancellationToken ct)
    {
        var connections = sources.Connections;
        var live = connections?.Sessions.GetValueOrDefault(name);
        var selected = connections is null ? default(bool?) : connections.Selected == name;
        var connected = connections is null ? default(bool?) : live?.Connected == true;
        var mode = connected switch
        {
            false => "off",
            true when live?.RoutingMode is "full" or "split" or "off" => live.RoutingMode,
            _ => Unknown,
        };
        sb.AppendLine($"  {aliases.Name(name)}:");
        sb.AppendLine($"    selected:   {Flag(selected)}");
        sb.AppendLine($"    connected:  {Flag(connected)}");
        sb.AppendLine($"    list live:  {mode}");

        try
        {
            var text = sources.Library is null
                ? await store.GetConfigTextAsync(name, ct).ConfigureAwait(false)
                : sources.Library.Text(name);
            if (string.IsNullOrWhiteSpace(text))
            {
                sb.AppendLine("    settings:   unknown");
                return;
            }

            var local = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            var localDns = await store.GetConfigDnsAsync(name, ct).ConfigureAwait(false);
            var offer = await ServerOfferStore.ReadAsync(store, name, text, ct).ConfigureAwait(false);
            var settings = ClientProfileSettings.Resolve(name, text, local, localDns, offer);
            var transport = settings.Transport;
            var xray = XrayClientProfile.IsConfig(text);
            if (xray)
            {
                AppendXray(sb, text, transport);
            }
            else
            {
                var active = live?.ProxyActive ?? (connected == false ? false : default(bool?));
                AppendAmnezia(sb, name, text, transport, offer, proxies, active);
            }

            AppendNetwork(sb, connections, settings, text, offer, xray);
            await AppendRoutingAsync(sb, store, name, ct).ConfigureAwait(false);
            var note = sources.Note is null ? null : await sources.Note(name, ct).ConfigureAwait(false);
            if (!string.IsNullOrWhiteSpace(note))
            {
                sb.AppendLine($"    last error: {aliases.Sanitize(note)}");
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            Trace.TraceWarning("Profile diagnostics unavailable: {0}", ex);
            sb.AppendLine("    settings:   unknown");
        }
    }

    private static void AppendNetwork(
        StringBuilder sb,
        BundleConnections? connections,
        ClientProfileSettings settings,
        string text,
        ServerOffer offer,
        bool xray)
    {
        var transport = settings.Transport;
        var dns = settings.Dns;
        var tun = xray ? XrayTunSettings.Resolve(transport) : null;
        var size = tun?.Mtu ?? connections?.ResolveMtu(transport, text);
        var mtuMode = MtuModes.Text(transport?.MtuMode ?? MtuMode.Auto);
        var configured = transport is { MtuMode: MtuMode.Custom, Mtu: > 0 } ? transport.Mtu : size;
        var shown = configured?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        var resolved = size?.ToString(CultureInfo.InvariantCulture) ?? Unknown;
        var ipv6 = tun?.Ipv6 ?? Ipv6Plan.Enabled(transport, text);
        var ipv6Mode = Ipv6Modes.Of(transport);
        var mtu = configured == size ? $"{shown} ({mtuMode})" : $"{shown} ({mtuMode}, resolved={resolved})";
        sb.AppendLine($"    mtu:        {mtu}");
        sb.AppendLine($"    ipv6:       {Ipv6Modes.Text(ipv6Mode)} -> {Flag(ipv6)}");

        var local = string.IsNullOrWhiteSpace(dns?.Servers) ? "auto" : "custom";
        var choice = dns?.VpnMode ?? VpnDnsMode.Default;
        var offered = offer.Dns();
        var line = xray ? Array.Empty<string>() : connections?.ReadDns(text) ?? [];
        var picked = VpnDns.Pick(dns, offered, line);
        var source = picked.Network ? "network" : "tunnel";
        sb.AppendLine($"    dns:        local={local}, vpn={VpnDns.NameOf(choice)}, resolved={source}");
        var router = xray || connections?.RouterAvailable == false ? Unsupported : Flag(transport?.UseRouter ?? true);
        var inbound = xray || connections?.InboundAvailable == false ? Unsupported
            : transport?.AllowInbound != true ? "off" : transport.InboundNetwork ? "tunnel network" : "server only";
        sb.AppendLine($"    router:     {router}");
        sb.AppendLine($"    inbound:    {inbound}");
        sb.AppendLine($"    signal:     {Flag(transport?.AllowSignal != false)}");
        sb.AppendLine($"    hold:       {Flag(transport?.HoldTraffic != false)}");
        sb.AppendLine($"    routing:    {Flag(transport?.UseRouting != false)}");
        sb.AppendLine($"    locked:     {settings.Locked}");
    }

    private static async Task AppendRoutingAsync(
        StringBuilder sb,
        IStateStore store,
        string name,
        CancellationToken ct)
    {
        var selected = await ConfigRouting.SelectedListAsync(store, name, ct).ConfigureAwait(false);
        if (selected is { } id)
        {
            var policy = await store.GetRoutingSettingsAsync(id, ct).ConfigureAwait(false);
            var mode = policy?.UseGlobalProxy == true ? "full" : "split";
            var udp = policy?.AllUdp == true;
            sb.AppendLine($"    list saved: {id}, mode={mode}, all-udp={Flag(udp)}");
        }
        else
        {
            sb.AppendLine("    list saved: none");
        }

        var geo = await store.GetTunnelGeoAsync(name, ct).ConfigureAwait(false);
        if (geo is not null)
        {
            sb.AppendLine($"    geo:        split={Flag(geo.GeoSplit)}, {geo.Rules.Count} rule(s), {geo.Routes.Count} route(s), {geo.Domains.Count} domain(s)");
        }

        var exclusions = await store.GetConfigExclusionsAsync(name, ct).ConfigureAwait(false);
        var count = string.IsNullOrWhiteSpace(exclusions?.Exclusions)
            ? 0
            : exclusions.Exclusions.Split(['\n', '\r', ',', ';', ' ', '\t'], StringSplitOptions.RemoveEmptyEntries).Length;
        sb.AppendLine($"    exclusions: {(exclusions is null ? "default (RFC1918 + local subnets)" : $"{count} entr(ies)")}");
    }

    private static void AppendXray(StringBuilder sb, string text, ConfigTransport? transport)
    {
        sb.AppendLine("    transport:  Xray TUN");
        var profile = XrayClientProfile.Read(text);
        if (profile is not null)
        {
            var (protocol, network, security) = profile.PrimaryOutbound;
            var engine = protocol is "vless" or "vmess" or "trojan" or "shadowsocks" or "wireguard"
                or "http" or "socks" or "hysteria" or "hysteria2" ? protocol : Unknown;
            var carrier = network is "tcp" or "raw" or "ws" or "grpc" or "kcp" or "http" or "h2"
                or "quic" or "httpupgrade" or "xhttp" or "splithttp" ? network : Unknown;
            var channel = security is "none" or "tls" or "reality" ? security : Unknown;
            sb.AppendLine($"    outbound:   {engine} / {carrier} / {channel}");
        }

        var options = transport?.XrayTun ?? XrayTunOptions.Default;
        var dns = options.UseJsonDns ? "custom TUN JSON"
            : options.UseProfileDns ? "profile resolver"
            : profile?.Json?.HasDns == true ? "imported JSON"
            : options.UsesCoreDns ? "Xray" : "agent";
        sb.AppendLine("    proxy:      unsupported");
        sb.AppendLine($"    xray dns:   {dns}, fake DNS={options.FakeDns}");
        sb.AppendLine($"    sniffing:   {options.Sniffing}");
    }

    private static void AppendAmnezia(
        StringBuilder sb,
        string name,
        string text,
        ConfigTransport? transport,
        ServerOffer offer,
        TransportProxyState? proxies,
        bool? active)
    {
        if (offer.Ours)
        {
            var version = Version.TryParse(offer.Version, out var parsed) ? parsed.ToString() : Unknown;
            var names = offer.Features.Keys.Where(key => key is
                ServerOffer.WebSocketFeature or ServerOffer.ProxiesFeature or ServerOffer.ProxiesV2Feature
                or ServerOffer.InboundAccessFeature or ServerOffer.RoutingFeature or ServerOffer.SpeedFeature
                or ServerOffer.SubscriptionFeature or ServerOffer.SourcesFeature or ServerOffer.PresetsFeature
                or ServerOffer.DisconnectFeature or ServerOffer.DnsFeature or ServerOffer.UpdatesFeature
                or ServerOffer.InsideFeature or ServerOffer.ServicesFeature or OfferedRoutes.Feature);
            var features = string.Join(", ", names);
            sb.AppendLine($"    server:     ours {version}, offers {features}");
        }
        else
        {
            sb.AppendLine("    server:     not ours or not asked");
        }

        if (proxies is null)
        {
            sb.AppendLine("    transport:  catalog-unreadable");
            sb.AppendLine($"    proxy:      selected=unknown, enabled=unknown, active={Flag(active)}");
            return;
        }

        var selection = proxies.Selections.FirstOrDefault(one => one.Config == name);
        var selected = transport?.UseWebSocket == true;
        var enabled = selected;
        if (selection is not null)
        {
            var plan = TransportProxyCatalog.ReadFailoverPlan(proxies, selection, text);
            selected = selection.Reference is not null || plan.Order.Any(reference => !plan.Disabled.Contains(reference));
            enabled = plan.Enabled;
            sb.AppendLine(selected ? "    transport:  proxy" : "    transport:  none (plain UDP)");
        }
        else if (selected)
        {
            sb.AppendLine(WsEndpoint.Of(text, offer, transport) is { } front
                ? $"    websocket:  on -> {front.Display()} ({WsEndpoint.SourceOf(text, offer).ToString().ToLowerInvariant()})"
                : "    websocket:  on, the server offers no front");
        }
        else
        {
            sb.AppendLine("    websocket:  off (plain UDP)");
        }

        var automatic = selection?.Automatic == true;
        sb.AppendLine($"    proxy:      selected={Flag(selected)}, enabled={Flag(enabled)}, active={Flag(active)}, automatic={Flag(automatic)}");
    }
}
