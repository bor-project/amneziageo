using System.Text.Json.Serialization;
using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Ipc;

/// <summary>
/// A full picture of the agent's configurations, routing lists, and their statuses.
/// </summary>
public sealed record StatusSnapshot(
    string AgentVersion,
    string? BoundTarget,
    IReadOnlyList<ConfigEntry> Configs,
    IReadOnlyList<RoutingListEntry>? RoutingLists = null,
    bool Active = true,
    string BoundStatus = ConnectionStatus.Disconnected,
    bool RestartRequired = false,
    string? SelectedTarget = null,
    // Routing list selected for SelectedTarget.
    long? SelectedRoutingList = null,
    IReadOnlyList<SourceEntry>? Sources = null,
    string UpdateUrl = "",
    bool UpdateAvailable = false,
    string UpdateVersion = "",
    string UpdateSetupUrl = "",
    string UpdateDescription = "",
    bool GeoAutoCheck = true,
    int GeoCheckIntervalHours = 24,
    // How long the materialized geo address cache stays current before a background refresh.
    int GeoCacheValidityHours = 24,
    bool ConnectFailed = false,
    // AmneziaWG engine version (git describe of the bundled submodule). Authoritative engine version.
    // Empty when the build could not resolve it.
    string EngineVersion = "",
    // When set, all UDP is routed through the tunnel while in split mode.
    bool TunnelAllUdp = false,
    // Current log verbosity token: "error" (default), "warning", "info", "debug", or "trace".
    string LogLevel = "error",
    // Whether the dedicated routing log (routes.log) is currently recording.
    bool RouteLog = false,
    // Structured connect-failure reason (ConnectFailureReason name); empty unless the last connect failed.
    string ConnectFailReason = "",
    // Short cause label for the failed connect (e.g. sc error name); never secrets.
    string ConnectFailDetail = "",
    // Transient-failure retry count for the current dial; 0 when not retrying.
    int RetryAttempt = 0,
    // Auto-connect the selected config on service start (survive a reboot).
    bool SurviveReboot = false,
    // Retry a desired connection at a fixed interval instead of the default backoff.
    bool PeriodicReconnect = false,
    // Interval between periodic auto-reconnect attempts, in seconds.
    int PeriodicReconnectIntervalSeconds = 30,
    // Idle window a routed destination survives before its route and filters are reclaimed, in seconds.
    int RouteTtlSeconds = 300,
    // Show tray notifications for connection state changes.
    bool ShowNotifications = true,
    // Whether the update check offers prereleases (user-toggleable, defaults to the baked channel).
    bool AllowPrerelease = false,
    // Published SHA-256 of the setup for the current build target; empty on a legacy manifest.
    string UpdateSetupSha256 = "",
    // Whether a setup download is in progress.
    bool UpdateDownloading = false,
    // Whether the setup for the available version is downloaded and ready to install.
    bool UpdateDownloaded = false,
    // Setup download progress in percent (0..100).
    int UpdateDownloadPercent = 0,
    // Full path of the downloaded setup, set when UpdateDownloaded is true.
    string UpdateSetupPath = "",
    // Whether the last disconnect failed to complete (the service refused to stop); the connected state is kept.
    bool DisconnectFailed = false,
    // Short cause label for the failed disconnect (service state); never secrets.
    string DisconnectFailDetail = "",
    // Whether the last setup download failed; its rising edge fires a tray warning balloon, cleared on the next start.
    bool UpdateDownloadFailed = false,
    // Whether a running setup download has been asked to cancel; the UI that owns the byte-pump aborts it.
    bool UpdateCancelRequested = false,
    // Whether a manual update check (tray/console "Check for updates") is currently running.
    bool UpdateChecking = false,
    // Whether the last manual update check failed to complete (server unreachable or unreadable metadata).
    bool UpdateCheckFailed = false,
    // Monotonic counter bumped when a geo-source refresh actually changed the local bases; a rise drives the tray balloon.
    int GeoUpdatedTick = 0,
    // Build target (win-<arch> for self-contained, win-<arch>-fdd for framework-dependent) baked at build time; drives the About build-type row.
    string BuildTarget = "",
    // Whether the downloaded update is being installed.
    bool UpdateInstalling = false,
    // Whether the system runs this application as its always-on VPN. Only a running Android tunnel can be asked,
    // so it stays false while the tunnel is down.
    bool AlwaysOn = false,
    // Whether always-on also blocks what would leave outside the tunnel.
    bool AlwaysOnLockdown = false,
    // Whether the local proxy listens on its ports.
    bool ProxyEnabled = false,
    // SOCKS5 port of the local proxy; the v2ray family looks for it here.
    int ProxySocksPort = 10808,
    // HTTP port of the local proxy.
    int ProxyHttpPort = 10809,
    // Whether the local proxy admits a client without an account.
    bool ProxyAnonymous = false,
    // Accounts the local proxy admits clients under, one "user:password" per line.
    string ProxyCredentials = "",
    // Whether the listener is up; false while enabled means it could not bind.
    bool ProxyRunning = false,
    // Why the local proxy is not listening; empty while it holds.
    string ProxyError = "",
    // Addresses other machines reach the proxy at, the ones on a routed link first; empty while it is not listening.
    IReadOnlyList<string>? ProxyAddresses = null,
    // What the network of each of those addresses is, in the same order; empty where the agent does not tell.
    IReadOnlyList<string>? ProxyPlaces = null,
    // Clients holding a connection to the local proxy right now.
    IReadOnlyList<ProxyClientEntry>? ProxyClients = null,
    // Whether names on this machine are resolved past the tunnel's name proxy.
    bool DnsUnreachable = false,
    // How the tunnel reaches other devices: lan, wifi, or both.
    string ShareMode = ShareModes.Default,
    // Whether a wired subnet is asked for; the gateway behind it is not built yet.
    bool ShareEthernet = false,
    // Whether this machine can raise an access point.
    bool HotspotSupported = false,
    // Why it cannot (HotspotReasons token); empty while it can.
    string HotspotReason = HotspotReasons.Ready,
    // Whether the access point is up.
    bool HotspotRunning = false,
    // Why the access point is down; empty while it holds.
    string HotspotError = "",
    // Network name of the access point.
    string HotspotSsid = "",
    // Password of the access point.
    string HotspotPassword = "",
    // Band asked for: auto, 2.4, or 5.
    string HotspotBand = HotspotBands.Auto,
    // Whether the access point keeps its name out of the beacon.
    bool HotspotHidden = false,
    // Band the access point took; differs from the one asked for when the adapter already holds a channel.
    string HotspotBandActual = "",
    // Devices on the access point right now.
    int HotspotClients = 0,
    // How many devices the access point admits.
    int HotspotMaxClients = 0,
    // Whether subscriptions are re-read on a timer.
    bool SubscriptionAutoRefresh = true,
    // How often subscriptions are re-read when the panel names no interval of its own, in hours.
    int SubscriptionRefreshIntervalHours = 12,
    // Whether several tunnels may be up at once.
    bool MultiServer = false,
    // What the mode holds while several tunnels may be up: every server, its role and what it carries. Null on a
    // machine that keeps one tunnel.
    FleetSnapshot? Fleet = null,
    // The transport the resolver behind the tunnel is reached over, and why that one; empty while no tunnel
    // holds this machine's lookups.
    string NameTransport = "",

    /// <summary>
    /// What the system reaches the name proxy by, empty while it reaches it on plain 53.
    /// </summary>
    string SystemNames = "",

    /// <summary>
    /// The transport chosen for the resolver behind the tunnel, empty where the platform takes no such choice.
    /// </summary>
    string DnsTransport = "",

    /// <summary>
    /// The local DoH mode chosen, empty where the platform takes no such choice.
    /// </summary>
    string LocalDoh = "",

    /// <summary>
    /// The setup the release publishes for this build target, with the patch beside it; null where the release names
    /// none.
    /// </summary>
    AmneziaGeo.Decl.UpdateAsset? UpdateSetupAsset = null,

    /// <summary>
    /// Whether the agent dials a dropped or failed connection again whatever <c>PeriodicReconnect</c> says, which
    /// then only sets the longest pause between the attempts.
    /// </summary>
    bool ReconnectAlways = false,

    /// <summary>
    /// How much the notification of the tunnel says, full or brief; empty where the platform shows none.
    /// </summary>
    string TunnelNotice = "",

    /// <summary>
    /// Whether the VPNs of other programs keep their adapters, ranges and servers beside the tunnel, on or off; empty
    /// where the platform takes no such choice.
    /// </summary>
    string OtherVpn = "",

    /// <summary>
    /// The configuration standing up whose server allows none but its own routing lists, empty while none does.
    /// </summary>
    string ServerListsOf = "",

    /// <summary>
    /// The routing lists of that server the device holds; the list in use is one of them.
    /// </summary>
    IReadOnlyList<long>? ServerLists = null,

    /// <summary>
    /// The programs the device found for each app:&lt;name&gt; of the routing lists, as app rule values; a name the
    /// device was never searched for is missing, one it found nothing for stands for none.
    /// </summary>
    IReadOnlyDictionary<string, IReadOnlyList<string>>? FoundApps = null,

    /// <summary>
    /// Entries a list that carries only what it names holds in the route table before the relay decides; 0 where the
    /// platform takes no such threshold.
    /// </summary>
    int SplitRouteLimit = 0,

    /// <summary>
    /// The channel the releases come in: stable, beta or test; empty where the platform takes no such choice.
    /// </summary>
    string UpdateChannel = "",

    /// <summary>
    /// The kind of the installed build: stable, beta or test; empty for a build of no kind.
    /// </summary>
    string ReleaseChannel = "",

    /// <summary>
    /// The sources the releases can be taken from, the one the installed copy came from first; null where the platform
    /// takes no such choice.
    /// </summary>
    IReadOnlyList<AmneziaGeo.Decl.UpdateSourceEntry>? UpdateSources = null,

    /// <summary>
    /// The key of the source the check reads.
    /// </summary>
    string UpdateSource = "",

    /// <summary>
    /// What kept the last check of a server from a release, as a message of the agent; empty while it went through.
    /// </summary>
    string UpdateSourceError = "",

    /// <summary>
    /// When that began, in milliseconds of the Unix time; a new failure starts it again.
    /// </summary>
    long UpdateSourceErrorSince = 0,

    /// <summary>
    /// The SHA-256 of the certificate the server of the setup answers under, empty where the machine proves it.
    /// </summary>
    string UpdateSetupPin = "",
    IReadOnlyList<AmneziaGeo.Decl.TransportProxySummary>? TransportProxies = null,
    bool TestUpdateAvailable = false,
    string TestUpdateUrl = "",
    string? DnsFailureReason = null,
    string? DnsConflictProcess = null,
    DialPathIssue RetryPathIssue = DialPathIssue.None,
    string? RetryPathTarget = null,
    ProtectionIssue ProtectionIssue = ProtectionIssue.None,
    string? ProtectionProduct = null,
    string? ProtectionTarget = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] ProbeOffer? ProbeOffer = null)
{
    /// <summary>
    /// The completion time of the last Windows update check, in monotonic clock ticks.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public long? UpdateCheckCompleted { get; init; }
    /// <summary>
    /// Whether the agent accepts journal waits on the dedicated pipe.
    /// </summary>
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsLogFollow { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool SupportsXray { get; init; }

    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)]
    public int? SubscriptionStamp { get; init; }
}
