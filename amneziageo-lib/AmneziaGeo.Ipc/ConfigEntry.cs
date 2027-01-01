using System.Text.Json.Serialization;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// A configuration and its current connection status, as seen by the agent.
/// </summary>
public sealed record ConfigEntry(
    string Name,
    string Endpoint,
    bool GeoSplit,
    string Status,
    IReadOnlyList<string> Rules,
    bool WebSocket = false,
    string Dns = "",
    string Exclusions = "",
    int Mtu = 0,
    bool UseIpv6 = false,
    // Seconds since the peer's last handshake on the running tunnel, in 30-second steps so a snapshot is not
    // pushed every second; -1 for every config that is not running.
    int HandshakeAgeSeconds = -1,
    // Peer throughput over the last agent poll and how often the session is re-established; zero on every
    // config that is not running.
    long RxBitsPerSecond = 0,
    long TxBitsPerSecond = 0,
    int HandshakesPerMinute = 0,
    // Share of its latest echoes the running tunnel lost since its link last came back; unknown on every config that is
    // not running, and on one whose probe has found nothing inside the tunnel to answer it.
    int LossPercent = LinkHealth.LossUnknown,
    // Round trip to the far end of the running tunnel, the best of its latest echoes; -1 on every config that is not
    // running and until the first echo comes back.
    int RttMs = -1,
    // Subscription the configuration came in with; empty when it came from anywhere else.
    string Subscription = "",
    // Whether the subscription stopped carrying it. Such a config is never removed on its own.
    bool SubscriptionGone = false,
    // MTU the config text declares; zero when it names none. The stored Mtu above wins over it.
    int ConfigMtu = 0,
    // How the MTU is picked: the link, the config text, or the stored size.
    MtuMode MtuMode = MtuMode.Auto,
    // Size the mode settles on, so the interface shows what the tunnel comes up with rather than guessing.
    int ResolvedMtu = 0,
    // Whether the session decides every connection on its own instead of leaving it all to the route table.
    bool UseRouter = true,
    // Whether the machine answers what arrives from the tunnel, and whether the whole tunnel network may reach it.
    bool AllowInbound = false,
    bool InboundNetwork = false,
    // Interface addresses the config declares, joined by commas.
    string Address = "",
    // Websocket front the tunnel is carried to, as host and port: the one the server offers, else the one the
    // config names, else the one of the settings; empty when a server of ours offers none.
    string WebSocketFront = "",
    // Whether the config takes the routing list.
    bool UseRouting = true,
    // Websocket front of the settings, and whether the tunnel takes it: neither the server nor the config names one.
    string WebSocketHost = "",
    int WebSocketPort = 0,
    bool WebSocketManual = false,
    // Whether the subscription the config belongs to holds another revision than the one read last.
    bool SubscriptionStale = false,
    // Whether the running tunnel keeps re-establishing its session while nothing comes back through it.
    bool LinkChurning = false,
    // Longest run of those echoes lost one after another; 0 on every config that is not running.
    int LossStreak = 0,
    // Whether the config takes the signal of its server to disconnect, and whether its server leaves that choice to
    // the device.
    bool AllowSignal = true,
    bool SignalOffered = false,
    // Whether a tunnel that has stood is taken down by nothing but the user.
    bool HoldTraffic = true,
    // What the names that go through the VPN are asked of, the servers of its own, the servers the choice settles on
    // as the interface shows them, whether it settles on the network of the device, the resolver the server offers
    // inside the tunnel, empty where it offers none, and what the default choice settles on.
    VpnDnsMode VpnDnsMode = VpnDnsMode.Default,
    string VpnDns = "",
    string VpnDnsShown = "",
    bool VpnDnsNetwork = false,
    string ServerDns = "",
    string DefaultDns = "",
    bool DefaultDnsNetwork = false,
    // Whether its server allows none but its own routing lists, which keeps the config on the routing list.
    bool ServerListsOnly = false,
    // Whether a server of ours answered for the config.
    bool ServerOurs = false,
    // Why the server of the config keeps the subscription of the config off, and what the fault is about; empty while
    // it does not.
    string SubscriptionFault = "",
    string SubscriptionDetail = "",
    ProxyReference? TransportProxy = null,
    bool TransportProxyChosen = false,
    RunningTransportProxy? RunningTransport = null, bool TransportProxyEnabled = true,
    int ServicesPort = 0, int DefaultServicesPort = 0, Ipv6Mode? Ipv6Mode = null, bool? Ipv6Available = null, ConfigurationUpdate? Update = null, bool TransportProxyAutomatic = false,
    ProxyFailoverPlan? TransportProxyPlan = null, bool IsXray = false, ProfileChoice LockedSettings = ProfileChoice.None,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? SubscriptionOfferedRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] XrayTunOptions? XrayTun = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] VpnPriorityEntry? ActiveVpnNode = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool ServerFakeDns = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? ServerRouteRevision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ConfigPolicy? Policy = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] bool VpnNodeFallback = false,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)] long VpnCatalogVersion = 0);

/// <summary>
/// Terms both sides read the handshake age by.
/// </summary>
public static class HandshakeAge
{
    /// <summary>
    /// Step the age is reported in.
    /// </summary>
    public const int StepSeconds = 30;

    /// <summary>
    /// Age at which the side that opened the session opens a new one with its next packet, unless the config names
    /// another.
    /// </summary>
    public const int RekeySeconds = 120;

    /// <summary>
    /// Age beyond which the peer counts as gone. A keepalive refreshes the handshake only once the session
    /// reaches its own 180-second limit, so a live tunnel climbs to 180 every cycle; the reporting step and the
    /// interval add another minute on top of that.
    /// </summary>
    public const int SilentSeconds = 300;

    /// <summary>
    /// Rounds an age down to the reporting step; a negative age stays unknown.
    /// </summary>
    public static int Step(long seconds)
    {
        return seconds < 0 ? -1 : (int)(seconds / StepSeconds * StepSeconds);
    }

    /// <summary>
    /// Whether the session is past the rekey age while an engine whose clock skipped the sleep counts it younger.
    /// </summary>
    public static bool OutlivedBySleep(long ageSeconds, long sleptMs, int rekeySeconds = RekeySeconds)
    {
        var rekey = rekeySeconds > 0 ? rekeySeconds : RekeySeconds;
        return ageSeconds >= rekey && ageSeconds - sleptMs / 1000 < rekey;
    }
}
