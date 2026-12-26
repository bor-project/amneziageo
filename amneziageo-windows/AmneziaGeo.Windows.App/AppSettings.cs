using System.Linq;
using System.Reflection;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Runtime tuning settings persisted in the state database.
/// </summary>
internal sealed record AppSettings
{
    // Baked from installer.config.json at build time.
    private static readonly string BakedUpdateUrl =
        Assembly.GetExecutingAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "AmneziaGeo.UpdateUrl")?.Value ?? string.Empty;

    // Engine version from git describe on the amneziawg-windows submodule.
    private static readonly string BakedEngineVersion =
        Assembly.GetExecutingAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "AmneziaGeo.EngineVersion")?.Value?.Trim() ?? string.Empty;

    // Build target (win-<arch>-<fdd|scd>) baked at build time; the update check builds the per-build
    // installer name from it.
    private static readonly string BakedBuildTarget =
        Assembly.GetExecutingAssembly()
            .GetCustomAttributes<AssemblyMetadataAttribute>()
            .FirstOrDefault(a => a.Key == "AmneziaGeo.BuildTarget")?.Value?.Trim() ?? string.Empty;

    // The kind of the release baked at build time, empty for a build of no kind.
    private static readonly string BakedKind =
        AmneziaGeo.Decl.UpdateChannels.Of(
            Assembly.GetExecutingAssembly()
                .GetCustomAttributes<AssemblyMetadataAttribute>()
                .FirstOrDefault(a => a.Key == "AmneziaGeo.ReleaseChannel")?.Value,
            string.Empty);

    // The channel of the kind of the release baked at build time; the channel picked by hand wins over it.
    private static readonly string BakedChannel = BakedKind.Length > 0 ? BakedKind : AmneziaGeo.Decl.UpdateChannels.Stable;

    /// <summary>
    /// Engine version baked at build time.
    /// </summary>
    public static string EngineVersion => BakedEngineVersion;

    /// <summary>
    /// Build target (win-<arch>-<fdd|scd>) baked at build time.
    /// </summary>
    public static string BuildTarget => BakedBuildTarget;

    /// <summary>
    /// The kind of the release baked at build time: stable, beta or test; empty for a build of no kind.
    /// </summary>
    public static string ReleaseChannel => BakedKind;

    /// <summary>
    /// Whether the update check offers prereleases.
    /// </summary>
    public bool AllowPrerelease => AmneziaGeo.Decl.UpdateChannels.Prerelease(UpdateChannel);

    /// <summary>
    /// The channel the releases come in; defaults to the baked channel, then the user's pick.
    /// </summary>
    public string UpdateChannel { get; init; } = BakedChannel;

    public bool TestUpdateAvailable { get; init; }

    public string TestUpdateUrl { get; init; } = AmneziaGeo.Decl.TestUpdateFeed.DefaultBaseUrl;

    public string EffectiveUpdateUrl => UpdateChannel == AmneziaGeo.Decl.UpdateChannels.Test
        ? AmneziaGeo.Decl.TestUpdateFeed.Route(TestUpdateUrl).Url
        : UpdateUrl;

    /// <summary>
    /// The source of the releases picked by hand: origin or the address of a server; empty while the servers decide.
    /// </summary>
    public string UpdateSource { get; init; } = string.Empty;

    /// <summary>
    /// Where the installed copy came from.
    /// </summary>
    public AmneziaGeo.Decl.UpdateOrigin UpdateOrigin { get; init; } = AmneziaGeo.Decl.UpdateOrigin.Baked;

    /// <summary>
    /// The source that handed the last setup to the installer, null while none is waiting to run.
    /// </summary>
    public AmneziaGeo.Decl.UpdateOrigin? UpdateHanded { get; init; }

    /// <summary>
    /// Setting key the route lifetime persists under.
    /// </summary>
    public const string RouteTtlKey = AmneziaGeo.Ipc.SettingKeys.RouteTtl;

    /// <summary>
    /// How long a routed destination survives without traffic before its route and filters are reclaimed, in seconds.
    /// </summary>
    public int RouteTtlSeconds { get; init; } = 300;

    /// <summary>
    /// How long a connect attempt waits for a handshake before declaring the server unreachable, in seconds.
    /// </summary>
    public int ConnectTimeoutSeconds { get; init; } = 20;

    /// <summary>
    /// How the resolver behind the tunnel is asked: auto, plain or doh.
    /// </summary>
    public string DnsTransport { get; init; } = AmneziaGeo.Ipc.DnsTransports.Default;

    /// <summary>
    /// How the system is made to reach the name proxy: auto, off or on.
    /// </summary>
    public string LocalDoh { get; init; } = AmneziaGeo.Ipc.LocalDohModes.Default;

    /// <summary>
    /// Handshake age beyond which a connected tunnel is treated as dead (triggering a re-dial), in seconds.
    /// </summary>
    public int DeadThresholdSeconds { get; init; } = 180;

    /// <summary>
    /// Update metadata URL.
    /// </summary>
    public string UpdateUrl { get; init; } = BakedUpdateUrl;

    /// <summary>
    /// Periodic geo-source update check.
    /// </summary>
    public bool GeoAutoCheck { get; init; } = true;

    /// <summary>
    /// How often the periodic geo-source update-check runs, in hours.
    /// </summary>
    public int GeoCheckIntervalHours { get; init; } = 24;

    /// <summary>
    /// Geo address cache validity, in hours.
    /// </summary>
    public int GeoCacheValidityHours { get; init; } = 24;

    /// <summary>
    /// Route all outbound UDP through the tunnel in split mode.
    /// </summary>
    public bool TunnelAllUdp { get; init; }

    /// <summary>
    /// Log verbosity token: error, info, debug, or trace.
    /// </summary>
    public string LogLevel { get; init; } = LogLevelController.DefaultToken;

    /// <summary>
    /// Whether the dedicated routing log is recording.
    /// </summary>
    public bool RouteLog { get; init; }

    /// <summary>
    /// Auto-connect the selected profile on service start (survive a reboot).
    /// </summary>
    public bool SurviveReboot { get; init; }

    /// <summary>
    /// Retry a desired connection at a fixed interval instead of the default backoff.
    /// </summary>
    public bool PeriodicReconnect { get; init; }

    /// <summary>
    /// Interval between periodic auto-reconnect attempts, in seconds.
    /// </summary>
    public int PeriodicReconnectIntervalSeconds { get; init; } = 30;

    /// <summary>
    /// Show tray notifications for connection state changes.
    /// </summary>
    public bool ShowNotifications { get; init; } = true;

    /// <summary>
    /// Whether several tunnels may be up at once.
    /// </summary>
    public bool MultiServer { get; init; }

    /// <summary>
    /// Whether the VPNs of other programs keep their adapters, ranges and servers beside the tunnel.
    /// </summary>
    public bool OtherVpn { get; init; } = true;

    /// <summary>
    /// How often the balancer of the set is looked at again, in seconds.
    /// </summary>
    public int BalanceIntervalSeconds { get; init; } = AmneziaGeo.Ipc.Fleet.BalancePolicy.Default.IntervalSeconds;

    /// <summary>
    /// Silent looks in a row before the balancer hands the pick over.
    /// </summary>
    public int BalanceStrikes { get; init; } = AmneziaGeo.Ipc.Fleet.BalancePolicy.Default.Strikes;

    /// <summary>
    /// Share of the pick's round trip another server answers within to take it, in percent.
    /// </summary>
    public int BalanceMarginPercent { get; init; } = AmneziaGeo.Ipc.Fleet.BalancePolicy.Default.MarginPercent;

    /// <summary>
    /// Re-read subscriptions on a timer.
    /// </summary>
    public bool SubscriptionAutoRefresh { get; init; } = true;

    /// <summary>
    /// How often subscriptions are re-read when the panel names no interval of its own, in hours.
    /// </summary>
    public int SubscriptionRefreshIntervalHours { get; init; } = 12;

    /// <summary>
    /// Whether the local proxy listens.
    /// </summary>
    public bool ProxyEnabled { get; init; }

    /// <summary>
    /// SOCKS5 port of the local proxy.
    /// </summary>
    public int ProxySocksPort { get; init; } = LocalProxyOptions.DefaultSocksPort;

    /// <summary>
    /// HTTP port of the local proxy.
    /// </summary>
    public int ProxyHttpPort { get; init; } = LocalProxyOptions.DefaultHttpPort;

    /// <summary>
    /// Whether the local proxy admits a client without an account.
    /// </summary>
    public bool ProxyAnonymous { get; init; }

    /// <summary>
    /// Accounts the local proxy admits clients under, one "user:password" per line.
    /// </summary>
    public string ProxyCredentials { get; init; } = string.Empty;

    /// <summary>
    /// How the tunnel reaches other devices: lan, wifi, or both.
    /// </summary>
    public string ShareMode { get; init; } = AmneziaGeo.Ipc.ShareModes.Default;

    /// <summary>
    /// Whether a wired subnet is asked for.
    /// </summary>
    public bool ShareEthernet { get; init; }

    /// <summary>
    /// Network name of the access point.
    /// </summary>
    public string HotspotSsid { get; init; } = string.Empty;

    /// <summary>
    /// Password of the access point.
    /// </summary>
    public string HotspotPassword { get; init; } = string.Empty;

    /// <summary>
    /// Band the access point asks for: auto, 2.4, or 5.
    /// </summary>
    public string HotspotBand { get; init; } = AmneziaGeo.Ipc.HotspotBands.Auto;

    internal AmneziaGeo.Ipc.Fleet.BalancePolicy Balance()
    {
        return new AmneziaGeo.Ipc.Fleet.BalancePolicy(BalanceIntervalSeconds, BalanceStrikes, BalanceMarginPercent);
    }

    /// <summary>
    /// The access point as the agent takes it; it stands on its own switch, apart from the proxy.
    /// </summary>
    public AmneziaGeo.Ipc.HotspotOptions Hotspot()
    {
        return new AmneziaGeo.Ipc.HotspotOptions
        {
            Enabled = AmneziaGeo.Ipc.ShareModes.CarriesWifi(ShareMode),
            Ssid = HotspotSsid,
            Password = HotspotPassword,
            Band = HotspotBand,
        };
    }

    /// <summary>
    /// The local proxy as the listener takes it.
    /// </summary>
    public LocalProxyOptions Proxy()
    {
        return new LocalProxyOptions
        {
            Enabled = ProxyEnabled,
            SocksPort = ProxySocksPort,
            HttpPort = ProxyHttpPort,
            AllowAnonymous = ProxyAnonymous,
            Credentials = ProxyCredentials,
        };
    }
}
