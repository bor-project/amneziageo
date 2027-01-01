using System.Globalization;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// Linux agent core: owns the library, projects status snapshots, and executes the commands the UI sends.
/// </summary>
internal sealed partial class LinuxAgent : IDisposable
{
    private const string LogLevelKey = "log-level";
    private const string RouteLogKey = "route-log";
    private const string SurviveRebootKey = "survive-reboot";
    private const string PeriodicReconnectKey = "periodic-reconnect-enabled";
    private const string ReconnectIntervalKey = "periodic-reconnect-interval-seconds";
    private const string RouteTtlKey = SettingKeys.RouteTtl;
    private const string GeoAutoCheckKey = "geo-auto-check";
    private const string GeoIntervalKey = "geo-check-interval-hours";
    private const string SubscriptionAutoRefreshKey = SettingKeys.SubscriptionAutoRefresh;
    private const string SubscriptionIntervalKey = SettingKeys.SubscriptionRefreshInterval;
    private const int SupervisorTickSeconds = 5;

    // How long the connect itself waits for the peer's first answer, and how long the supervisor waits after it.
    private const int HandshakeGraceSeconds = 3;
    private const int HandshakeWaitSeconds = 30;

    private const int DefaultSubscriptionIntervalHours = 12;

    // Supervisor ticks between two readings of what the wireless adapter can do.
    private const int MinGeoIntervalHours = 1;
    private const int MaxGeoIntervalHours = 24 * 7;

    // Leaves the start-up rush to the tunnel before the first check goes out.
    private static readonly TimeSpan _geoInitialDelay = TimeSpan.FromMinutes(2);

    private readonly SqliteStateStore _store;
    private readonly LinuxGeoFileStore _geoFiles;
    private readonly GeoConfigurator _geo;
    private readonly GeoFileUpdater _geoUpdater;
    private readonly GeoUpdateChecker _geoChecker;
    private readonly DiagnosticsBundle _diagnostics;
    private readonly GeoHttp _geoHttp;
    private readonly HttpClient _httpClient = new();
    private readonly TunnelController _tunnel;
    private readonly BundleCommands _bundles;
    private readonly LinuxUpdater _updater;
    private readonly AgentLog _log;
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly ConnectionPreparation _connectionPreparation = new();
    private CancellationTokenSource? _queuedDial;
    private readonly ConnectionPreparation _retryPathPreparation = new();
    private readonly Lock _retryPathGate = new();
    private readonly DeadlineSignal _retryPathWake = new();
    private RetryPathSelection? _retryPathSelection;
    private long _retryPathRevision;
    private volatile Task _connectWork = Task.CompletedTask;
    private readonly DeadlineSignal _supervisorWake = new();
    private readonly DeadlineSignal _installWake = new();
    private int _installObserved;
    private readonly DeadlineSignal _geoWake = new();
    private readonly Lock _geoScheduleGate = new();
    private (bool Enabled, bool Running, int Interval) _geoSchedule;

    // One download of rule databases at a time among those that do not hold the gate of the commands.
    private readonly SemaphoreSlim _sourcesGate = new(1, 1);

    // One search of the programs of the machine at a time.
    private readonly SemaphoreSlim _finding = new(1, 1);
    private readonly HashSet<string> _updatingSources = new(StringComparer.Ordinal);
    private readonly Dictionary<string, string?> _sourceErrors = new(StringComparer.Ordinal);

    // Per-source download volume while a base is being fetched.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, GeoDownload> _sourceProgress = new(StringComparer.Ordinal);
    private readonly LocalProxyServer _proxy;
    private readonly LinuxHotspot _hotspot;
    private readonly ServerOffers _offers;

    private LocalProxyOptions _proxyOptions = new();
    private HotspotOptions _hotspotOptions = new();
    private string _shareMode = ShareModes.Default;
    private bool _shareEthernet;

    private string? _selectedTarget;
    private string? _boundTarget;
    private readonly VpnHandoff _handoff;
    private (Guid Issuer, Guid Subscription)? _awaitingBackup;
    private readonly StoreLibrary _subscriptionLibrary;
    private readonly PersonalReconnect _personalReconnect;
    private VpnPriorityEntry? _activeVpnNode;
    private string? ActiveVpnId => _activeVpnNode?.Id;
    private string? _failedVpn;
    private string _boundStatus = ConnectionStatus.Disconnected;

    private string _logLevel = "error";
    private bool _routeLog;
    private bool _surviveReboot;
    private bool _periodicReconnect;
    private int _reconnectIntervalSeconds = 30;
    private int _routeTtlSeconds = TunnelOptions.DefaultRouteTtlSeconds;
    private string _dnsTransport = DnsTransports.Default;
    private bool _geoAutoCheck = true;
    private int _geoCheckIntervalHours = 24;
    private readonly DeadlineSignal _subscriptionWake = new();
    private readonly LinkedChangeMonitor _linkedChanges = new();
    private readonly AsyncLocal<bool> _refreshingSubscriptions = new();
    private volatile bool _subscriptionAutoRefresh = true;
    private int _subscriptionIntervalHours = DefaultSubscriptionIntervalHours;
    private bool _desiredConnected;
    private volatile int _retryAttempt;
    private volatile RetryPathReport? _retryPathReport;
    private int _handshakeAge = -1;
    private readonly LinkMeter _meter = new();
    private LinkReading _link = LinkReading.Empty;

    // Echoes inside the tunnel: the only thing that says what it loses, the peer counters keeping no trace of a
    // packet that never arrived.
    private LinkLossProbe? _loss;
    private CancellationTokenSource? _lossRun;

    // The ladder a link that has stopped carrying is repaired by. The rungs below the reconnect leave the
    // session, its routes and its resolver standing.
    private static readonly RecoveryStep[] _ladder = [RecoveryStep.Rebind, RecoveryStep.Resolve, RecoveryStep.Restart];
    private readonly LinkRecovery _recovery = new(_ladder);

    // Whether the tunnel is taken down by the user alone, and whether it stands held while it carries nothing.
    private readonly LeakHold _hold = new();
    private bool _heldUnanswered;

    // What the session went through since it came up, for the diagnostics archive.
    private readonly SessionMarks _session = new();
    private long _lastRxBytes = -1;
    private long _lastTxBytes = -1;
    private bool _gaveUpLogged;
    private IReadOnlyList<System.Net.IPEndPoint> _bases = [];
    private bool _causeTold;
    private DateTimeOffset _linkLoggedAt;
    private bool _churnLogged;
    private DateTime _nextRetryUtc = DateTime.MinValue;
    private DateTime _handshakeDueUtc = DateTime.MaxValue;
    private bool _connectFailed;
    private bool _restartRequired;
    private string _connectFailReason = string.Empty;
    private string _connectFailDetail = string.Empty;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public LinuxAgent(AgentLog log, string enginePath, string interfaceName)
    {
        _log = log;
        _store = new SqliteStateStore(AgentPaths.StateDb, legacyIpv6Auto: true);
        _subscriptionLibrary = new StoreLibrary(this);
        _personalReconnect = new PersonalReconnect(_store, _subscriptionLibrary);
        _geoFiles = new LinuxGeoFileStore(AgentPaths.GeoDirectory);
        _geoHttp = new GeoHttp(_httpClient, NullLogger<GeoHttp>.Instance);
        _geoUpdater = new GeoFileUpdater(_store, _geoHttp, _geoFiles);
        _geoChecker = new GeoUpdateChecker(_store, _geoHttp, _geoFiles);
        _diagnostics = new DiagnosticsBundle(_store, log.Store);
        _geo = new GeoConfigurator(_store, _geoFiles);
        _handoff = new VpnHandoff(log, interfaceName);
        _tunnel = new TunnelController(enginePath, interfaceName, log)
        {
            ServerAskedDown = ServerAskedDownAsync,
            ServerRoutingChanged = ServerRoutingChangedAsync,
            FrontGone = FrontGoneAsync,
            DnsChanged = PushAsync,
        };
        _bundles = new BundleCommands(_store, _geo);
        _updater = new LinuxUpdater(_httpClient, log, PushAsync, _store, UpdateServersAsync);
        _proxy = new LocalProxyServer(new DirectProxyOutbound(), line => _log.Info("proxy", line));
        _hotspot = new LinuxHotspot(log, interfaceName);
        _offers = new ServerOffers(
            _store,
            OfferNote,
            geo: _geo,
            fetch: FetchOffered,
            take: TakeLater,
            carried: Carries,
            dialed: (config, _) => Task.FromResult(Carries(config) ? _tunnel.EndpointAddress : null),
            insidePath: (config, address, ct) => Carries(config) ? _tunnel.CanReachInsideAsync(address, ct) : Task.FromResult(false),
            askConfined: (config, point, ct) => Carries(config) ? _tunnel.AskInsideAsync(point, ct) : Task.FromResult(new HelloReply(null, false)));
        _offers.Received += OnVpnOfferReceived;
        _offers.VpnCatalogUpdated += OnVpnCatalogUpdated;
        _offers.SubscriptionUpdateNeeded += OnSubscriptionUpdateNeeded;
        _offers.RoutesChanged += name =>
        {
            if (Carries(name))
            {
                _restartRequired = true;
            }
        };
    }

    // Whether the tunnel of a config is up now: the hello then goes inside it.
    private bool OnOriginal => ActiveVpnId is null or LinkedVpn.Original;

    private bool Carries(string config) =>
        OnOriginal && _tunnel.Running && _boundStatus == ConnectionStatus.Connected && string.Equals(_boundTarget, config, StringComparison.Ordinal);

    /// <summary>
    /// Raised when the state changed and the connected clients need a fresh snapshot.
    /// </summary>
    public event Func<CancellationToken, Task>? StateChanged;

    /// <summary>
    /// Opens the library, seeds the default geo sources, and restores the saved settings.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct)
    {
        await _handoff.EndAsync(startup: true).ConfigureAwait(false);
        await _store.InitializeAsync(ct).ConfigureAwait(false);
        await GeoDefaults.SeedAsync(_store, _geoFiles, null, ct).ConfigureAwait(false);
        await _geo.RematerializeIfStaleAsync(ct).ConfigureAwait(false);

        var settings = await _store.GetSettingsAsync(ct).ConfigureAwait(false);
        _selectedTarget = settings.TryGetValue(StateKeys.SelectedTarget, out var target) && target.Length > 0 ? target : null;
        _logLevel = settings.TryGetValue(LogLevelKey, out var level) ? KnownLogLevel(level) : "error";
        _routeLog = settings.TryGetValue(RouteLogKey, out var route) && IsOn(route);
        _surviveReboot = settings.TryGetValue(SurviveRebootKey, out var survive) && IsOn(survive);
        _periodicReconnect = !settings.TryGetValue(PeriodicReconnectKey, out var periodic) || IsOn(periodic);
        _reconnectIntervalSeconds = ReconnectInterval(settings.TryGetValue(ReconnectIntervalKey, out var interval) ? interval : null);
        _routeTtlSeconds = settings.TryGetValue(RouteTtlKey, out var ttl) && SettingKeys.TryParseRouteTtl(ttl, out var seconds) ? seconds : TunnelOptions.DefaultRouteTtlSeconds;
        _dnsTransport = DnsTransports.Of(settings.TryGetValue(SettingKeys.DnsTransport, out var names) ? names : null);
        _geoAutoCheck = !settings.TryGetValue(GeoAutoCheckKey, out var geoAuto) || IsOn(geoAuto);
        _geoCheckIntervalHours = GeoInterval(settings.TryGetValue(GeoIntervalKey, out var geoInterval) ? geoInterval : null);
        _subscriptionAutoRefresh = !settings.TryGetValue(SubscriptionAutoRefreshKey, out var subAuto) || IsOn(subAuto);
        _subscriptionIntervalHours = SubscriptionInterval(settings.TryGetValue(SubscriptionIntervalKey, out var subInterval) ? subInterval : null);
        _proxyOptions = ReadProxyOptions(settings);
        _proxy.Apply(_proxyOptions);
        _shareMode = ShareModes.Of(settings.TryGetValue(SettingKeys.ShareMode, out var share) ? share : null);
        _shareEthernet = settings.TryGetValue(SettingKeys.ShareEthernet, out var wired) && IsOn(wired);
        _hotspotOptions = HotspotOptions.Read(settings);
        await _hotspot.ProbeAsync(ct).ConfigureAwait(false);
        await _hotspot.ApplyAsync(_hotspotOptions, ct).ConfigureAwait(false);
        _log.SetCaptureLevel(_logLevel);
        _log.SetRouteLog(_routeLog);
        _updater.CollectInstallResult();
        await _updater.LoadAsync(settings, ct).ConfigureAwait(false);
        _log.Info("agent", $"library {AgentPaths.Root}, target '{_selectedTarget ?? "(none)"}'");
        await BootUnit.SyncAsync(_surviveReboot, _log, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Connects at start when the tunnel is set to survive a reboot, then keeps it up and the rule databases current.
    /// </summary>
    public async Task RunSupervisorAsync(CancellationToken ct)
    {
        if (_surviveReboot && _selectedTarget is { Length: > 0 })
        {
            _log.Info("agent", $"auto-connect on start: {_selectedTarget}");
            var ack = await DispatchAsync(new IpcCommand(IpcContract.OpSetConnection, ["connect"]), ct).ConfigureAwait(false);
            if (!ack.Ok)
            {
                _log.Warn("agent", $"auto-connect failed: {ack.Message}");
            }
        }

        var supervision = SuperviseLoopAsync(ct);
        var installation = WatchInstallationAsync(ct);
        var retries = ProbeRetryPathLoopAsync(ct);
        var geoUpdates = CheckGeoUpdatesAsync(ct);
        var scheduled = RefreshSubscriptionsAsync(ct);
        var changes = WatchLinkedChangesAsync(ct);
        var pruning = PruneLogsAsync(ct);
        var hotspot = _hotspot.WatchAsync(WatchHotspotAsync, ct);
        await Task.WhenAll(supervision, installation, retries, geoUpdates, scheduled, changes, pruning, hotspot).ConfigureAwait(false);
    }

    private async Task PruneLogsAsync(CancellationToken ct)
    {
        var signal = Channel.CreateBounded<byte>(1);
        var counts = new Dictionary<string, int>(StringComparer.Ordinal);
        var gate = new Lock();
        _log.Appended += Accumulate;
        try
        {
            await LogRetention.RunAsync(signal.Reader, Prune, TimeProvider.System, ct).ConfigureAwait(false);
        }
        finally
        {
            _log.Appended -= Accumulate;
        }

        void Accumulate(string table, int count)
        {
            lock (gate)
            {
                var total = counts.GetValueOrDefault(table) + count;
                var threshold = table is SqliteLogStore.ChecksTable or SqliteLogStore.ProbeTable ? 10 : 1024;
                counts[table] = total >= threshold ? 0 : total;
                if (total >= threshold)
                {
                    signal.Writer.TryWrite(0);
                }
            }
        }

        async Task<bool> Prune(CancellationToken token)
        {
            lock (gate)
            {
                counts.Clear();
            }

            try
            {
                var pruned = await _log.PruneAsync(token).ConfigureAwait(false);
                if (pruned.Total > 0)
                {
                    _log.Debug("agent", $"dropped the oldest {pruned.Agent} log entries, {pruned.Dns} resolver entries and {pruned.Routes} routing entries past the retention limit");
                }

                return true;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                var logger = new AgentLogger<LinuxAgent>(_log, "agent");
                logger.LogWarning(ex, "Old log entries could not be removed");
                return false;
            }
        }
    }

    private Task WatchHotspotAsync(bool probe, CancellationToken ct)
    {
        return GatedAsync(() => RefreshHotspotAsync(probe, ct), ct);
    }

    private async Task RefreshHotspotAsync(bool probe, CancellationToken ct)
    {
        var before = HotspotState();
        if (probe)
        {
            await _hotspot.ProbeAsync(ct).ConfigureAwait(false);
            if (!_hotspot.Supported && _hotspot.Running)
            {
                await _hotspot.StopAsync(ct).ConfigureAwait(false);
            }
            else if (_hotspot.Supported && _hotspotOptions.Wanted && !_hotspot.Running)
            {
                await _hotspot.ApplyAsync(_hotspotOptions, ct).ConfigureAwait(false);
            }
        }

        await _hotspot.RefreshAsync(ct).ConfigureAwait(false);
        if (before != HotspotState())
        {
            await PushAsync(ct).ConfigureAwait(false);
        }
    }

    private (bool Supported, bool Running, string Reason, string Error, int Clients, string Band) HotspotState() =>
        (_hotspot.Supported, _hotspot.Running, _hotspot.Reason, _hotspot.Error, _hotspot.Clients, _hotspot.BandActual);

    private async Task SuperviseLoopAsync(CancellationToken ct)
    {
        var nextSample = DateTime.UtcNow;
        var reset = true;
        while (!ct.IsCancellationRequested)
        {
            var due = NextSupervision(nextSample);
            if (due is null)
            {
                if (reset && _connectWork.IsCompleted)
                {
                    await SuperviseAsync(ct).ConfigureAwait(false);
                    reset = false;
                }

                await _supervisorWake.WaitAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                continue;
            }

            var remaining = due.Value - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero && await _supervisorWake.WaitAsync(remaining, ct).ConfigureAwait(false))
            {
                continue;
            }

            await SuperviseAsync(ct).ConfigureAwait(false);
            nextSample = DateTime.UtcNow.AddSeconds(SupervisorTickSeconds);
            reset = true;
        }
    }

    private DateTime? NextSupervision(DateTime nextSample)
    {
        if (!_connectWork.IsCompleted)
        {
            return null;
        }

        if (_tunnel.Running || _desiredConnected && _boundStatus is ConnectionStatus.Connected or ConnectionStatus.Connecting)
        {
            return nextSample;
        }

        return CanRedial() ? _nextRetryUtc : null;
    }

    private bool CanRedial() =>
        _desiredConnected && !_tunnel.Running && (_periodicReconnect || _hold.Active)
            && !(_connectFailed && _connectFailReason == nameof(ConnectFailureReason.TransportRejected));

    private async Task WatchInstallationAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var delay = _updater.Installing ? TimeSpan.FromSeconds(SupervisorTickSeconds) : Timeout.InfiniteTimeSpan;
            var changed = await _installWake.WaitAsync(delay, ct).ConfigureAwait(false);
            if (!changed && _updater.Installing)
            {
                _updater.CollectInstallResult();
                if (!_updater.Installing)
                {
                    await PushAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ProbeRetryPathLoopAsync(CancellationToken ct)
    {
        var seen = -1L;
        var due = DateTime.MinValue;
        while (!ct.IsCancellationRequested)
        {
            var (selection, revision) = RetryPathWork();
            if (revision != seen)
            {
                seen = revision;
                due = DateTime.MinValue;
            }

            if (selection is null)
            {
                await _retryPathWake.WaitAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                continue;
            }

            var remaining = due - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero && await _retryPathWake.WaitAsync(remaining, ct).ConfigureAwait(false))
            {
                continue;
            }

            await ProbeRetryPathAsync(selection, ct).ConfigureAwait(false);
            due = DateTime.UtcNow + DialPathProbe.CheckInterval;
        }
    }

    private (RetryPathSelection? Selection, long Revision) RetryPathWork()
    {
        lock (_retryPathGate)
        {
            return (_retryPathSelection, _retryPathRevision);
        }
    }

    private RetryPathSelection? SelectRetryPath()
    {
        return RetryPathTarget() is { } target ? new RetryPathSelection(target, ActiveVpnId) : null;
    }

    private void UpdateRetryPathWatch()
    {
        lock (_retryPathGate)
        {
            var selected = SelectRetryPath();
            if (_retryPathSelection == selected)
            {
                return;
            }

            _retryPathSelection = selected;
            _retryPathRevision++;
            _retryPathPreparation.Cancel();
            _retryPathReport = null;
            _retryPathWake.Wake();
        }
    }

    private async Task ProbeRetryPathAsync(RetryPathSelection selection, CancellationToken ct)
    {
        var target = selection.Target;
        var attempt = _retryPathPreparation.Begin(ct);
        var token = attempt.Token;
        try
        {
            if (selection != SelectRetryPath())
            {
                return;
            }

            var devices = await Task.WhenAll(
                _tunnel.PhysicalDeviceAsync(token, AddressFamily.InterNetwork),
                _tunnel.PhysicalDeviceAsync(token, AddressFamily.InterNetworkV6)).ConfigureAwait(false);
            var ipv4 = PhysicalPath.Bypass(devices[0]);
            var ipv6 = PhysicalPath.Bypass(devices[1]);
            var issue = DialPathIssue.None;
            if (ipv4 is not null || ipv6 is not null)
            {
                var targets = await RetryProbeTargets.ForConfigAsync(_store, target, token).ConfigureAwait(false);
                var dialed = DialedEndpoint(targets);
                issue = await DialPathProbe.CheckAsync(targets, Bypass, token,
                    dialed is { } endpoint ? (host, query) => ResolveRetryPathAsync(host, endpoint, query) : null).ConfigureAwait(false);
            }

            var report = issue == DialPathIssue.None ? null : new RetryPathReport(selection, issue);
            if (_retryPathPreparation.Start(token, () => SetRetryPathReport(selection, report)))
            {
                await PushAsync(ct).ConfigureAwait(false);
            }

            bool Bypass(Socket socket) =>
                (socket.AddressFamily == AddressFamily.InterNetworkV6 ? ipv6 : ipv4)?.Invoke(socket) == true;
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error("probe", $"could not check the connection to '{target}'", ex);
        }
        finally
        {
            _retryPathPreparation.End(attempt);
        }
    }

    private (string Host, System.Net.IPAddress Address)? DialedEndpoint(IReadOnlyList<DialProbeTarget> targets)
    {
        if (_tunnel.RunningTransport is not { } dialed || !System.Net.IPAddress.TryParse(_tunnel.EndpointAddress, out var address))
        {
            return null;
        }

        var host = dialed.Front?.Host ?? dialed.TargetHost;
        var port = dialed.Front?.Transport == "quic" ? null : dialed.Front?.Port;
        return targets.Any(one => one.Proxy == (dialed.Front is not null) && one.TcpPort == port
            && string.Equals(one.Host, host, StringComparison.OrdinalIgnoreCase)) ? (host, address) : null;
    }

    private static async Task<System.Net.IPAddress[]> ResolveRetryPathAsync(
        string host, (string Host, System.Net.IPAddress Address) dialed, CancellationToken ct)
    {
        if (!string.Equals(host, dialed.Host, StringComparison.OrdinalIgnoreCase))
        {
            return await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        using var lookup = CancellationTokenSource.CreateLinkedTokenSource(ct);
        lookup.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, lookup.Token)
                .WaitAsync(lookup.Token).ConfigureAwait(false);
            if (addresses.Length > 0)
            {
                return addresses;
            }
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is SocketException or ArgumentException or OperationCanceledException)
        {
            System.Diagnostics.Trace.WriteLine(ex);
        }

        ct.ThrowIfCancellationRequested();
        return [dialed.Address];
    }

    private bool SetRetryPathReport(RetryPathSelection selection, RetryPathReport? report)
    {
        if (selection != SelectRetryPath() || _retryPathReport == report)
        {
            return false;
        }

        _retryPathReport = report;
        return true;
    }

    private string? RetryPathTarget()
    {
        return _desiredConnected && (_periodicReconnect || _hold.Active)
            && _boundStatus is ConnectionStatus.Connecting or ConnectionStatus.Failed
            && string.Equals(_boundTarget, _selectedTarget, StringComparison.Ordinal)
                ? _boundTarget
                : null;
    }

    private void ClearRetryPath()
    {
        _retryAttempt = 0;
        lock (_retryPathGate)
        {
            _retryPathSelection = null;
            _retryPathRevision++;
            _retryPathPreparation.Cancel();
            _retryPathReport = null;
            _retryPathWake.Wake();
        }
    }

    private sealed record RetryPathSelection(string Target, string? Node);

    private sealed record RetryPathReport(RetryPathSelection Selection, DialPathIssue Issue);

    private async Task CheckGeoUpdatesAsync(CancellationToken ct)
    {
        var firstDue = DateTime.UtcNow + _geoInitialDelay;
        var lastRun = default(DateTime?);
        var succeeded = true;
        while (!ct.IsCancellationRequested)
        {
            if (!_geoAutoCheck || !_tunnel.Running)
            {
                await _geoWake.WaitAsync(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
                continue;
            }

            var due = lastRun?.AddHours(succeeded ? _geoCheckIntervalHours : 1) ?? firstDue;
            var remaining = due - DateTime.UtcNow;
            if (remaining > TimeSpan.Zero)
            {
                await _geoWake.WaitAsync(remaining, ct).ConfigureAwait(false);
                continue;
            }

            _log.Info("geo", "checking the rule databases for a newer version");
            var command = new IpcCommand(IpcContract.OpUpdateSources, []);
            var ack = await DispatchAsync(command, ct).ConfigureAwait(false);
            if (!ack.Ok)
            {
                _log.Warn("geo", $"the rule databases could not be updated: {ack.Message}");
            }

            succeeded = ack.Ok;
            lastRun = DateTime.UtcNow;
        }
    }

    private void UpdateGeoSchedule()
    {
        lock (_geoScheduleGate)
        {
            var current = (_geoAutoCheck, _tunnel.Running, _geoCheckIntervalHours);
            if (_geoSchedule != current)
            {
                _geoSchedule = current;
                _geoWake.Wake();
            }
        }
    }

    /// <summary>
    /// Executes one command; concurrent callers are serialized.
    /// </summary>
    public Task<IpcAck> DispatchAsync(IpcCommand command, CancellationToken ct) => DispatchAsync(command, ct, retry: false);

    private async Task<IpcAck> DispatchAsync(IpcCommand command, CancellationToken ct, bool retry)
    {
        if (!retry && command.Op == IpcContract.OpSetConnection && command.Args.Count > 0
            && command.Args[0] is "connect" or "disconnect")
        {
            _connectionPreparation.Cancel();
        }

        try
        {
            if (command.Op == IpcContract.OpLinkNow)
            {
                return LookAtLink();
            }

            if (command.Op == IpcContract.OpAskServers)
            {
                return await RefreshProxyCatalogAsync(command.Args, ct).ConfigureAwait(false);
            }

            if (command.Op is IpcContract.OpAddSubscription or IpcContract.OpRefreshSubscription
                or IpcContract.OpRetrySubscriptionProfile or IpcContract.OpApplyConfigUpdate
                || command.Op == IpcContract.OpListSubscriptions && command.Args is [IpcContract.SubscriptionUsage, _, _]
                || command.Op == IpcContract.OpServerOffer && command.Args.Count > 0)
            {
                return await RunAsync(command, ct, retry).ConfigureAwait(false);
            }

            return DownloadsSources(command.Op)
                ? await RefreshSourcesAsync(SourceNamed(command), ct).ConfigureAwait(false)
                : await GatedAsync(() => RunAsync(command, ct, retry), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            _log.Error("agent", $"command '{command.Op}' failed", ex);
            return new IpcAck(false, $"{command.Op} failed: {ex.Message}");
        }
    }

    // Says what the running tunnel shows right now and keeps its echoes at the watched pace.
    private IpcAck LookAtLink()
    {
        if (_loss is not { } probe || !_tunnel.Running || _boundTarget is not { Length: > 0 } name)
        {
            return new IpcAck(true, string.Empty);
        }

        probe.Watch();
        return new IpcAck(true, probe.Now.ToRow(name));
    }

    internal LinkLossProbe? LinkProbe(string name)
    {
        return _tunnel.Running && _boundStatus == ConnectionStatus.Connected
            && string.Equals(name, _boundTarget, StringComparison.Ordinal) ? _loss : null;
    }

    // A command that only downloads rule databases.
    private static bool DownloadsSources(string op) =>
        op is IpcContract.OpUpdateSource or IpcContract.OpUpdateSources or IpcContract.OpDownloadGeo;

    // The source a download command names; null stands for every source.
    private static string? SourceNamed(IpcCommand command) =>
        command.Op == IpcContract.OpUpdateSource && command.Args.Count > 0 ? command.Args[0] : null;

    // Work a background loop does to the tunnel waits for the gate the commands hold: the controller carries one
    // session, and a teardown or a redial must not cut through a connect or a routing edit half done.
    private async Task GatedAsync(Func<Task> work, CancellationToken ct)
    {
        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await work().ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    // The same for work that answers.
    private async Task<T> GatedAsync<T>(Func<Task<T>> work, CancellationToken ct)
    {
        await _commandGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await work().ConfigureAwait(false);
        }
        finally
        {
            _commandGate.Release();
        }
    }

    /// <summary>
    /// Builds the current status snapshot.
    /// </summary>
    public async Task<StatusSnapshot> BuildSnapshotAsync(CancellationToken ct)
    {
        var configs = new List<ConfigEntry>();
        var members = await SubscriptionMembersAsync(ct).ConfigureAwait(false);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var stale = subscriptions.Where(item => item.Stale)
            .ToDictionary(item => item.Name, item => item.Offered, StringComparer.Ordinal);
        var names = await _store.ListConfigNamesAsync(ct).ConfigureAwait(false);
        var transportProxies = await TransportProxyCatalog.For(_store).ListAsync(ct).ConfigureAwait(false);
        var proxyState = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        var probeTarget = (_tunnel.Running ? _boundTarget ?? _selectedTarget : _selectedTarget) ?? string.Empty;
        var probe = ProbeOffer.From(probeTarget, ServerOffer.None);
        foreach (var name in names)
        {
            var member = members.GetValueOrDefault(name);
            var (entry, offer) = await BuildConfigEntryAsync(name, member, stale, proxyState, ct).ConfigureAwait(false);
            configs.Add(entry);
            if (string.Equals(name, probeTarget, StringComparison.Ordinal))
            {
                probe = ProbeOffer.From(name, offer);
            }
        }

        var routingLists = (await _store.ListRoutingListSummariesAsync(ct).ConfigureAwait(false))
            .Select(s => new RoutingListEntry(s.Id, s.Name, s.RuleCount, s.RouteCount, s.DomainCount,
                s.ProxyRuleCount, s.DirectRuleCount, s.BlockRuleCount, s.AllUdp, s.UseGlobalProxy, s.Source, s.HasUpdate, s.ReadOnly))
            .ToList();
        var limit = await ServerListsLimitAsync(ct).ConfigureAwait(false);
        var (updateSources, updateSource, updateFault) = _updater.Sources(await UpdateServersAsync(ct).ConfigureAwait(false));

        var retryPath = _retryPathReport;
        if (_retryAttempt < DialPathProbe.FailedAttempts
            || retryPath is not null && retryPath.Selection != SelectRetryPath())
        {
            retryPath = null;
        }

        var dnsFailure = _boundStatus == ConnectionStatus.Connected && _tunnel.Running ? _tunnel.DnsFailure : null;
        var updateCompleted = _updater.OperationCompleted;
        var active = _tunnel.Running || _handoff.Active;
        var stamp = SubscriptionStamp.Compute(subscriptions, members.Values);
        return new StatusSnapshot(
            AgentVersion: AgentBuild.Version,
            BoundTarget: _boundTarget,
            Configs: await ConfigurationUpdates.DescribeAsync(_store, configs, ct).ConfigureAwait(false),
            RoutingLists: routingLists,
            Active: active,
            BoundStatus: _boundStatus,
            RestartRequired: _restartRequired,
            SelectedTarget: _selectedTarget ?? string.Empty,
            SelectedRoutingList: await ConfigRouting.CurrentListAsync(_store, ct).ConfigureAwait(false),
            Sources: await BuildSourcesAsync(ct).ConfigureAwait(false),
            ConnectFailed: _connectFailed,
            LogLevel: _logLevel,
            RouteLog: _routeLog,
            GeoAutoCheck: _geoAutoCheck,
            GeoCheckIntervalHours: _geoCheckIntervalHours,
            SubscriptionAutoRefresh: _subscriptionAutoRefresh,
            SubscriptionRefreshIntervalHours: _subscriptionIntervalHours,
            ConnectFailReason: _connectFailReason,
            ConnectFailDetail: _connectFailDetail,
            SurviveReboot: _surviveReboot,
            PeriodicReconnect: _periodicReconnect,
            RetryAttempt: _periodicReconnect || _hold.Active ? _retryAttempt : 0,
            RetryPathIssue: retryPath?.Issue ?? DialPathIssue.None,
            RetryPathTarget: retryPath?.Selection.Target,
            PeriodicReconnectIntervalSeconds: _reconnectIntervalSeconds,
            RouteTtlSeconds: _routeTtlSeconds,
            UpdateUrl: _updater.Url,
            UpdateAvailable: _updater.Available && _updater.OfferIsCurrent,
            UpdateVersion: _updater.Version,
            UpdateSetupUrl: _updater.SetupUrl,
            UpdateDescription: _updater.Description,
            UpdateSetupSha256: _updater.Sha256,
            UpdateSetupPath: _updater.SetupPath,
            UpdateDownloading: _updater.Downloading,
            UpdateDownloaded: _updater.Downloaded && _updater.OfferIsCurrent,
            UpdateDownloadPercent: _updater.Percent,
            UpdateDownloadFailed: _updater.Failed,
            UpdateCancelRequested: _updater.CancelRequested,
            UpdateChecking: _updater.Checking,
            UpdateCheckFailed: _updater.CheckFailed,
            UpdateInstalling: _updater.Installing,
            AllowPrerelease: UpdateChannels.Prerelease(_updater.Channel),
            UpdateChannel: _updater.Channel,
            ReleaseChannel: AgentBuild.ReleaseChannel,
            TestUpdateAvailable: _updater.TestUpdateAvailable,
            TestUpdateUrl: _updater.TestUpdateAvailable ? _updater.TestUpdateUrl : string.Empty,
            UpdateSources: updateSources,
            UpdateSource: updateSource,
            UpdateSourceError: updateFault.Text,
            UpdateSourceErrorSince: updateFault.Since,
            ProxyEnabled: _proxyOptions.Enabled,
            ProxySocksPort: _proxyOptions.SocksPort,
            ProxyHttpPort: _proxyOptions.HttpPort,
            ProxyAnonymous: _proxyOptions.AllowAnonymous,
            ProxyCredentials: _proxyOptions.Credentials,
            ProxyRunning: _proxy.Running,
            ProxyError: _proxy.Error,
            ProxyAddresses: _proxy.Running ? LocalProxyServer.UsableAddresses() : [],
            ProxyClients: ProxyClients(),
            ShareMode: _shareMode,
            ShareEthernet: _shareEthernet,
            HotspotSupported: _hotspot.Supported,
            HotspotReason: _hotspot.Reason,
            HotspotRunning: _hotspot.Running,
            HotspotError: _hotspot.Error,
            HotspotSsid: _hotspotOptions.Ssid,
            HotspotPassword: _hotspotOptions.Password,
            HotspotBand: _hotspotOptions.Band,
            HotspotHidden: _hotspotOptions.Hidden,
            HotspotBandActual: _hotspot.BandActual,
            HotspotClients: _hotspot.Clients,
            HotspotMaxClients: LinuxHotspot.MaxClients,
            NameTransport: _tunnel.Running ? _tunnel.NameTransport : string.Empty,
            DnsTransport: _dnsTransport,
            DnsUnreachable: dnsFailure is not null,
            DnsFailureReason: dnsFailure?.Reason,
            DnsConflictProcess: dnsFailure?.Process,
            ServerListsOf: limit?.Config ?? string.Empty,
            ServerLists: limit?.Lists,
            FoundApps: await AppFinds.ReadAsync(_store, ct).ConfigureAwait(false),
            TransportProxies: transportProxies,
            ProbeOffer: probe)
        {
            UpdateCheckCompleted = updateCompleted,
            SupportsXray = LinuxXrayProcess.Available,
            SubscriptionStamp = stamp,
        };
    }

    // One proxy setting on top of the ones in force.
    private bool TryProxySetting(string key, string value, out LocalProxyOptions options)
    {
        options = _proxyOptions;
        switch (key)
        {
            case SettingKeys.ProxyEnabled:
                options = options with { Enabled = IsOn(value) };
                return true;
            case SettingKeys.ProxyAnonymous:
                options = options with { AllowAnonymous = IsOn(value) };
                return true;
            case SettingKeys.ProxySocksPort:
                if (!SettingKeys.TryParseProxyPort(value, out var socks))
                {
                    return false;
                }

                options = options with { SocksPort = socks };
                return true;
            case SettingKeys.ProxyHttpPort:
                if (!SettingKeys.TryParseProxyPort(value, out var http))
                {
                    return false;
                }

                options = options with { HttpPort = http };
                return true;
            default:
                options = options with { Credentials = value.Trim() };
                return true;
        }
    }

    // One entry per client address, the busiest first.
    private IReadOnlyList<ProxyClientEntry> ProxyClients()
    {
        return ProxyClientEntry.Gather(_proxy.Peers().Select(peer => (peer.Address, peer.Since)));
    }

    // What goes into the store: the toggles keep one spelling, the rest is stored as it came.
    private static string ProxyValue(string key, string value)
    {
        return key is SettingKeys.ProxyEnabled or SettingKeys.ProxyAnonymous
            ? (IsOn(value) ? "on" : "off")
            : value.Trim();
    }

    // The proxy as the settings left it.
    private static LocalProxyOptions ReadProxyOptions(IReadOnlyDictionary<string, string> settings)
    {
        return new LocalProxyOptions
        {
            Enabled = settings.TryGetValue(SettingKeys.ProxyEnabled, out var on) && IsOn(on),
            AllowAnonymous = settings.TryGetValue(SettingKeys.ProxyAnonymous, out var anon) && IsOn(anon),
            SocksPort = settings.TryGetValue(SettingKeys.ProxySocksPort, out var socks)
                && SettingKeys.TryParseProxyPort(socks, out var socksPort)
                    ? socksPort
                    : LocalProxyOptions.DefaultSocksPort,
            HttpPort = settings.TryGetValue(SettingKeys.ProxyHttpPort, out var http)
                && SettingKeys.TryParseProxyPort(http, out var httpPort)
                    ? httpPort
                    : LocalProxyOptions.DefaultHttpPort,
            Credentials = ReadCredentials(settings),
        };
    }

    // The single user/password pair became a list; a pair left over from an earlier version becomes its first account.
    private static string ReadCredentials(IReadOnlyDictionary<string, string> settings)
    {
        if (settings.TryGetValue(SettingKeys.ProxyCredentials, out var stored) && stored.Length > 0)
        {
            return stored;
        }

        if (!settings.TryGetValue(SettingKeys.ProxyUser, out var user) || user.Trim().Length == 0)
        {
            return string.Empty;
        }

        return $"{user.Trim()}:{(settings.TryGetValue(SettingKeys.ProxyPassword, out var password) ? password : string.Empty)}";
    }

    // Notices a tunnel that went down under us and redials it while periodic reconnect is on, and carries the
    // keepalive view to the clients: nothing else pushes a snapshot while the tunnel just runs.
    private async Task SuperviseAsync(CancellationToken ct)
    {
        if (!_connectWork.IsCompleted)
        {
            return;
        }

        if (_tunnel.XrayReady && await CheckPersonalXrayAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        var probe = _loss;
        var counters = _tunnel.Running ? await _tunnel.PeerCountersAsync(ct).ConfigureAwait(false) : null;
        if (!_connectWork.IsCompleted || !ReferenceEquals(probe, _loss))
        {
            return;
        }

        var age = -1;
        var reading = LinkReading.Empty;
        if (counters is { } peer)
        {
            age = peer.HandshakeUnix > 0
                ? HandshakeAge.Step(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - peer.HandshakeUnix))
                : -1;
            reading = _meter.Sample(peer.RxBytes, peer.TxBytes, peer.HandshakeUnix, _loss?.Percent ?? LinkHealth.LossUnknown, _loss?.RttMs ?? -1, _loss?.Streak ?? 0, _loss?.Now);
            LogLink(reading);
            if (await RepairAsync(peer, reading, probe, ct).ConfigureAwait(false))
            {
                return;
            }
        }
        else
        {
            _meter.Reset();
            _loss?.Reset();
            _recovery.Reset();
            _lastRxBytes = -1;
            _lastTxBytes = -1;
            _churnLogged = false;
        }

        if (age != _handshakeAge || reading.DiffersFrom(_link))
        {
            _handshakeAge = age;
            _link = reading;
            await PushAsync(ct).ConfigureAwait(false);
        }

        if (_desiredConnected && _tunnel.Running && _boundStatus == ConnectionStatus.Connecting && !_hold.Down)
        {
            await GatedAsync(() => SettleConnectingAsync(ct), ct).ConfigureAwait(false);
        }

        if (!_desiredConnected || _tunnel.Running)
        {
            return;
        }

        if (_boundStatus is ConnectionStatus.Connected or ConnectionStatus.Connecting)
        {
            await GatedAsync(() => FellAsync(ct), ct).ConfigureAwait(false);
        }

        if (!CanRedial() || DateTime.UtcNow < _nextRetryUtc)
        {
            return;
        }

        _nextRetryUtc = DateTime.UtcNow.AddSeconds(_reconnectIntervalSeconds);
        _log.Info("agent", $"reconnecting to '{_boundTarget ?? _selectedTarget ?? "(none)"}'");
        var ack = await DispatchAsync(new IpcCommand(IpcContract.OpSetConnection, ["connect"]), ct, retry: true).ConfigureAwait(false);
        if (!ack.Ok)
        {
            _log.Warn("agent", $"reconnect failed: {ack.Message}");
        }
    }

    // Marks as failed a tunnel that went down under the agent; runs under the gate, so a command that was still
    // bringing the tunnel up has finished by then.
    private async Task FellAsync(CancellationToken ct)
    {
        if (!_desiredConnected || _tunnel.Running || _boundStatus is not (ConnectionStatus.Connected or ConnectionStatus.Connecting))
        {
            return;
        }

        _log.Warn("agent", "the tunnel went down outside the agent");
        if (_boundStatus == ConnectionStatus.Connected)
        {
            _failedVpn = ActiveVpnId;
            if (_boundTarget is { } name && _failedVpn is { } failedProfile)
            {
                ForgetFailedVpnSelection(name, failedProfile);
            }
        }

        ClearRetryPath();
        _connectFailed = true;
        _connectFailReason = ConnectFailureReason.Unknown.ToString();
        _connectFailDetail = "engine stopped";
        _handshakeDueUtc = DateTime.MaxValue;
        _boundStatus = ConnectionStatus.Failed;
        _nextRetryUtc = _hold.Active ? DateTime.UtcNow : DateTime.UtcNow.AddSeconds(_reconnectIntervalSeconds);
        if (_boundTarget is { } failed && await QueuePersonalBackupAsync(failed, ct).ConfigureAwait(false))
        {
            return;
        }

        await PushAsync(ct).ConfigureAwait(false);
    }

    // Decides a connect that is still waiting: the interface is up from the moment the engine starts, and only
    // the peer's first answer says the tunnel carries anything. A server that never answers takes the tunnel
    // down with it, so a machine is not left with its traffic in a tunnel that leads nowhere. Runs under the gate
    // and reads the counters there, so it judges the session that stands now.
    private async Task SettleConnectingAsync(CancellationToken ct)
    {
        if (!_desiredConnected || !_tunnel.Running || _boundStatus != ConnectionStatus.Connecting || _hold.Down)
        {
            return;
        }

        if (await _tunnel.PeerCountersAsync(ct).ConfigureAwait(false) is { HandshakeUnix: > 0 })
        {
            _handshakeDueUtc = DateTime.MaxValue;
            _boundStatus = ConnectionStatus.Connected;
            _ = Task.Run(() => ServerRoutingChangedAsync(CancellationToken.None));
            await _handoff.EndAsync().ConfigureAwait(false);
            Stood();
            FindAppsLater();
            _log.Info("agent", $"connected: {_boundTarget}");
            _session.Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _boundTarget ?? string.Empty);
            await PushAsync(ct).ConfigureAwait(false);
            return;
        }

        if (DateTime.UtcNow < _handshakeDueUtc)
        {
            return;
        }

        _retryAttempt++;
        if (_hold.Active)
        {
            _handshakeDueUtc = DateTime.UtcNow.AddSeconds(HandshakeWaitSeconds);
            if (!_heldUnanswered)
            {
                _heldUnanswered = true;
                _log.Warn("agent", $"the server did not answer in {HandshakeWaitSeconds} s; the leak guard keeps the tunnel up, so what "
                    + "the rules send through it does not leave directly, and the server is asked again");
            }

            await _tunnel.RepointAsync(ct, repin: true).ConfigureAwait(false);
            await PushAsync(ct).ConfigureAwait(false);
            return;
        }

        _log.Warn("agent", $"the server did not answer in {HandshakeWaitSeconds} s, so the tunnel is taken down");
        _handshakeDueUtc = DateTime.MaxValue;
        _connectFailed = true;
        _connectFailReason = ConnectFailureReason.NoHandshake.ToString();
        _connectFailDetail = "no handshake";
        _boundStatus = ConnectionStatus.Failed;
        _session.Dropped(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        _nextRetryUtc = DateTime.UtcNow.AddSeconds(_reconnectIntervalSeconds);
        StopLossProbe();
        await _tunnel.DownAsync(ct).ConfigureAwait(false);
        await _handoff.EndPreparationAsync().ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
    }

    // Repairs a tunnel that is up and no longer carrying. The counters alone never say it: a session that keeps
    // being re-established holds a young handshake while nothing crosses it. Tells whether the session was raised
    // again: the counters the tick read belong to the one before.
    private async Task<bool> RepairAsync(
        PeerCounters peer,
        LinkReading reading,
        LinkLossProbe? probe,
        CancellationToken ct)
    {
        var carried = _tunnel.Carried;
        var sending = peer.TxBytes > _lastTxBytes;
        var receiving = peer.RxBytes > _lastRxBytes;
        var loss = probe?.RecentPercent ?? LinkHealth.LossUnknown;
        var age = peer.HandshakeUnix > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - peer.HandshakeUnix) : 0;
        var sent = _lastTxBytes < 0 ? 0 : Math.Max(0, peer.TxBytes - _lastTxBytes);
        var received = _lastRxBytes < 0 ? 0 : Math.Max(0, peer.RxBytes - _lastRxBytes);
        var initialLoss = !carried && _activeVpnNode is not null && probe is { InitialEchoesMissed: true };
        var probeOnly = initialLoss && !probe!.OtherTraffic(_tunnel.TransmittedPackets);
        var moved = new LinkSample(sending, receiving, loss, reading.Churning, age, sent, received)
        {
            InitialEchoesMissed = initialLoss,
            ProbeOnly = probeOnly,
        };
        _lastRxBytes = peer.RxBytes;
        _lastTxBytes = peer.TxBytes;

        // A session that has not been answered yet is still coming up, and the ladder judges nothing until it is.
        var now = Environment.TickCount64;
        var rebind = !carried;
        var deadSeconds = carried ? LinkRecovery.CarrierDeadSeconds : LinkRecovery.DeadSeconds;
        var asked = peer.HandshakeUnix <= 0 ? null : _recovery.Sample(moved, now, rebind, deadSeconds);
        if (!_recovery.Repairing && _hold.Carries())
        {
            ClearRetryPath();
            _boundStatus = ConnectionStatus.Connected;
            CheckPendingVpnNode();
            _log.Info("agent", $"{_boundTarget} carries again");
            _session.Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _boundTarget ?? string.Empty);
            await PushAsync(ct).ConfigureAwait(false);
        }

        if (!_recovery.Repairing)
        {
            _causeTold = false;
        }

        if (asked is not { } step)
        {
            if (_recovery.GivenUp && !_gaveUpLogged)
            {
                _gaveUpLogged = true;
                _log.Warn("agent", $"{_recovery.Reason}, and {_recovery.Attempt} repairs did not bring it back; "
                    + "nothing further is tried until you connect again");
            }

            return false;
        }

        if (!_causeTold)
        {
            _causeTold = true;
            _ = TellCauseAsync(peer);
        }

        if (_recovery.Stuck && _hold.Stalled())
        {
            _boundStatus = ConnectionStatus.Connecting;
            _log.Warn("agent", $"{_recovery.Reason}, keeping traffic protected during recovery");
            _session.Dropped(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
            await PushAsync(ct).ConfigureAwait(false);
        }

        if (_recovery.Stuck && await GatedAsync(() => SwitchAfterLossAsync(probe, ct), ct).ConfigureAwait(false))
        {
            return true;
        }

        if (!_connectWork.IsCompleted || !ReferenceEquals(probe, _loss))
        {
            return true;
        }

        if (step != RecoveryStep.Restart)
        {
            _log.Warn("agent", $"{_recovery.Reason}; repairing the link without taking the tunnel down (attempt {_recovery.Attempt})");
            var repaired = step == RecoveryStep.Rebind
                ? await _tunnel.RebindAsync(ct).ConfigureAwait(false)
                : await _tunnel.RepointAsync(ct, _hold.Active).ConfigureAwait(false);
            if (repaired)
            {
                _session.Repaired(step == RecoveryStep.Rebind && _tunnel.Carried ? RecoveryStep.Carrier : step);
            }

            return false;
        }

        _log.Warn("agent", $"{_recovery.Reason}, and the repairs that keep the tunnel standing did not bring it back; "
            + $"raising the session again (attempt {_recovery.Attempt})");
        _session.Dropped(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
        var ack = await GatedAsync(async () =>
        {
            if (!_desiredConnected || !_tunnel.Running || !_connectWork.IsCompleted || _hold.Active || !ReferenceEquals(probe, _loss))
            {
                return Ok();
            }

            _failedVpn = ActiveVpnId ?? LinkedVpn.Original;
            return await SetConnectionAsync("connect", ct, _boundTarget, retry: true).ConfigureAwait(false);
        }, ct).ConfigureAwait(false);
        if (!ack.Ok)
        {
            _log.Warn("agent", $"raising the session again failed: {ack.Message}");
            return true;
        }

        _lastRxBytes = -1;
        _lastTxBytes = -1;
        return true;
    }

    private void ForgetFailedVpnSelection(string name, string failed)
    {
        var choices = VpnNodeSelections.For(_store);
        var selected = choices.Get(name);
        if (selected?.Id == failed)
        {
            choices.ClearManual(name, selected);
        }
    }

    private async Task<bool> SwitchHeldVpnAsync(
        LinkLossProbe? probe,
        CancellationToken ct)
    {
        if (!ReferenceEquals(probe, _loss) || !_desiredConnected || !_hold.Active || !_hold.Down || !_tunnel.Running || !_connectWork.IsCompleted
            || _boundTarget is not { } name || await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false) is not { } text)
        {
            return false;
        }

        var current = ActiveVpnId ?? LinkedVpn.Original;
        ForgetFailedVpnSelection(name, current);
        var nodes = await LinkedVpn.DialNodesAsync(_store, name, text, ct).ConfigureAwait(false);
        if (!nodes.Any(node => node.Id != current) || !await _handoff.BeginAsync().ConfigureAwait(false))
        {
            return false;
        }

        _failedVpn = current;
        _lastRxBytes = -1;
        _lastTxBytes = -1;
        await SetConnectionAsync("connect", ct, name, retry: true).ConfigureAwait(false);
        return true;
    }

    // Writes the link to the journal: a line a minute while it runs, and a warning when it starts or stops
    // re-establishing the session.
    private void LogLink(LinkReading reading)
    {
        var churning = reading.Churning;
        if (churning != _churnLogged)
        {
            _churnLogged = churning;
            if (churning)
            {
                // Loud enough to survive the default capture floor: this is the record a transient outage leaves.
                _log.Error("link", $"the session is re-established {reading.HandshakesPerMinute} times a minute, so the link carries almost nothing");
            }
            else
            {
                _log.Info("link", "the session stopped re-establishing");
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _linkLoggedAt < TimeSpan.FromSeconds(60))
        {
            return;
        }

        _linkLoggedAt = now;
        _log.Info("link", reading.Describe(_meter.ChurnPerMinute) + Echoed(reading));
    }

    // Names the address a known loss was measured at.
    private string Echoed(LinkReading reading)
    {
        return LinkHealth.LossKnown(reading.LossPercent) && _loss?.Target is { } target ? $" echoing {target}" : string.Empty;
    }

    // Starts this connection's loss probe: a target inside the tunnel is echoed every few seconds, and what fails to
    // come back is the loss the screen shows. The resolvers follow the peer, which a configuration carving out the
    // local networks routes out of the tunnel: nothing answers there, and the session then measures nothing at all.
    private void StartLossProbe(string config)
    {
        StopLossProbe();
        // A connection counts its handshakes from its own first one.
        _meter.Reset();
        // The config's own rekey schedule sets the handshake rate its session is judged by.
        _meter.ChurnPerMinute = LinkHealth.ChurnPerMinuteFor(WgConfigEditor.GetRekeyAfterSeconds(config));
        var run = new CancellationTokenSource();
        var addresses = WgConfigEditor.GetAddresses(config);
        var servers = WgConfigEditor.GetDns(config);
        var targets = LinkLossProbe.Targets(addresses, servers);
        var echo = TunnelEcho.Through(_tunnel.Device);
        var probe = new LinkLossProbe(targets, echo: echo);
        var connectedNode = _activeVpnNode is not null;
        _lastRxBytes = -1;
        _lastTxBytes = -1;
        _loss = probe;
        _lossRun = run;
        _ = probe.RunAsync(connectedNode, run.Token);
    }

    // Ends the probe with the tunnel it measured.
    private void StopLossProbe()
    {
        _lossRun?.Cancel();
        _lossRun?.Dispose();
        _lossRun = null;
        _loss = null;
    }

    private async Task<IpcAck> RunAsync(IpcCommand command, CancellationToken ct, bool retry)
    {
        if (await TransportProxyCommands.TryExecuteAsync(_store, command, ct,
            running: _tunnel.Running && _boundTarget is { Length: > 0 } ? [_boundTarget] : [],
            changed: config =>
            {
                if (_tunnel.Running && _boundTarget == config)
                {
                    _restartRequired = true;
                }
            }, actual: _tunnel.Running && _boundTarget is { Length: > 0 } actualTargetName && _tunnel.RunningTransport is { } actualTransport
                ? new Dictionary<string, RunningTransportProxy>(StringComparer.Ordinal) { [actualTargetName] = actualTransport } : null).ConfigureAwait(false) is { } proxyAck)
        {
            await PushAsync(ct).ConfigureAwait(false);
            return proxyAck;
        }

        var args = command.Args;
        switch (command.Op)
        {
            case IpcContract.OpCheckQuicSupport when args.Count == 0:
                var quicSupported = await Task.Run(() => QuicProxyRuntime.IsAvailable, ct).ConfigureAwait(false);
                return new IpcAck(true, quicSupported ? "true" : "false");

            case IpcContract.OpAttachUi:
                // The window shows what the servers offer; they are asked now so the next snapshot carries it.
                _offers.Warm(await OfferTargetsAsync(ct).ConfigureAwait(false), OfferChangedAsync);
                return Ok();

            case IpcContract.OpLogClient:
                if (args.Count > 0 && args[0].Length > 0)
                {
                    _log.Warn("ui", args[0]);
                }

                return Ok();

            case IpcContract.OpImportConfig:
                return await AskServersAsync(await ImportConfigAsync(args, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            case IpcContract.OpEditConfig:
                return await AskServersAsync(await EditConfigAsync(args, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            case IpcContract.OpGetConfig:
                return await GetConfigAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpRemoveConfig:
                return await RemoveConfigAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpRenameConfig:
                return await RenameConfigAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpReorderConfigs:
                return await ReorderConfigsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpCopyConfig:
                return await CopyConfigAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpAddSubscription:
                return await AskNewServersAsync(await AddSubscriptionAsync(args, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            case IpcContract.OpListSubscriptions:
                return await Subscriptions().ListAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpResetHelloCache:
                return await ResetHelloCacheAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpApplyConfigUpdate:
                return await ApplyConfigurationUpdateAsync(args, ct).ConfigureAwait(false);
            case IpcContract.OpRefreshSubscription:
            case IpcContract.OpRetrySubscriptionProfile:
                return await RefreshSubscriptionAsync(command, ct).ConfigureAwait(false);

            case IpcContract.OpRemoveSubscription:
                return await RemoveSubscriptionAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpConfigSubscription:
                return await Subscriptions().ConfigUrlAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSelectConfig:
                return await SelectTargetAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpAssignRouting:
                return await AssignRoutingAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetGeo:
                return await SetGeoAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetWebSocket:
                return await SetTransportAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpListVpnNodes:
            case IpcContract.OpPrioritizeVpnNode:
            case IpcContract.OpSelectVpnNode:
            case IpcContract.OpRenameVpnNode:
            case IpcContract.OpMoveVpnNode:
                return await ExecuteVpnNodeAsync(command, ct).ConfigureAwait(false);

            case IpcContract.OpSetXrayTun:
                return await ProfileChoiceCommands.SetXrayTunAsync(_store, args, ct).ConfigureAwait(false);

            case IpcContract.OpSetProfileChoices:
                return await ProfileChoiceCommands.SetAsync(_store, args, ct).ConfigureAwait(false);

            case IpcContract.OpSetServicesPort:
                return await ConfigServicePortCommands.SetAsync(_store, args,
                    args.Count > 0 && await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            case IpcContract.OpSetSignal:
                return await SetSignalAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetHoldTraffic:
                return await SetHoldTrafficAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetConfigDns:
                return await SetConfigDnsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetConfigVpnDns:
                return await SetConfigVpnDnsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetConfigExclusions:
                return await SetConfigExclusionsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpListLocalSubnets:
                return new IpcAck(true, string.Join('\n', PrivateNetworks.Local()));

            case IpcContract.OpListTunnelSubnets:
                return new IpcAck(true, string.Join('\n', await ConfigSubnetsAsync(ct).ConfigureAwait(false)));

            case IpcContract.OpListGeo:
                return new IpcAck(true, string.Join('\n', await _geo.CategoriesAsync(ct).ConfigureAwait(false)));

            case IpcContract.OpGetGeoEntries:
                return await GetGeoEntriesAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSaveRoutingList:
                return Searched(await OfferedLists.ReadOnlyRefusalAsync(_store, args, ct).ConfigureAwait(false)
                    ?? await SaveRoutingListAsync(args, ct).ConfigureAwait(false));

            case IpcContract.OpGetRoutingList:
                return await GetRoutingListAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpRemoveRoutingList:
                return await OfferedLists.ReadOnlyRefusalAsync(_store, args, ct).ConfigureAwait(false)
                    ?? await RemoveRoutingListAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpUpdateRoutingList:
                return Searched(await UpdateRoutingListAsync(args, ct).ConfigureAwait(false));

            case IpcContract.OpReorderRoutingLists:
                return await ReorderRoutingListsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpGetRoutingSettings:
                return await GetRoutingSettingsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpSetRoutingSettings:
                return await OfferedLists.ReadOnlyRefusalAsync(_store, args, ct).ConfigureAwait(false)
                    ?? await SetRoutingSettingsAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpRestoreGeoDefaults:
                await GeoDefaults.RestoreAsync(_store, ct).ConfigureAwait(false);
                return await UpdateSourcesAsync(null, true, ct, defaultsOnly: true).ConfigureAwait(false);

            case IpcContract.OpAddSource:
                return await AddSourceAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpEditSource:
                return await EditSourceAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpRemoveSource:
                return await RemoveSourceAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpCheckSource:
                return await CheckSourceAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpCheckSources:
                return await CheckSourcesAsync(ct).ConfigureAwait(false);

            case IpcContract.OpRefreshSources:
                await PushAsync(ct).ConfigureAwait(false);
                return Ok();

            case IpcContract.OpCountRoutes:
                return await CountRoutesAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpCollectDiagnostics:
                return await CollectDiagnosticsAsync(ct).ConfigureAwait(false);

            case IpcContract.OpListProcesses:
                return ListProcesses();

            case IpcContract.OpProbeHotspot:
                await RefreshHotspotAsync(true, ct).ConfigureAwait(false);
                return Ok();

            case IpcContract.OpSetSetting:
                return await SetSettingAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpReadLog:
                return await ReadLogAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpClearLog:
                return await ClearLogAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpExportLog:
                return await ExportLogAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpGetRuntimeConfig:
                return await GetRuntimeConfigAsync(ct).ConfigureAwait(false);

            case IpcContract.OpGetSessions:
                return GetSessions();

            case IpcContract.OpKnownHosts:
                return await KnownHostsAsync(ct).ConfigureAwait(false);

            case IpcContract.OpCheckChannel:
                return await CheckChannelAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpCheckServers:
                return await CheckServersAsync(ct).ConfigureAwait(false);

            case IpcContract.OpProbeServers:
                return await ProbeServersAsync(ct).ConfigureAwait(false);

            case IpcContract.OpCheckTarget:
                return await CheckTargetAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpProbeTarget:
                return await ProbeTargetAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpServerOffer when args.Count > 0:
                return await _offers.RoutesAsync(args, OfferChangedAsync,
                    request => RefreshSubscriptionAsync(request, ct), ct).ConfigureAwait(false);

            case IpcContract.OpServerOffer:
                return await ServerOfferAsync(ct).ConfigureAwait(false);

            case IpcContract.OpExportBundle:
                return await _bundles.ExportAsync(args, ct).ConfigureAwait(false);

            case IpcContract.OpImportBundle:
                return await AskNewServersAsync(await ImportBundleAsync(args, ct).ConfigureAwait(false), ct).ConfigureAwait(false);

            case IpcContract.OpSetConnection:
                if (retry && (!CanRedial() || !_connectWork.IsCompleted))
                {
                    return Ok();
                }

                var desired = args.Count > 0 ? args[0] : string.Empty;
                if (desired == "connect" && !retry && !_desiredConnected && !_tunnel.Running)
                {
                    var primary = await _personalReconnect.PrimaryAsync(_selectedTarget, LinuxXrayProcess.Available, ct)
                        .ConfigureAwait(false);
                    if (primary is not null)
                    {
                        await StoreSelectedTargetAsync(primary, ct).ConfigureAwait(false);
                    }
                }

                return await SetConnectionAsync(desired, ct, retry: retry).ConfigureAwait(false);

            case IpcContract.OpCheckUpdate:
                return await _updater.CheckAsync(args.Count > 0 && args[0] == "silent", ct).ConfigureAwait(false);

            case IpcContract.OpDownloadUpdate:
            {
                var started = _updater.StartDownload(ct);
                await PushAsync(ct).ConfigureAwait(false);
                return started;
            }

            case IpcContract.OpCancelUpdateDownload:
                return _updater.Cancel();

            case IpcContract.OpApplyUpdate:
            {
                var expectedVersion = args.Count > 0 ? args[0] : null;
                return await _updater.InstallAsync(expectedVersion, ct).ConfigureAwait(false);
            }

            // The agent owns the download here, so a client report changes nothing.
            case IpcContract.OpReportUpdateDownload:
                return Ok();

            default:
                _log.Warn("agent", $"command '{command.Op}' is not wired in the Linux agent");
                return new IpcAck(false, IpcMessage.Key("Linux_OpNotWired", command.Op));
        }
    }

    private async Task<IpcAck> SetConnectionAsync(
        string desired,
        CancellationToken ct,
        string? target = null,
        bool retry = false,
        bool keepSelection = false,
        string? failedProfile = null)
    {
        _awaitingBackup = null;
        if (desired != "connect")
        {
            if (desired == "disconnect")
            {
                _connectionPreparation.Cancel();
            }

            return await ChangeConnectionAsync(desired, ct, keepSelection: keepSelection).ConfigureAwait(false);
        }

        var next = target ?? (retry ? _boundTarget : null) ?? _selectedTarget;
        var attempt = _connectionPreparation.Begin(ct);
        var alreadyProtected = _handoff.Active;
        var ready = false;
        try
        {
            if (next is not null && !alreadyProtected
                && !await LinuxStartGuard.EnsureAsync(_store, _offers, next, _handoff.BeginPreparationAsync, ct).ConfigureAwait(false))
            {
                return await ProtectionUnavailableAsync().ConfigureAwait(false);
            }

            ct.ThrowIfCancellationRequested();
            if (attempt.IsCancellationRequested)
            {
                var message = IpcMessage.Key("Agent_ConnectionCancelled");
                return new IpcAck(false, message);
            }

            ready = true;
        }
        finally
        {
            if (!ready)
            {
                _connectionPreparation.End(attempt);
                if (!alreadyProtected)
                {
                    await _handoff.EndPreparationAsync().ConfigureAwait(false);
                }
            }
        }

        if (!retry || !string.Equals(next, _boundTarget, StringComparison.Ordinal))
        {
            ClearRetryPath();
        }

        if (_boundTarget is { } previous && previous != next)
        {
            var choices = VpnNodeSelections.For(_store);
            choices.Clear(previous);
        }
        if (!retry)
        {
            _failedVpn = null;
        }

        _desiredConnected = true;
        _boundTarget = next;
        _boundStatus = ConnectionStatus.Connecting;
        _connectFailed = false;
        _queuedDial = attempt;
        var work = ConnectInBackgroundAsync(_connectWork, attempt, next, failedProfile);
        _connectWork = work;
        _ = work.ContinueWith(_ => _supervisorWake.Wake(), CancellationToken.None,
            TaskContinuationOptions.ExecuteSynchronously, TaskScheduler.Default);
        await PushAsync(ct).ConfigureAwait(false);
        return new IpcAck(true, "connecting");
    }

    private async Task<IpcAck> ProtectionUnavailableAsync()
    {
        if (!_tunnel.Running)
        {
            ClearRetryPath();
            _desiredConnected = false;
            _connectFailed = true;
            _connectFailReason = nameof(ConnectFailureReason.TrafficProtectionUnavailable);
            _connectFailDetail = string.Empty;
            _boundStatus = ConnectionStatus.Failed;
            await PushAsync(CancellationToken.None).ConfigureAwait(false);
        }

        var message = IpcMessage.Key("TrafficProtection_Unavailable");
        return new IpcAck(false, message);
    }

    private async Task AllowProfileAsync(string text, CancellationToken ct)
    {
        if (XrayClientProfile.Read(text) is { } profile)
        {
            foreach (var endpoint in profile.Servers)
            {
                await _handoff.AllowAsync(endpoint.IdnHost, endpoint.Port, ct).ConfigureAwait(false);
            }

            return;
        }

        var host = ConfigServices.Host(text);
        var port = ConfigServices.EndpointPort(text);
        await _handoff.AllowAsync(host, port, ct).ConfigureAwait(false);
    }

    private async Task AllowHelloAsync(string name, string text, CancellationToken ct)
    {
        var target = await XrayOrigin.TargetAsync(_store, name, text, ct).ConfigureAwait(false);
        if (target is SignedXrayTarget signed && Uri.TryCreate(signed.Ticket.Address, UriKind.Absolute, out var address))
        {
            await _handoff.AllowAsync(address.IdnHost, address.Port, ct, httpsOnly: true).ConfigureAwait(false);
        }
        else if (target is ServiceTarget service)
        {
            var transport = await _store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            var offer = await _offers.OfferAsync(name, text, ct).ConfigureAwait(false);
            var advertised = offer.ServicesPort();
            var ports = new[] { service.Port, transport?.ServicesPort ?? 0, advertised };
            foreach (var port in ports.Distinct())
            {
                await _handoff.AllowAsync(service.Host, port, ct, httpsOnly: true).ConfigureAwait(false);
            }
        }
    }

    private async Task<IpcAck> RoutesUnavailableAsync()
    {
        await _handoff.EndPreparationAsync().ConfigureAwait(false);
        ClearRetryPath();
        _desiredConnected = false;
        _connectFailed = true;
        _connectFailReason = nameof(ConnectFailureReason.ServerRoutesUnavailable);
        _boundStatus = ConnectionStatus.Failed;
        await PushAsync(CancellationToken.None).ConfigureAwait(false);
        var message = IpcMessage.Key(OfferedRoutes.Unavailable);
        return new IpcAck(false, message);
    }

    private async Task ConnectInBackgroundAsync(
        Task previous,
        CancellationTokenSource attempt,
        string? target,
        string? failedProfile)
    {
        await Task.Yield();
        try
        {
            await previous.ConfigureAwait(false);
            await GatedAsync(async () =>
            {
                try
                {
                    if (_queuedDial != attempt)
                    {
                        return;
                    }

                    _queuedDial = null;
                    attempt.Token.ThrowIfCancellationRequested();
                    await ConnectPersonalProfilesAsync(target, failedProfile, attempt.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (attempt.IsCancellationRequested)
                {
                    _desiredConnected = false;
                    ClearRetryPath();
                    await _tunnel.DownAsync(CancellationToken.None).ConfigureAwait(false);
                    await _handoff.EndPreparationAsync().ConfigureAwait(false);
                    StopLossProbe();
                    _session.Closed();
                    if (_boundTarget is { } cancelled)
                    {
                        var choices = VpnNodeSelections.For(_store);
                        choices.Clear(cancelled);
                    }

                    _activeVpnNode = null;
                    _boundTarget = null;
                    _boundStatus = ConnectionStatus.Disconnected;
                    await PushAsync(CancellationToken.None).ConfigureAwait(false);
                }
                catch (Exception ex)
                {
                    _log.Error("agent", "connection preparation failed", ex);
                    await _handoff.EndPreparationAsync().ConfigureAwait(false);
                    ClearRetryPath();
                    _connectFailed = true;
                    _connectFailReason = nameof(ConnectFailureReason.TunnelSetupFailed);
                    _connectFailDetail = ex.Message;
                    _boundStatus = ConnectionStatus.Failed;
                    await PushAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "connection preparation stopped", ex);
        }
        finally
        {
            _connectionPreparation.End(attempt);
        }
    }

    private async Task<IpcAck> ChangeConnectionAsync(
        string desired,
        CancellationToken ct,
        string? target = null,
        bool keepGuard = false,
        bool keepSelection = false,
        bool hasBackup = false)
    {
        if (desired == "disconnect")
        {
            _queuedDial = null;
            if (!keepSelection && _boundTarget is { } stopped)
            {
                var stoppedChoices = VpnNodeSelections.For(_store);
                stoppedChoices.Clear(stopped);
            }

            _activeVpnNode = null;
            _failedVpn = null;
            if (keepGuard)
            {
                _hold.Stalled();
            }
            else
            {
                await _handoff.EndAsync().ConfigureAwait(false);
                _hold.Released();
            }
            _recovery.Held = false;
            _heldUnanswered = false;
            _desiredConnected = false;
            ClearRetryPath();
            _restartRequired = false;
            _handshakeDueUtc = DateTime.MaxValue;
            _boundStatus = ConnectionStatus.Disconnecting;
            await PushAsync(ct).ConfigureAwait(false);
            await _tunnel.DownAsync(ct).ConfigureAwait(false);
            StopLossProbe();
            _session.Closed();
            _boundTarget = null;
            _boundStatus = keepGuard ? ConnectionStatus.Connecting : ConnectionStatus.Disconnected;
            await PushAsync(ct).ConfigureAwait(false);
            return Ok();
        }

        if (desired != "connect")
        {
            return new IpcAck(false, $"unknown connection state '{desired}'");
        }

        var configName = target ?? _selectedTarget;
        ct.ThrowIfCancellationRequested();
        if (configName is not null && _handoff.Active && _offers.Importing(configName))
        {
            var names = new[] { configName };
            await AllowPublisherAsync(null, names).ConfigureAwait(false);
        }

        if (configName is not null && !await _offers.WaitForImportAsync(configName, ct).ConfigureAwait(false))
        {
            return await RoutesUnavailableAsync().ConfigureAwait(false);
        }

        var config = configName is null ? null : await _store.GetConfigTextAsync(configName, ct).ConfigureAwait(false);
        if (configName is null || config is null)
        {
            await _handoff.EndPreparationAsync().ConfigureAwait(false);
            ClearRetryPath();
            _connectFailed = true;
            _connectFailReason = (configName is null ? ConnectFailureReason.NoTargetSelected : ConnectFailureReason.ConfigMissing).ToString();
            _connectFailDetail = "no configuration";
            _boundStatus = ConnectionStatus.Failed;
            await PushAsync(ct).ConfigureAwait(false);
            return new IpcAck(false, configName is null ? "no configuration is selected" : $"configuration '{configName}' not found");
        }

        _desiredConnected = true;
        _connectFailed = false;
        _restartRequired = false;
        _gaveUpLogged = false;
        _connectFailReason = string.Empty;
        _connectFailDetail = string.Empty;
        _boundTarget = configName;
        _boundStatus = ConnectionStatus.Connecting;
        await PushAsync(ct).ConfigureAwait(false);

        if (_handoff.Active)
        {
            StopLossProbe();
            await _tunnel.DownAsync(CancellationToken.None).ConfigureAwait(false);
            await AllowProfileAsync(config, ct).ConfigureAwait(false);
            await AllowHelloAsync(configName, config, ct).ConfigureAwait(false);
        }

        var offer = ServerOffer.None;
        try
        {
            offer = await _offers.BeforeConnectAsync(configName, config, OfferChangedAsync, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message == OfferedRoutes.Unavailable)
        {
            _log.Error("agent", "server routes unavailable", ex);
            return await RoutesUnavailableAsync().ConfigureAwait(false);
        }

        ct.ThrowIfCancellationRequested();
        await KeepServerListsAsync(configName, ct).ConfigureAwait(false);
        var routing = await TunnelRouting.LoadAsync(_store, configName, ct).ConfigureAwait(false);
        var configDns = await _store.GetConfigDnsAsync(configName, ct).ConfigureAwait(false);
        var configTransport = await _store.GetConfigTransportAsync(configName, ct).ConfigureAwait(false);
        var applied = ClientProfileSettings.Resolve(configName, config, configTransport, configDns, offer);
        configTransport = applied.Transport;
        configDns = applied.Dns;
        _hold.Set(configTransport?.HoldTraffic ?? true);
        _hold.Dialled();
        _recovery.Held = _hold.Active;
        _heldUnanswered = false;
        var catalog = TransportProxyCatalog.For(_store);
        var isXray = XrayClientProfile.IsConfig(config);
        var candidates = isXray ? null : await catalog.FailoverAsync(configName, ct).ConfigureAwait(false);
        var options = TunnelOptions.Read(configDns?.Servers, _routeTtlSeconds, configTransport, _dnsTransport) with
        {
            Offer = offer, Dns = configDns, ProxyChosen = true,
            DnsLocked = applied.Locked.HasFlag(ProfileChoice.Dns),
        };
        _tunnel.SetRouteMemory(new StoredRouteMemory(_store, configName, routing.TunnelApps, routing.ProxyDomains, routing.DirectDomains, routing.BlockDomains));
        _tunnel.FrontAsker = Asker(configName, config);
        var nodes = isXray ? Array.Empty<LinkedVpnNode>()
            : await LinkedVpn.DialNodesAsync(_store, configName, config, ct).ConfigureAwait(false);
        var handshaken = candidates is not null;
        var activeText = config;
        var previous = _failedVpn;
        _failedVpn = null;
        var failure = default(TunnelFailure?);
        var choices = VpnNodeSelections.For(_store);
        var selection = choices.Get(configName);
        _activeVpnNode = null;
        if (nodes.Length > 1 || selection is not null)
        {
            var result = await LinkedVpnDial.RunAsync(nodes, AttemptAsync, ct, previous, selection, OnFallback).ConfigureAwait(false);
            if (!result.Up)
            {
                if (_tunnel.Running)
                {
                    StopLossProbe();
                    await _tunnel.DownAsync(CancellationToken.None).ConfigureAwait(false);
                }

                failure = new TunnelFailure(result.Reason, result.Detail);
            }

            handshaken = result.Up;
        }
        else
        {
            failure = await StartOriginalAsync(configName, config, routing, options, candidates, catalog, ct).ConfigureAwait(false);
        }

        void OnFallback()
        {
            choices.ClearManual(configName, selection);
        }

        async Task<DialOutcome> AttemptAsync(LinkedVpnNode node, CancellationToken token)
        {
            await _handoff.AllowAsync(node.Host, node.Port, token).ConfigureAwait(false);
            var text = await LinkedVpn.ResolveAsync(_store, configName, config, node.Id, token).ConfigureAwait(false);
            if (text is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.UnderlayUnreachable);
            }

            var up = false;
            try
            {
                var error = node.Original
                    ? await StartOriginalAsync(configName, config, routing, options, candidates, catalog, token).ConfigureAwait(false)
                    : await _tunnel.UpAsync(text, routing, options with { Offer = null, Proxy = null }, token).ConfigureAwait(false);
                if (error is { } failed)
                {
                    return DialOutcome.Failed(failed.Reason, failed.Detail);
                }

                if (!node.Original || candidates is null)
                {
                    for (var pass = 0; pass < 4; pass++)
                    {
                        if (await FirstHandshakeAsync(token).ConfigureAwait(false))
                        {
                            up = true;
                            break;
                        }
                    }
                }
                else
                {
                    up = true;
                }

                if (!up)
                {
                    return DialOutcome.Failed(ConnectFailureReason.NoHandshake);
                }

                activeText = text;
                token.ThrowIfCancellationRequested();
                _activeVpnNode = new VpnPriorityEntry(node.Id, node.Host, node.Port);
                _recovery.Reset();
                return DialOutcome.Raised;
            }
            finally
            {
                if (!up)
                {
                    await _tunnel.DownAsync(CancellationToken.None).ConfigureAwait(false);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        if (failure is null && !isXray)
        {
            StartLossProbe(activeText);
        }

        var answered = failure is null && (_tunnel.XrayReady || handshaken || await FirstHandshakeAsync(ct).ConfigureAwait(false));
        if (failure is null && !answered && hasBackup)
        {
            for (var pass = 0; pass < 3 && !answered; pass++)
            {
                answered = await FirstHandshakeAsync(ct).ConfigureAwait(false);
            }

            if (!answered)
            {
                failure = new TunnelFailure(ConnectFailureReason.NoHandshake, "no handshake");
            }
        }

        if (failure is { } refusal)
        {
            if (hasBackup && DialPathProbe.IsNetworkFailure(refusal.Reason))
            {
                _connectFailReason = refusal.Reason.ToString();
                StopLossProbe();
                if (_tunnel.Running)
                {
                    await _tunnel.DownAsync(CancellationToken.None).ConfigureAwait(false);
                }

                return new IpcAck(false, refusal.Detail);
            }

            await _handoff.EndPreparationAsync().ConfigureAwait(false);
            if (DialPathProbe.IsNetworkFailure(refusal.Reason))
            {
                _retryAttempt++;
            }
            else
            {
                ClearRetryPath();
            }

            _connectFailed = true;
            _connectFailReason = refusal.Reason.ToString();
            if (AdmissionFailure.IsDenied(refusal.Reason))
            {
                _desiredConnected = false;
            }

            _connectFailDetail = refusal.Detail;
            _boundStatus = ConnectionStatus.Failed;
            _nextRetryUtc = DateTime.UtcNow.AddSeconds(_reconnectIntervalSeconds);
            await PushAsync(ct).ConfigureAwait(false);
            return new IpcAck(false, refusal.Detail);
        }

        if (answered)
        {
            _boundStatus = ConnectionStatus.Connected;
            await _handoff.EndAsync().ConfigureAwait(false);
            if (OnOriginal)
            {
                _offers.WarmFresh(configName, config, OfferChangedAsync, CancellationToken.None);
            }
            else
            {
                OnVpnOfferReceived(configName);
            }

            Stood();
            FindAppsLater();
            _log.Info("agent", $"connected: {_boundTarget}");
            _session.Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), _boundTarget ?? string.Empty);
            await PushAsync(ct).ConfigureAwait(false);
            return Ok();
        }

        ct.ThrowIfCancellationRequested();
        // The interface stands from the moment the engine starts, and nothing has answered on it yet; the
        // supervisor carries the state from here.
        _handshakeDueUtc = DateTime.UtcNow.AddSeconds(HandshakeWaitSeconds);
        _log.Info("agent", $"{_boundTarget}: the interface is up, waiting for the server's first answer");
        await PushAsync(ct).ConfigureAwait(false);
        return new IpcAck(true, IpcMessage.Key("Agent_ConnectWaiting"));
    }

    private async Task<TunnelFailure?> StartOriginalAsync(
        string configName,
        string config,
        TunnelRouting routing,
        TunnelOptions options,
        IReadOnlyList<ProxyReference>? candidates,
        TransportProxyCatalog catalog,
        CancellationToken ct)
    {
        var offer = options.Offer ?? ServerOffer.None;
        try
        {
            config = await _offers.AuthorizeConnectionAsync(configName, config, offer, ct).ConfigureAwait(false);
        }
        catch (AdmissionException ex)
        {
            _log.Error("agent", "connection admission denied", ex);
            var message = IpcMessage.Key(ex.Message);
            return new TunnelFailure(ex.Reason, message);
        }

        if (XrayClientProfile.IsConfig(config))
        {
            return await _tunnel.UpAsync(config, routing, options, ct).ConfigureAwait(false);
        }

        var failure = default(TunnelFailure?);
        if (candidates is null)
        {
            var pickedProxy = await ResolveTransportAsync(configName, ct).ConfigureAwait(false);
            if (pickedProxy.Proxy?.Record.Proxy is { } proxy)
            {
                await _handoff.AllowAsync(proxy.Host, proxy.Port, ct).ConfigureAwait(false);
            }

            failure = pickedProxy.Refusal ?? await _tunnel.UpAsync(config, routing, options with { Proxy = pickedProxy.Proxy }, ct).ConfigureAwait(false);
        }
        else
        {
            var outcome = await ProxyFailover.RunAsync(candidates, async (reference, token) =>
            {
                var selected = await catalog.ResolveCandidateAsync(configName, reference, token).ConfigureAwait(false);
                await _handoff.AllowAsync(selected.Record.Proxy.Host, selected.Record.Proxy.Port, token).ConfigureAwait(false);
                var raised = false;
                try
                {
                    if (await _tunnel.UpAsync(config, routing, options with { Proxy = selected }, token).ConfigureAwait(false) is { } refused)
                    {
                        return DialOutcome.Failed(refused.Reason, refused.Detail);
                    }

                    while (!token.IsCancellationRequested)
                    {
                        if (await FirstHandshakeAsync(token).ConfigureAwait(false))
                        {
                            raised = true;
                            return DialOutcome.Raised;
                        }
                    }

                    token.ThrowIfCancellationRequested();
                    return DialOutcome.Failed(ConnectFailureReason.NoHandshake);
                }
                finally
                {
                    if (!raised)
                    {
                        await _tunnel.DownAsync(CancellationToken.None).ConfigureAwait(false);
                    }
                }
            }, (reference, result) => _log.Warn("agent", $"{configName}: proxy {reference.Source}/{reference.Id} failed with {result.Reason}"), ct).ConfigureAwait(false);
            if (!outcome.Up)
            {
                failure = new TunnelFailure(outcome.Reason, outcome.Detail);
            }
        }

        return failure;
    }

    private async Task ServerRoutingChangedAsync(CancellationToken session)
    {
        if (!session.IsCancellationRequested && _boundTarget is { Length: > 0 } config)
        {
            var text = await _store.GetConfigTextAsync(config, session).ConfigureAwait(false);
            _offers.WarmFresh(config, text, OfferChangedAsync, session);
        }
    }

    private async Task<IpcAck> ResetHelloCacheAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count != 1 || await _store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false) is not { } text)
        {
            return new IpcAck(false, "unknown-config");
        }

        var connected = await _offers.OfferAsync(args[0], text, ct).ConfigureAwait(false);
        await ServerOfferStore.ResetAsync(_store, args[0], ct).ConfigureAwait(false);
        _offers.WarmFresh(args[0], text, OfferChangedAsync, CancellationToken.None, connected);
        return Ok();
    }

    // Takes the session down on the signal of its server, the way the command of the user does.
    private Task ServerAskedDownAsync(CancellationToken session)
    {
        return GatedAsync(
            async () =>
            {
                if (session.IsCancellationRequested || !_tunnel.Running)
                {
                    return;
                }

                _log.Info("agent", $"{_boundTarget}: disconnecting on the signal of the server");
                await SetConnectionAsync("disconnect", CancellationToken.None).ConfigureAwait(false);
            },
            CancellationToken.None);
    }

    // Asks the server of a config where the websocket front of its tunnel stands now.
    private Func<CancellationToken, Task<WsEndpoint?>> Asker(string name, string text) =>
        async session =>
        {
            await _offers.AskAsync(name, text, session).ConfigureAwait(false);
            var selected = await TransportProxyCatalog.For(_store).ResolveAsync(name, session).ConfigureAwait(false);
            return selected?.Record.Proxy.Transport == "websocket" ? WsEndpoint.From(selected) : null;
        };

    private async Task<(ResolvedTransportProxy? Proxy, TunnelFailure? Refusal)> ResolveTransportAsync(string name, CancellationToken ct)
    {
        try
        {
            return (await TransportProxyCatalog.For(_store).ResolveAsync(name, ct).ConfigureAwait(false), null);
        }
        catch (Exception ex) when (ex is TransportProxyFault or InvalidDataException or JsonException)
        {
            _log.Error("tunnel", "the selected transport proxy could not be resolved", ex);
            var code = ex is TransportProxyFault fault ? fault.Code : "proxy-catalog-invalid";
            return (null, new TunnelFailure(TransportProxyProbes.FailureReason(code), code));
        }
    }

    // Dials the session again when its server offers no websocket front any more, so the tunnel goes without one.
    private Task FrontGoneAsync()
    {
        return GatedAsync(
            async () =>
            {
                if (!_tunnel.Running || !_tunnel.Carried)
                {
                    return;
                }

                if (!string.Equals(_boundTarget, _selectedTarget, StringComparison.Ordinal))
                {
                    _restartRequired = true;
                    _log.Info("agent", $"{_boundTarget}: its server offers no websocket front any more; the tunnel goes without it on the next connect");
                    return;
                }

                _log.Info("agent", $"{_boundTarget}: its server offers no websocket front any more; reconnecting now, without the websocket");
                await SetConnectionAsync("disconnect", CancellationToken.None, keepSelection: true).ConfigureAwait(false);
                await SetConnectionAsync("connect", CancellationToken.None).ConfigureAwait(false);
            },
            CancellationToken.None);
    }

    // Notes a session that came up, for the leak guard and for the ladder.
    private void Stood()
    {
        ClearRetryPath();
        _hold.Raised();
        _recovery.Held = _hold.Active;
        _heldUnanswered = false;
        CheckPendingVpnNode();
        _ = KeepBasesAsync();
    }

    // Keeps the addresses of the bases of rules and updates while the tunnel carries, to knock at them once it stops.
    private async Task KeepBasesAsync()
    {
        try
        {
            var sources = await _store.ListGeoSourcesAsync(CancellationToken.None).ConfigureAwait(false);
            _bases = await LinkCause.ResolveAsync([.. sources.Select(source => source.Url), LinkCause.UpdateBase], CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("agent", $"the addresses of the bases of rules and updates were not kept: {ex.Message}");
        }
    }

    // Writes to the journal, at the level it keeps by default, where a tunnel that stopped carrying is broken, from
    // knocks outside it.
    private async Task TellCauseAsync(PeerCounters peer)
    {
        try
        {
            var config = _boundTarget ?? string.Empty;
            var text = await _store.GetConfigTextAsync(config, CancellationToken.None).ConfigureAwait(false) ?? string.Empty;
            var transport = await _store.GetConfigTransportAsync(config, CancellationToken.None).ConfigureAwait(false);
            var carrier = await ServerProbe.EndpointAsync(_store, config, text, transport, CancellationToken.None).ConfigureAwait(false);
            var device = await _tunnel.PhysicalDeviceAsync(CancellationToken.None).ConfigureAwait(false);
            var options = new LinkCauseOptions(
                device is not null,
                LocalGateway.Find(),
                System.Net.IPAddress.TryParse(_tunnel.EndpointAddress, out var server) ? server : null,
                carrier.Port > 0 ? carrier.Port : ConfigServices.Target(text)?.Port ?? 0,
                _bases,
                HandshakeSeconds(peer),
                device is null ? null : PhysicalPath.Bypass(device));
            var report = await LinkCause.FindAsync(options, CancellationToken.None).ConfigureAwait(false);
            _log.Error("link", $"the tunnel carries nothing: {report.Text} ({report.Cause})");
        }
        catch (Exception ex)
        {
            _log.Warn("agent", $"where the tunnel is broken was not found: {ex.Message}");
        }
    }

    // Waits out the peer's first answer while the connect still holds the floor: a server that is there answers
    // in well under a second.
    private async Task<bool> FirstHandshakeAsync(CancellationToken ct)
    {
        for (var attempt = 0; attempt < HandshakeGraceSeconds * 4; attempt++)
        {
            if (await _tunnel.PeerCountersAsync(ct).ConfigureAwait(false) is { HandshakeUnix: > 0 })
            {
                return true;
            }

            await Task.Delay(250, ct).ConfigureAwait(false);
        }

        return false;
    }

    private async Task<IpcAck> AddSubscriptionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var outcome = await Subscriptions().AddAsync(args, ct).ConfigureAwait(false);
        if (!outcome.Ack.Ok && !outcome.Ack.SubscriptionSaved)
        {
            if (outcome.Foreign)
            {
                _log.Warn("sub", $"subscription {outcome.Name} refused: {SubscriptionCodec.AddressName(args[0])} is not an AmneziaGeo panel");
            }

            return outcome.Ack;
        }

        _log.Info("sub", $"subscription {outcome.Name} brought in {outcome.Added} configuration(s)");

        // A first import is ready to dial: it takes the selection while there is none.
        if (_selectedTarget is null
            && await Subscriptions().MembersAsync(outcome.Name, ct).ConfigureAwait(false) is [var first, ..])
        {
            await GatedAsync(() => _selectedTarget is null ? StoreSelectedTargetAsync(first, ct) : Task.CompletedTask, ct).ConfigureAwait(false);
        }

        await PushAsync(ct).ConfigureAwait(false);
        return outcome.Ack;
    }

    private async Task<IpcAck> ApplyConfigurationUpdateAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var outcome = await Subscriptions().ApplyAsync(args, ct).ConfigureAwait(false);
        await GatedAsync(() => FlagRewrittenAsync(outcome, ct), ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return outcome.Ack;
    }

    private async Task CheckConfigurationUpdatesAsync(string config)
    {
        try
        {
            var outcome = await Subscriptions().CheckForConfigAsync(config, CancellationToken.None, _subscriptionAutoRefresh).ConfigureAwait(false);
            await GatedAsync(() => FlagRewrittenAsync(outcome, CancellationToken.None), CancellationToken.None).ConfigureAwait(false);
            await PushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("sub", "configuration updates could not be checked", ex);
        }
    }

    private async Task<IpcAck> RefreshSubscriptionAsync(IpcCommand command, CancellationToken ct)
    {
        var service = Subscriptions();
        var retry = command.Op == IpcContract.OpRetrySubscriptionProfile;
        if (!retry)
        {
            var every = await OfferTargetsAsync(ct).ConfigureAwait(false);
            var targets = await service.HelloTargetsAsync(command.Args, every, ct).ConfigureAwait(false);
            await _offers.AskEachAsync(targets, OfferChangedAsync, ct).ConfigureAwait(false);
        }

        var outcome = retry
            ? await service.RetryProfileAsync(command.Args, ct).ConfigureAwait(false)
            : await service.RefreshAsync(command.Args, ct).ConfigureAwait(false);
        await GatedAsync(() => FlagRewrittenAsync(outcome, ct), ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return retry ? outcome.Ack : await AskNewServersAsync(outcome.Ack, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> RemoveSubscriptionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var ack = await Subscriptions().RemoveAsync(args, _tunnel.Running && _boundTarget is { Length: > 0 } ? [_boundTarget] : [], ct).ConfigureAwait(false);
        if (ack.Ok)
        {
            await PushAsync(ct).ConfigureAwait(false);
        }

        return ack;
    }

    private void OnSubscriptionUpdateNeeded(string name) => _linkedChanges.SignalChange();

    private async Task WatchLinkedChangesAsync(CancellationToken ct)
    {
        _store.SubscriptionsChanged += _linkedChanges.SignalChange;
        NetworkChange.NetworkAddressChanged += OnNetworkChanged;
        try
        {
            await _linkedChanges.RunScheduledAsync(WatchRound,
                ex => _log.Error("sub", "subscription notifications could not be checked", ex), ct,
                reconcileWhenIdle: false).ConfigureAwait(false);
        }
        finally
        {
            NetworkChange.NetworkAddressChanged -= OnNetworkChanged;
            _store.SubscriptionsChanged -= _linkedChanges.SignalChange;
        }

        void OnNetworkChanged(object? sender, EventArgs args) => _linkedChanges.SignalChange();

        Task<DateTimeOffset?> WatchRound(CancellationToken changed, CancellationToken token)
        {
            var subscriptions = Subscriptions();
            return subscriptions.WatchLinkedChangesAsync(_ => Task.FromResult(_subscriptionAutoRefresh),
                outcome => SubscriptionRefreshedAsync(outcome, token), token, changed, _offers);
        }
    }

    private async Task SubscriptionRefreshedAsync(SubscriptionOutcome outcome, CancellationToken ct)
    {
        if (!outcome.Ack.Ok)
        {
            _log.Warn("sub", $"subscription {outcome.Name} could not be refreshed");
        }

        await GatedAsync(() => FlagRewrittenAsync(outcome, ct, automatic: true), ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
    }

    private async Task RefreshSubscriptionsAsync(CancellationToken ct)
    {
        var initial = true;
        _store.SubscriptionsChanged += WakeSubscriptionSchedule;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = Timeout.InfiniteTimeSpan;
                if (_subscriptionAutoRefresh)
                {
                    _refreshingSubscriptions.Value = true;
                    try
                    {
                        var subscriptions = Subscriptions();
                        var hours = _subscriptionIntervalHours;
                        if (initial)
                        {
                            var targets = await OfferTargetsAsync(ct).ConfigureAwait(false);
                            await subscriptions.AutoRefreshAsync(hours, initial, _offers, targets,
                                OfferSettingsChangedAsync, outcome => SubscriptionRefreshedAsync(outcome, ct), ct).ConfigureAwait(false);
                            initial = false;
                        }

                        var next = await subscriptions.RefreshDueAsync(hours, _offers, OfferSettingsChangedAsync,
                            outcome => SubscriptionRefreshedAsync(outcome, ct), ct).ConfigureAwait(false);
                        if (next is { } deadline)
                        {
                            var remaining = deadline - DateTimeOffset.UtcNow;
                            var ticks = Math.Clamp(remaining.Ticks, TimeSpan.TicksPerSecond, TimeSpan.TicksPerDay * 7);
                            delay = TimeSpan.FromTicks(ticks);
                        }
                    }
                    catch (Exception ex) when (ex is not OperationCanceledException)
                    {
                        _log.Error("sub", "automatic configuration refresh failed", ex);
                        delay = TimeSpan.FromMinutes(15);
                    }
                    finally
                    {
                        _refreshingSubscriptions.Value = false;
                    }
                }

                await _subscriptionWake.WaitAsync(delay, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _store.SubscriptionsChanged -= WakeSubscriptionSchedule;
        }
    }

    private void WakeSubscriptionSchedule()
    {
        if (!_refreshingSubscriptions.Value)
        {
            _subscriptionWake.Wake();
        }
    }

    // A rewritten text applies on a fresh tunnel; dial the running target again as soon as it is rewritten.
    private async Task FlagRewrittenAsync(SubscriptionOutcome outcome, CancellationToken ct, bool automatic = false)
    {
        // Подписка снесла работающую конфигурацию - держать туннель не на чем.
        if (_tunnel.Running && _boundTarget is { Length: > 0 } bound
            && await _store.GetConfigTextAsync(bound, ct).ConfigureAwait(false) is null)
        {
            _log.Info("sub", "the subscription dropped the running configuration; disconnecting");
            await SetConnectionAsync("disconnect", ct).ConfigureAwait(false);
            return;
        }

        if (!_desiredConnected)
        {
            return;
        }

        var dialled = _boundTarget ?? _selectedTarget;
        if (!outcome.Reconnect.Any(name => string.Equals(name, dialled, StringComparison.Ordinal)))
        {
            return;
        }

        // Выбор успели увести на другую конфигурацию - переподключение остаётся за пользователем.
        if (!automatic && !string.Equals(dialled, _selectedTarget, StringComparison.Ordinal))
        {
            _restartRequired = true;
            _log.Info("sub", "the subscription rewrote the running configuration; it applies on the next connect");
            return;
        }

        _log.Info("sub", "the subscription rewrote the running configuration; dialling it again");
        await SetConnectionAsync("disconnect", ct, keepSelection: true).ConfigureAwait(false);
        await SetConnectionAsync("connect", ct, dialled).ConfigureAwait(false);
    }

    private SubscriptionService Subscriptions()
    {
        return new SubscriptionService(_geoHttp, _store, _subscriptionLibrary)
        {
            XrayImportEnabled = LinuxXrayProcess.Available,
            Offers = _offers,
        };
    }

    private async Task WithdrawProfilesAsync(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<string> names,
        IReadOnlyList<(string Name, int? Priority)> backups)
    {
        var token = CancellationToken.None;
        var active = _boundTarget is { } bound && names.Contains(bound) && (_desiredConnected || _tunnel.Running);
        if (active)
        {
            _connectionPreparation.Cancel();
            var protect = _handoff.Active || _hold.Active && await _handoff.BeginAsync().ConfigureAwait(false);
            await ChangeConnectionAsync("disconnect", token, keepGuard: protect).ConfigureAwait(false);
            _awaitingBackup = protect ? source : null;
        }

        foreach (var name in names)
        {
            await _store.WithdrawConfigAsync(name, token).ConfigureAwait(false);
        }

        if (_selectedTarget is { } selected && names.Contains(selected))
        {
            await StoreSelectedTargetAsync(null, token).ConfigureAwait(false);
        }

        if (active)
        {
            await ResumeProfileAsync(source, backups, immediate: true).ConfigureAwait(false);
            if (_handoff.Active)
            {
                await AllowPublisherAsync(source, names).ConfigureAwait(false);
            }
        }
    }

    private async Task AllowPublisherAsync(
        (Guid Issuer, Guid Subscription)? source,
        IReadOnlyList<string> names)
    {
        var timeout = TimeSpan.FromSeconds(4);
        using var limit = new CancellationTokenSource(timeout);
        var ct = limit.Token;
        try
        {
            var members = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var owner = members.FirstOrDefault(member => member.Present && names.Contains(member.ConfigName));
            var sources = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var held = sources.FirstOrDefault(item => item.Name == owner?.Subscription);
            if (held?.Personal is not { } state)
            {
                return;
            }

            var invitation = PersonalInvitation.Parse(state.Invitation);
            if (source is { } expected &&
                (invitation.Issuer != expected.Issuer || invitation.Subscription != expected.Subscription))
            {
                return;
            }

            var endpointUri = invitation.Endpoint;
            await _handoff.AllowAsync(endpointUri.IdnHost, endpointUri.Port, ct, httpsOnly: true).ConfigureAwait(false);
            if (state.Envelope.Length == 0)
            {
                return;
            }

            var bytes = Encoding.UTF8.GetBytes(state.Envelope);
            var verified = PersonalCodec.Verify(invitation, bytes, held.Offered, state.Device, state.Version, held.Offered);
            var addresses = verified.Mirrors.Distinct(StringComparer.Ordinal);
            foreach (var address in addresses)
            {
                var endpoint = new Uri(address);
                await _handoff.AllowAsync(endpoint.IdnHost, endpoint.Port, ct, httpsOnly: true).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested)
        {
            _log.Error("sub", "publisher lookup timed out during VPN handoff", ex);
        }
    }

    private async Task ResumeProfileAsync(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<(string Name, int? Priority)> backups,
        bool immediate = false)
    {
        if (!immediate && (_awaitingBackup != source || !_handoff.Active || _desiredConnected || _tunnel.Running))
        {
            return;
        }

        var token = CancellationToken.None;
        foreach (var backup in backups.Where(item => item.Priority.HasValue).OrderBy(item => item.Priority))
        {
            var text = await _store.GetConfigTextAsync(backup.Name, token).ConfigureAwait(false);
            if (text is null || !LinuxXrayProcess.Available && XrayClientProfile.IsConfig(text))
            {
                continue;
            }

            if (_selectedTarget is null)
            {
                await StoreSelectedTargetAsync(backup.Name, token).ConfigureAwait(false);
                _personalReconnect.Recovered(source, backup.Priority);
            }

            await SetConnectionAsync("connect", token, backup.Name).ConfigureAwait(false);
            return;
        }
    }

    private sealed class StoreLibrary : ISubscriptionLibrary, IPersonalRuntime, IPersonalRecovery
    {
        private readonly LinuxAgent agent;

        /// <summary>
        /// ctor
        /// </summary>
        public StoreLibrary(LinuxAgent owner)
        {
            agent = owner;
        }

        public bool IsRunning(string name) =>
            (agent._desiredConnected || agent._tunnel.Running) && agent._boundTarget == name;

        public Task WithdrawAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<string> names,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            return agent.GatedAsync(() => agent.WithdrawProfilesAsync(source, names, backups), ct);
        }

        public Task ResumeAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            return agent.GatedAsync(() => agent.ResumeProfileAsync(source, backups), ct);
        }

        public async Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct)
        {
            return await agent._store.ListConfigNamesAsync(ct).ConfigureAwait(false);
        }

        public async Task<string?> TextAsync(string name, CancellationToken ct)
        {
            return await agent._store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        }

        public async Task AddAsync(string name, string confText, CancellationToken ct)
        {
            await agent._store.SaveConfigAsync(name, confText, ct).ConfigureAwait(false);
        }

        public async Task EditAsync(string name, string confText, CancellationToken ct)
        {
            await agent._store.SaveConfigAsync(name, confText, ct).ConfigureAwait(false);
        }

        public async Task DropAsync(string name, CancellationToken ct)
        {
            await agent._store.RemoveConfigAsync(name, ct).ConfigureAwait(false);
            var choices = VpnNodeSelections.For(agent._store);
            choices.Clear(name);
            if (string.Equals(name, agent._selectedTarget, StringComparison.Ordinal))
            {
                await agent.StoreSelectedTargetAsync(null, ct).ConfigureAwait(false);
            }
        }

        public async Task RemoveAsync(string name, CancellationToken ct)
        {
            await DropAsync(name, ct).ConfigureAwait(false);
            await agent._store.RemoveTunnelGeoAsync(name, ct).ConfigureAwait(false);
            await agent._store.RemoveConfigTransportAsync(name, ct).ConfigureAwait(false);
            await agent._store.RemoveConfigDnsAsync(name, ct).ConfigureAwait(false);
            await agent._store.RemoveConfigExclusionsAsync(name, ct).ConfigureAwait(false);
            await ConfigForget.CarryAsync(agent._store, name, ct).ConfigureAwait(false);
        }
    }

    private async Task<IpcAck> GetConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        var text = await _store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        return text is null ? NotFound(args[0]) : await ProfileLinkImport.ReadAsync(_store, args, text, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> ImportConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (XrayLinkCodec.IsImportBlocked(args[1], LinuxXrayProcess.Available))
        {
            return ProfileImport.XrayImportRefusal();
        }

        if (!VpnLinkCodec.LooksLikeConf(args[1]) && !XrayClientProfile.TryEndpoint(args[1], out _))
        {
            return new IpcAck(false, "the text is not a WireGuard configuration");
        }

        return await ProfileLinkImport.SaveAsync(_store, args, true, InsertConfigAsync, RefreshOrigin, ct).ConfigureAwait(false);
    }

    private void RefreshOrigin(string name, string text)
    {
        _offers.WarmFresh(name, text, OfferChangedAsync, CancellationToken.None);
    }

    private async Task<IpcAck> InsertConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        // Import creates; replacing the text of an existing configuration is edit-config. Without this an import
        // under a taken name silently overwrote another configuration's keys.
        if (await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_ConfigNameTaken", args[0]));
        }

        var ack = await SaveConfigAsync(args, ct).ConfigureAwait(false);

        // A first import is ready to dial: it takes the selection while there is none.
        if (ack.Ok && _selectedTarget is null)
        {
            await StoreSelectedTargetAsync(args[0], ct).ConfigureAwait(false);
            await PushAsync(ct).ConfigureAwait(false);
        }

        return ack;
    }

    private async Task<IpcAck> EditConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (XrayLinkCodec.IsImportBlocked(args[1], LinuxXrayProcess.Available))
        {
            return ProfileImport.XrayImportRefusal();
        }

        return await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false)
            ? await ProfileLinkImport.SaveAsync(_store, args, false, SaveConfigAsync, RefreshOrigin, ct).ConfigureAwait(false)
            : NotFound(args[0]);
    }

    private async Task<IpcAck> SaveConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        var rejected = RejectBadConfig(args[1]);
        if (rejected is not null)
        {
            return rejected;
        }

        var stored = await _store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        await _store.SaveConfigAsync(args[0], args[1], ct).ConfigureAwait(false);
        FlagEditRestart(args[0], stored, args[1], "the edited configuration applies on the next connect");
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Отбивает конфиг, который движок отверг бы при подъёме туннеля.
    private static IpcAck? RejectBadConfig(string text)
    {
        try
        {
            ProfileImport.Validate(text);
            return null;
        }
        catch (WgConfigFormatException ex)
        {
            return new IpcAck(false, ex.UnknownKey
                ? IpcMessage.Key("Agent_ConfigUnsupportedKey", ex.Offender)
                : IpcMessage.Key("Agent_ConfigRejected", ex.Message));
        }
    }

    private async Task<IpcAck> RemoveConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        if (string.Equals(args[0], _boundTarget, StringComparison.Ordinal) && _tunnel.Running)
        {
            return new IpcAck(false, $"config {args[0]} is running; disconnect first");
        }

        await _store.RemoveConfigAsync(args[0], ct).ConfigureAwait(false);
        var choices = VpnNodeSelections.For(_store);
        choices.Clear(args[0]);
        await _store.RemoveTunnelGeoAsync(args[0], ct).ConfigureAwait(false);
        await _store.RemoveConfigTransportAsync(args[0], ct).ConfigureAwait(false);
        await _store.RemoveConfigDnsAsync(args[0], ct).ConfigureAwait(false);
        await _store.RemoveConfigExclusionsAsync(args[0], ct).ConfigureAwait(false);
        await ConfigForget.CarryAsync(_store, args[0], ct).ConfigureAwait(false);
        if (string.Equals(args[0], _selectedTarget, StringComparison.Ordinal))
        {
            await StoreSelectedTargetAsync(null, ct).ConfigureAwait(false);
        }

        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Stores the order the config list is shown in.
    private async Task<IpcAck> ReorderConfigsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return Fail();
        }

        foreach (var name in args)
        {
            if (!await _store.ConfigExistsAsync(name, ct).ConfigureAwait(false))
            {
                return NotFound(name);
            }
        }

        await _store.SetConfigOrderAsync(args, ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> RenameConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        if (await _store.ConfigExistsAsync(args[1], ct).ConfigureAwait(false))
        {
            return new IpcAck(false, $"'{args[1]}' already exists");
        }

        await _store.RenameConfigAsync(args[0], args[1], ct).ConfigureAwait(false);
        await ConfigRename.CarryAsync(_store, args[0], args[1], ct).ConfigureAwait(false);
        var choices = VpnNodeSelections.For(_store);
        choices.Rename(args[0], args[1]);

        // The live binding follows the rename too: under the old name the next connect, re-dial or routing edit
        // would look for a configuration that is gone, and a subscription refresh would take the running one down.
        if (string.Equals(_selectedTarget, args[0], StringComparison.Ordinal))
        {
            _selectedTarget = args[1];
        }

        if (string.Equals(_boundTarget, args[0], StringComparison.Ordinal))
        {
            _boundTarget = args[1];
        }

        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> CopyConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        var source = await _store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        if (source is null)
        {
            return new IpcAck(false, $"'{args[0]}' not found");
        }

        if (await _store.ConfigExistsAsync(args[1], ct).ConfigureAwait(false))
        {
            return new IpcAck(false, $"'{args[1]}' already exists");
        }

        await _store.SaveConfigAsync(args[1], source, ct).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, args[1], await ConfigRouting.SelectedListAsync(_store, args[0], ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        await TransportProxyPortability.ApplyAsync(_store, args[1],
            await TransportProxyPortability.ExportAsync(_store, args[0], ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> SelectTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var config = args.Count > 0 && args[0].Length > 0 ? args[0] : null;
        if (config is not null && !await _store.ConfigExistsAsync(config, ct).ConfigureAwait(false))
        {
            return NotFound(config);
        }

        // Nothing selected leaves nothing to run: the tunnel bound to the old target goes down with it.
        if (config is null && _tunnel.Running)
        {
            await SetConnectionAsync("disconnect", ct).ConfigureAwait(false);
        }

        Journal(SwitchLog.Config(_selectedTarget, config));
        _awaitingBackup = null;
        await StoreSelectedTargetAsync(config, ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Keeps a switchover in the log whatever the capture floor is.
    private void Journal(string? line)
    {
        if (line is { Length: > 0 })
        {
            _log.Note(SwitchLog.Source, line);
        }
    }

    // The name a routing list id stands for; null id is routing off.
    private async Task<string?> ListNameAsync(long? listId, CancellationToken ct)
    {
        return listId is long id ? (await _store.GetRoutingListStampAsync(id, ct).ConfigureAwait(false))?.Name : null;
    }

    // Stores the selected configuration's routing list.
    private async Task<IpcAck> AssignRoutingAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var listId = args.Count > 0 && long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) && parsed > 0
            ? parsed
            : (long?)null;
        if (listId is not null && await _store.GetRoutingListStampAsync(listId.Value, ct).ConfigureAwait(false) is null)
        {
            return NotFound(args[0]);
        }

        var refusal = await ServerListsOnly.AssignmentRefusalAsync(_store, _selectedTarget, listId, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var currentList = await ConfigRouting.CurrentListAsync(_store, ct).ConfigureAwait(false);
        Journal(SwitchLog.RoutingList(
            await ListNameAsync(currentList, ct).ConfigureAwait(false),
            await ListNameAsync(listId, ct).ConfigureAwait(false)));
        await ConfigRouting.SelectCurrentListAsync(_store, listId, ct).ConfigureAwait(false);
        if (string.Equals(_selectedTarget, _boundTarget, StringComparison.Ordinal))
        {
            await ApplyRoutingAsync(ct).ConfigureAwait(false);
        }
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Hands the edited rules to the running tunnel; what a live session cannot take raises the reconnect banner.
    private async Task ApplyRoutingAsync(CancellationToken ct)
    {
        if (!_tunnel.Running)
        {
            return;
        }

        var routing = await TunnelRouting.LoadAsync(_store, _boundTarget, ct).ConfigureAwait(false);
        if (!_tunnel.ApplyRules(routing))
        {
            _restartRequired = true;
            _log.Info("agent", "the edited rules change the tunnel mode; they apply on the next connect");
        }
    }

    private async Task<IpcAck> SetGeoAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        var applied = await _geo.ApplyAsync(args[0], IsOn(args[1]), [.. args.Skip(2)], ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        var summary = $"{applied.Rules} rules, {applied.Routes} routes, {applied.Domains} domains";
        return new IpcAck(true, applied.Skipped > 0 ? $"{summary}, {applied.Skipped} tokens ignored" : summary);
    }

    private async Task<IpcAck> SetTransportAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        var stored = await _store.GetConfigTransportAsync(args[0], ct).ConfigureAwait(false);
        var mtu = args.Count > 2
            ? int.TryParse(args[2], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsedMtu) ? parsedMtu : 0
            : stored?.Mtu ?? 0;
        if (args.Count > 2 && mtu != 0 && mtu is < MtuModes.MinMtu or > MtuModes.MaxMtu)
        {
            return new IpcAck(false, IpcMessage.Key("Transport_InvalidMtu"));
        }

        var ipv6Mode = args.Count > 3 ? Ipv6Modes.Read(args[3]) : Ipv6Modes.Of(stored);
        if (ipv6Mode is null)
        {
            return new IpcAck(false, "invalid IPv6 mode (auto/on/off)");
        }
        var profileText = await _store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        var ipv6Available = Ipv6Plan.Available(profileText);
        var ipv6 = ipv6Mode == Ipv6Mode.On || ipv6Mode == Ipv6Mode.Auto && ipv6Available;

        // A size sent without a mode stands for a choice of its own.
        var mode = args.Count > 4
            ? MtuModes.Parse(args[4], stored?.MtuMode ?? MtuMode.Auto)
            : mtu > 0 ? MtuMode.Custom : stored?.MtuMode ?? MtuMode.Auto;
        var useRouter = args.Count > 5 ? IsOn(args[5]) : stored?.UseRouter ?? true;
        var allowInbound = args.Count > 6 ? IsOn(args[6]) : stored?.AllowInbound ?? false;
        var inboundNetwork = args.Count > 7 ? IsOn(args[7]) : stored?.InboundNetwork ?? false;
        var useRouting = args.Count > 8 ? IsOn(args[8]) : stored?.UseRouting ?? true;
        if (await ServerListsOnly.RoutingOffRefusalAsync(_store, args[0], useRouting || !(stored?.UseRouting ?? true), ct).ConfigureAwait(false) is { } kept)
        {
            return kept;
        }

        var port = args.Count > 9 ? ConfigTransport.PortSent(args[9]) : stored?.WebSocketPort ?? 0;
        if (port < 0)
        {
            return new IpcAck(false, IpcMessage.Key("Transport_InvalidPort"));
        }

        var host = args.Count > 10 ? args[10].Trim() : stored?.WebSocketHost ?? string.Empty;
        if (!WsEndpoint.Dials(host))
        {
            return new IpcAck(false, IpcMessage.Key("Transport_InvalidHost"));
        }

        var baseTransport = stored ?? new ConfigTransport(args[0], false);
        var webSocketEnabled = IsOn(args[1]);
        var requested = baseTransport.WithTransportSettings(
            webSocketEnabled, mtu, ipv6, ipv6Mode.Value, mode, useRouter, allowInbound, inboundNetwork, useRouting, host, port);
        var transport = await ProfileTransportEdits.MergeAsync(
            _store, stored, requested, args.Count, profileText, ct).ConfigureAwait(false);
        if (transport is null)
        {
            return ProfileTransportEdits.Refused();
        }
        var proxies = TransportProxyCatalog.For(_store);
        await proxies.EnsureSelectionAsync(args[0], ct).ConfigureAwait(false);
        var proxyChanges = await TransportProxyChanges.CaptureAsync(_store,
            _tunnel.Running && _boundTarget == args[0] ? [args[0]] : [], ct).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        await proxies.LegacySettingsAsync(args[0], stored, transport, args.Count > 11 && args[11] == "legacy", ct).ConfigureAwait(false);
        if (stored?.AllowInbound != allowInbound || stored?.InboundNetwork != inboundNetwork)
        {
            await ApplyInboundAsync(args[0], transport, ct).ConfigureAwait(false);
        }

        FlagTransportRestart(args[0], stored, transport, ipv6Available);
        if (_tunnel.Running && _boundTarget == args[0] && (await proxyChanges.ChangedAsync(ct).ConfigureAwait(false)).Count > 0)
        {
            _restartRequired = true;
        }

        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> SetSignalAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        var stored = await _store.GetConfigTransportAsync(args[0], ct).ConfigureAwait(false) ?? new ConfigTransport(args[0], false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var transport = stored with { AllowSignal = IsOn(args[1]) };
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        FlagTransportRestart(args[0], stored, transport);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> SetHoldTrafficAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        var stored = await _store.GetConfigTransportAsync(args[0], ct).ConfigureAwait(false) ?? new ConfigTransport(args[0], false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var hold = IsOn(args[1]);
        var profileText = await _store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        var change = await ProfileTransportEdits.HoldAsync(
            _store, stored, hold, profileText, ct).ConfigureAwait(false);
        if (change is null)
        {
            return ProfileTransportEdits.Refused();
        }

        await _store.SetConfigTransportAsync(change, ct).ConfigureAwait(false);
        if (string.Equals(args[0], _boundTarget, StringComparison.Ordinal))
        {
            _hold.Set(hold);
            if (!hold)
            {
                await _handoff.EndAsync().ConfigureAwait(false);
            }

            _recovery.Held = _hold.Active;
        }

        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Raises the reconnect banner for a running configuration; access from the tunnel and the hold of the traffic
    // are left out, they apply on the spot.
    private void FlagTransportRestart(string name, ConfigTransport? stored, ConfigTransport transport, bool? ipv6Available = null)
    {
        if (!_tunnel.Running || !string.Equals(name, _boundTarget, StringComparison.Ordinal))
        {
            return;
        }

        if (!ConfigTransportChanges.RequiresRestart(stored, transport, inboundApplied: true, holdApplied: true, ipv6Available: ipv6Available))
        {
            return;
        }

        _restartRequired = true;
        _log.Info("agent", "the edited transport applies on the next connect");
    }

    // Raises the reconnect banner for a running configuration whose stored value the tunnel reads on connect.
    private void FlagEditRestart(string name, string? stored, string value, string note)
    {
        if (!_tunnel.Running || !string.Equals(name, _boundTarget, StringComparison.Ordinal))
        {
            return;
        }

        if (string.Equals((stored ?? string.Empty).Trim(), value.Trim(), StringComparison.Ordinal))
        {
            return;
        }

        _restartRequired = true;
        _log.Info("agent", note);
    }

    // Hands inbound access to the running tunnel; what a live session cannot take raises the reconnect banner.
    private async Task ApplyInboundAsync(string name, ConfigTransport? transport, CancellationToken ct)
    {
        if (!_tunnel.Running || !string.Equals(name, _boundTarget, StringComparison.Ordinal))
        {
            return;
        }

        var routing = await TunnelRouting.LoadAsync(_store, name, ct).ConfigureAwait(false);
        var text = await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        var source = await _offers.OfferAsync(name, text, ct).ConfigureAwait(false);
        var offer = OnOriginal ? source : null;
        var applied = ClientProfileSettings.Resolve(name, text, transport, null, source);
        if (!await _tunnel.ApplyInboundAsync(applied.Transport, routing, ct, offer).ConfigureAwait(false))
        {
            _restartRequired = true;
            _log.Info("agent", "access from the tunnel applies on the next connect");
        }
    }

    private async Task<IpcAck> SetConfigDnsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        var servers = args.Count > 1 ? args[1].Trim() : string.Empty;
        var stored = await _store.GetConfigDnsAsync(args[0], ct).ConfigureAwait(false);
        await VpnDns.SaveAsync(_store, args[0], servers, null, null, ct).ConfigureAwait(false);

        FlagEditRestart(args[0], stored?.Servers, servers, "the edited resolvers apply on the next connect");
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> SetConfigVpnDnsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2 || VpnDns.Read(args[1]) is not { } mode)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        // The servers of its own stay with the record under another choice, there to come back to.
        var servers = mode == VpnDnsMode.Own ? args.Count > 2 ? args[2].Trim() : string.Empty : null;
        if (VpnDns.Odd(servers) is { Count: > 0 } odd)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_VpnDnsBad", string.Join(", ", odd)));
        }

        if (VpnDns.LacksV4(servers))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_VpnDnsV4"));
        }

        var stored = await _store.GetConfigDnsAsync(args[0], ct).ConfigureAwait(false);
        await VpnDns.SaveAsync(_store, args[0], null, mode, servers, ct).ConfigureAwait(false);

        var said = VpnDns.Describe(mode, servers);
        var was = stored is null ? VpnDns.NameOf(VpnDnsMode.Default) : VpnDns.Describe(stored.VpnMode, stored.VpnServers);
        FlagEditRestart(args[0], was, said, "the name servers of the names through the tunnel apply on the next connect");
        await PushAsync(ct).ConfigureAwait(false);
        return new IpcAck(true, IpcMessage.Key("Agent_VpnDnsSaved", said));
    }

    private async Task<IpcAck> SetConfigExclusionsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        if (!await _store.ConfigExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return NotFound(args[0]);
        }

        var exclusions = args.Count > 1 ? args[1].Trim() : string.Empty;
        var stored = await _store.GetConfigExclusionsAsync(args[0], ct).ConfigureAwait(false);
        if (exclusions.Length == 0)
        {
            await _store.RemoveConfigExclusionsAsync(args[0], ct).ConfigureAwait(false);
        }
        else
        {
            await _store.SetConfigExclusionsAsync(new ConfigExclusions(args[0], exclusions), ct).ConfigureAwait(false);
        }

        FlagEditRestart(args[0], stored?.Exclusions, exclusions, "the edited exclusions apply on the next connect");
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> ImportBundleAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var ack = await _bundles.ImportAsync(args, ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return ack;
    }

    private async Task<IpcAck> GetGeoEntriesAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        var entries = await _geo.EntriesAsync(args[0], ct).ConfigureAwait(false);
        // A limit of 0 asks for the whole category; without one the answer stays a short page.
        var cap = args.Count > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
            ? (parsed <= 0 ? entries.Count : parsed)
            : 300;
        return new IpcAck(true, JsonSerializer.Serialize(new { total = entries.Count, entries = entries.Take(cap).ToArray() }));
    }

    private async Task<IpcAck> SaveRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        var id = long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        var name = args[1].Trim();
        if (name.Length == 0)
        {
            return Fail();
        }

        var first = id == 0 && (await _store.ListRoutingListSummariesAsync(ct).ConfigureAwait(false)).Count == 0;
        var rules = args.Skip(2).ToArray();
        var saved = await _geo.ApplyToRoutingListAsync(id, name, rules, ct).ConfigureAwait(false);

        // The first list applies at once.
        if (first)
        {
            await ConfigRouting.SelectCurrentListAsync(_store, saved, ct).ConfigureAwait(false);
        }

        await ApplyRoutingAsync(ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return new IpcAck(true, saved.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<IpcAck> GetRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        var list = await _store.GetRoutingListStampAsync(id, ct).ConfigureAwait(false);
        return list is null
            ? Fail()
            : new IpcAck(true, string.Join('\n', list.Rules.Select(GeoConfigurator.FormatWithRole)));
    }

    // Stores the order the routing-list catalogue is shown in.
    private async Task<IpcAck> ReorderRoutingListsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return Fail();
        }

        var stored = (await _store.ListRoutingListSummariesAsync(ct).ConfigureAwait(false))
            .Select(summary => summary.Id)
            .ToHashSet();
        var ids = RoutingListIds.Parse(args);
        if (ids is null || ids.Any(id => !stored.Contains(id)))
        {
            return Fail();
        }

        await _store.SetRoutingListOrderAsync(ids, ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> RemoveRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        var refusal = await ServerListsOnly.RemovalRefusalAsync(_store, id, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        await _store.RemoveRoutingListAsync(id, ct).ConfigureAwait(false);
        await _store.RemoveRoutingSettingsAsync(id, ct).ConfigureAwait(false);
        await ApplyRoutingAsync(ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Takes the newer version the server handed out for a list, by the commands that save a list and its settings.
    private async Task<IpcAck> UpdateRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1
            || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id)
            || await OfferedLists.WaitingAsync(_store, id, ct).ConfigureAwait(false) is not { } waiting)
        {
            return Fail();
        }

        var saved = await SaveRoutingListAsync(waiting.SaveArgs, ct).ConfigureAwait(false);
        if (!saved.Ok)
        {
            return saved;
        }

        await OfferedLists.SettleAsync(_store, id, ct).ConfigureAwait(false);

        return await SetRoutingSettingsAsync(waiting.SettingsArgs, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> GetRoutingSettingsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        var settings = await _store.GetRoutingSettingsAsync(id, ct).ConfigureAwait(false);
        return new IpcAck(true, JsonSerializer.Serialize(new
        {
            exclusions = settings?.Exclusions ?? string.Empty,
            allUdp = settings?.AllUdp ?? false,
            mode = settings?.Mode ?? "split",
            useGlobalProxy = settings?.UseGlobalProxy ?? false,
        }));
    }

    private async Task<IpcAck> SetRoutingSettingsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        var exclusions = args.Count > 1 ? args[1] : string.Empty;
        var allUdp = args.Count > 2 && IsOn(args[2]);
        var useGlobalProxy = args.Count > 4 && IsOn(args[4]);
        if (exclusions.Length == 0 && !allUdp && !useGlobalProxy)
        {
            await _store.RemoveRoutingSettingsAsync(id, ct).ConfigureAwait(false);
        }
        else
        {
            await _store.SetRoutingSettingsAsync(new RoutingSettings(id, exclusions, allUdp, useGlobalProxy ? "full" : "split", useGlobalProxy), ct).ConfigureAwait(false);
        }

        await ApplyRoutingAsync(ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> AddSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        var position = sources.Count == 0 ? 1 : sources.Max(source => source.Position) + 1;
        var name = GeoSourceNames.Free(sources, args[0], position);
        await _store.SaveGeoSourceAsync(new GeoSource(name, args[0], args[1], position), ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return await UpdateSourcesAsync(name, true, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> EditSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 3)
        {
            return Fail();
        }

        var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        var existing = sources.FirstOrDefault(s => string.Equals(s.Name, args[0], StringComparison.Ordinal));
        if (existing is null)
        {
            return new IpcAck(false, $"'{args[0]}' not found");
        }

        await _store.SaveGeoSourceAsync(existing with { Kind = args[1], Url = args[2], Pin = existing.Url == args[2] ? existing.Pin : string.Empty, ExpectedSha256 = existing.Url == args[2] ? existing.ExpectedSha256 : string.Empty }, ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return await UpdateSourcesAsync(existing.Name, true, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> RemoveSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        await _store.RemoveGeoSourceAsync(args[0], ct).ConfigureAwait(false);
        _sourceErrors.Remove(args[0]);
        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // Downloads one source, or every source when no name is given, re-materializes the routing lists and hands a base
    // that changed to the running tunnel. For a caller that does not hold the gate of the commands the gate is taken
    // only around what touches the state, so no command waits for the network.
    private async Task<IpcAck> UpdateSourcesAsync(string? name, bool held, CancellationToken ct, bool defaultsOnly = false)
    {
        var targets = await UnderGateAsync(held, () => MarkSourcesAsync(name, defaultsOnly, ct), ct).ConfigureAwait(false);
        if (targets.Count == 0)
        {
            return new IpcAck(false, name is null ? "no geo sources configured" : $"'{name}' not found");
        }

        var failures = new List<string>();
        var changed = false;
        foreach (var source in targets)
        {
            var fetched = await FetchSourceAsync(source, ct).ConfigureAwait(false);
            var stored = await UnderGateAsync(held, () => StoreSourceAsync(fetched, ct), CancellationToken.None).ConfigureAwait(false);
            await PushAsync(CancellationToken.None).ConfigureAwait(false);
            changed |= stored.Changed;
            if (stored.Failure is not null)
            {
                failures.Add(stored.Failure);
            }
        }

        return await UnderGateAsync(held, () => SettleSourcesAsync(targets.Count, changed, failures, ct), CancellationToken.None).ConfigureAwait(false);
    }

    // The same for a caller that does not hold the gate of the commands, one such download at a time.
    private async Task<IpcAck> RefreshSourcesAsync(string? name, CancellationToken ct)
    {
        await _sourcesGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await UpdateSourcesAsync(name, false, ct).ConfigureAwait(false);
        }
        finally
        {
            _sourcesGate.Release();
        }
    }

    // Runs the work under the gate of the commands: at once for a caller that holds it.
    private Task<T> UnderGateAsync<T>(bool held, Func<Task<T>> work, CancellationToken ct) => held ? work() : GatedAsync(work, ct);

    // The sources an update names, marked as being updated.
    private async Task<List<GeoSource>> MarkSourcesAsync(string? name, bool defaultsOnly, CancellationToken ct)
    {
        var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        var targets = sources.Where(source => (!defaultsOnly || source.DefaultKey.Length != 0)
            && (name is null || string.Equals(source.Name, name, StringComparison.Ordinal))).ToList();
        if (targets.Count == 0)
        {
            return targets;
        }

        foreach (var source in targets)
        {
            _updatingSources.Add(source.Name);
        }

        await PushAsync(ct).ConfigureAwait(false);
        return targets;
    }

    // Downloads one source; nothing is written.
    private async Task<SourceFetch> FetchSourceAsync(GeoSource source, CancellationToken ct)
    {
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var reporter = new SourceProgress(this, source.Name);
        var reporting = reporter.RunAsync(stop.Token);
        try
        {
            var fetched = await _geoUpdater.FetchAsync(source, reporter, ct).ConfigureAwait(false);
            return new SourceFetch(source, fetched, null);
        }
        catch (Exception ex)
        {
            _log.Error("geo", $"{source.Name} download failed", ex);
            return new SourceFetch(source, null, ex.Message);
        }
        finally
        {
            stop.Cancel();
            await reporting.ConfigureAwait(false);
        }
    }

    // Stores one download and takes the mark off its source; tells whether the base changed and what went wrong.
    private async Task<(bool Changed, string? Failure)> StoreSourceAsync(SourceFetch one, CancellationToken ct)
    {
        var name = one.Source.Name;
        try
        {
            // A source removed or pointed elsewhere while its file was coming keeps nothing of that file.
            var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
            if (!sources.Any(source => string.Equals(source.Name, name, StringComparison.Ordinal)
                && string.Equals(source.Url, one.Source.Url, StringComparison.Ordinal)
                && string.Equals(source.Kind, one.Source.Kind, StringComparison.Ordinal)
                 && source.Pin == one.Source.Pin && source.ExpectedSha256 == one.Source.ExpectedSha256))
            {
                return (false, null);
            }

            if (one.Fetched is null)
            {
                _sourceErrors[name] = one.Error;
                return (false, $"{name}: {one.Error}");
            }

            var meta = await _geoUpdater.StoreAsync(one.Fetched, ct).ConfigureAwait(false);
            _sourceErrors[name] = null;
            _log.Info("geo", $"{name}: {meta.CategoryCount} categories");
            return (!string.Equals(one.Fetched.Existing?.Sha256, meta.Sha256, StringComparison.Ordinal), null);
        }
        catch (Exception ex)
        {
            _sourceErrors[name] = ex.Message;
            _log.Error("geo", $"{name} was not stored", ex);
            return (false, $"{name}: {ex.Message}");
        }
        finally
        {
            _updatingSources.Remove(name);
            _sourceProgress.TryRemove(name, out _);
        }
    }

    // Re-materializes the routing lists after an update and hands a base that changed to the running tunnel.
    private async Task<IpcAck> SettleSourcesAsync(int count, bool changed, IReadOnlyList<string> failures, CancellationToken ct)
    {
        await _geo.RematerializeAllRoutingListsAsync(ct).ConfigureAwait(false);

        // A base that changed reaches the running tunnel at once and without a reconnect: a list that sends a
        // category through the tunnel would otherwise let the addresses and names the category gained go past it.
        if (changed)
        {
            await ApplyRoutingAsync(ct).ConfigureAwait(false);
        }

        await PushAsync(ct).ConfigureAwait(false);
        return failures.Count == 0
            ? new IpcAck(true, $"{count} source(s) updated")
            : new IpcAck(false, string.Join('\n', failures));
    }

    // What the download of one source ended with: the file that came, or why none did.
    private sealed record SourceFetch(GeoSource Source, GeoFetch? Fetched, string? Error);

    private async Task<IpcAck> SetSettingAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        switch (args[0])
        {
            case LogLevelKey:
                _logLevel = KnownLogLevel(args[1]);
                _log.SetCaptureLevel(_logLevel);
                await _store.SetSettingAsync(LogLevelKey, _logLevel, ct).ConfigureAwait(false);
                break;
            case RouteLogKey:
                _routeLog = IsOn(args[1]);
                _log.SetRouteLog(_routeLog);
                await _store.SetSettingAsync(RouteLogKey, _routeLog ? "on" : "off", ct).ConfigureAwait(false);
                break;
            case SurviveRebootKey:
                _surviveReboot = IsOn(args[1]);
                await _store.SetSettingAsync(SurviveRebootKey, _surviveReboot ? "on" : "off", ct).ConfigureAwait(false);
                await BootUnit.SyncAsync(_surviveReboot, _log, ct).ConfigureAwait(false);
                break;
            case PeriodicReconnectKey:
                _periodicReconnect = IsOn(args[1]);
                await _store.SetSettingAsync(PeriodicReconnectKey, _periodicReconnect ? "on" : "off", ct).ConfigureAwait(false);
                break;
            case ReconnectIntervalKey:
                _reconnectIntervalSeconds = ReconnectInterval(args[1]);
                await _store.SetSettingAsync(ReconnectIntervalKey, _reconnectIntervalSeconds.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                break;
            case RouteTtlKey:
                if (!SettingKeys.TryParseRouteTtl(args[1], out var ttlSeconds))
                {
                    return Fail();
                }

                _routeTtlSeconds = ttlSeconds;
                _tunnel.SetRouteTtl(ttlSeconds);
                await _store.SetSettingAsync(RouteTtlKey, _routeTtlSeconds.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                break;
            case SettingKeys.DnsTransport:
                if (!DnsTransports.IsKnown(args[1]))
                {
                    return Fail();
                }

                _dnsTransport = DnsTransports.Of(args[1]);
                await _store.SetSettingAsync(SettingKeys.DnsTransport, _dnsTransport, ct).ConfigureAwait(false);
                break;
            case GeoAutoCheckKey:
                _geoAutoCheck = IsOn(args[1]);
                await _store.SetSettingAsync(GeoAutoCheckKey, _geoAutoCheck ? "on" : "off", ct).ConfigureAwait(false);
                break;
            case GeoIntervalKey:
                _geoCheckIntervalHours = GeoInterval(args[1]);
                await _store.SetSettingAsync(GeoIntervalKey, _geoCheckIntervalHours.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                break;
            case SubscriptionAutoRefreshKey:
                _subscriptionAutoRefresh = IsOn(args[1]);
                await _store.SetSettingAsync(SubscriptionAutoRefreshKey, _subscriptionAutoRefresh ? "on" : "off", ct).ConfigureAwait(false);
                _subscriptionWake.Wake();
                _linkedChanges.SignalChange();
                break;
            case SubscriptionIntervalKey:
                _subscriptionIntervalHours = SubscriptionInterval(args[1]);
                await _store.SetSettingAsync(SubscriptionIntervalKey, _subscriptionIntervalHours.ToString(CultureInfo.InvariantCulture), ct).ConfigureAwait(false);
                _subscriptionWake.Wake();
                break;
            case SettingKeys.ProxyEnabled:
            case SettingKeys.ProxyAnonymous:
            case SettingKeys.ProxySocksPort:
            case SettingKeys.ProxyHttpPort:
            case SettingKeys.ProxyCredentials:
                if (!TryProxySetting(args[0], args[1], out var proxy))
                {
                    return Fail();
                }

                _proxyOptions = proxy;
                _proxy.Apply(proxy);
                await _store.SetSettingAsync(args[0], ProxyValue(args[0], args[1]), ct).ConfigureAwait(false);
                if (args[0] == SettingKeys.ProxyEnabled)
                {
                    await ApplyHotspotAsync(ct).ConfigureAwait(false);
                }

                if (_proxy.Error.Length > 0)
                {
                    await PushAsync(ct).ConfigureAwait(false);
                    return new IpcAck(false, $"the local proxy did not start: {_proxy.Error}");
                }

                break;
            case SettingKeys.ShareMode:
                if (!ShareModes.IsKnown(args[1]))
                {
                    return Fail();
                }

                _shareMode = ShareModes.Of(args[1]);
                await _store.SetSettingAsync(SettingKeys.ShareMode, _shareMode, ct).ConfigureAwait(false);
                await ApplyHotspotAsync(ct).ConfigureAwait(false);
                break;
            case SettingKeys.ShareEthernet:
                _shareEthernet = IsOn(args[1]);
                await _store.SetSettingAsync(SettingKeys.ShareEthernet, _shareEthernet ? "on" : "off", ct).ConfigureAwait(false);
                break;
            case SettingKeys.HotspotSsid:
                if (args[1].Length > 0 && !SettingKeys.IsValidHotspotSsid(args[1]))
                {
                    return Fail();
                }

                await _store.SetSettingAsync(SettingKeys.HotspotSsid, args[1], ct).ConfigureAwait(false);
                await ApplyHotspotAsync(ct).ConfigureAwait(false);
                break;
            case SettingKeys.HotspotPassword:
                if (args[1].Length > 0 && !SettingKeys.IsValidHotspotPassword(args[1]))
                {
                    return Fail();
                }

                await _store.SetSettingAsync(SettingKeys.HotspotPassword, args[1], ct).ConfigureAwait(false);
                await ApplyHotspotAsync(ct).ConfigureAwait(false);
                break;
            case SettingKeys.HotspotBand:
                if (!HotspotBands.IsKnown(args[1]))
                {
                    return Fail();
                }

                await _store.SetSettingAsync(SettingKeys.HotspotBand, HotspotBands.Of(args[1]), ct).ConfigureAwait(false);
                await ApplyHotspotAsync(ct).ConfigureAwait(false);
                break;
            case SettingKeys.HotspotHidden:
                await _store.SetSettingAsync(SettingKeys.HotspotHidden, IsOn(args[1]) ? "on" : "off", ct).ConfigureAwait(false);
                await ApplyHotspotAsync(ct).ConfigureAwait(false);
                break;
            case SettingKeys.UpdateChannel:
            case SettingKeys.UpdateSource:
            case SettingKeys.TestUpdateUrl:
            case "allow-prerelease":
                var taken = args[0] switch
                {
                    SettingKeys.UpdateSource => await _updater.SetSourceAsync(args[1], ct).ConfigureAwait(false),
                    SettingKeys.TestUpdateUrl => await _updater.SetTestUrlAsync(args[1], ct).ConfigureAwait(false),
                    SettingKeys.UpdateChannel => await _updater.SetChannelAsync(args[1], ct).ConfigureAwait(false),
                    _ => await _updater.SetChannelAsync(UpdateChannels.Of(IsOn(args[1])), ct).ConfigureAwait(false),
                };
                if (!taken)
                {
                    return Fail();
                }

                // Another source or channel is read at once, so the window shows what it offers.
                _updater.Recheck();
                break;
            case SettingKeys.MultiServer:
                var message = IpcMessage.Key("Agent_MultiServerUnsupported");
                return new IpcAck(false, message);
            case XrayOrigin.InstallationKey:
            case PersonalSubscriptionState.InstallationKey:
                return Fail();
            default:
                await _store.SetSettingAsync(args[0], args[1], ct).ConfigureAwait(false);
                break;
        }

        await PushAsync(ct).ConfigureAwait(false);
        return Ok();
    }

    // The servers of the configs that hand out the releases.
    private async Task<IReadOnlyList<UpdateServer>> UpdateServersAsync(CancellationToken ct)
    {
        var offers = new List<(string Config, ServerOffer Offer, string? Text)>();
        foreach (var name in await _store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            var text = await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
            offers.Add((name, await _offers.OfferAsync(name, text, ct).ConfigureAwait(false), text));
        }

        return UpdateSources.Servers(offers);
    }

    // The access point as the stored settings leave it.
    private async Task ApplyHotspotAsync(CancellationToken ct)
    {
        var settings = await _store.GetSettingsAsync(ct).ConfigureAwait(false);
        _hotspotOptions = HotspotOptions.Read(settings);
        if (_hotspotOptions.Wanted)
        {
            await _hotspot.ProbeAsync(ct).ConfigureAwait(false);
        }

        await _hotspot.ApplyAsync(_hotspotOptions, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> ReadLogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !IsKnownLogTable(args[0]))
        {
            return Fail();
        }

        var limit = args.Count > 1 && int.TryParse(args[1], out var parsedLimit) ? Math.Clamp(parsedLimit, 1, 2000) : 400;
        var beforeId = args.Count > 2 && long.TryParse(args[2], out var parsedBefore) && parsedBefore > 0 ? parsedBefore : (long?)null;
        var minLevelId = SqliteLogStore.IsLeveled(args[0]) && args.Count > 3 ? AgentLog.MinId(args[3]) : null;
        var search = args.Count > 4 && args[4].Length > 0 ? args[4] : null;

        var tail = args.Count > 6 && long.TryParse(args[5], out var oldest) && oldest > 0
            && long.TryParse(args[6], out var newest) && newest >= oldest
            ? new LogTail(oldest, newest)
            : default(LogTail?);
        var table = args[0];
        var page = await _log.Store.QueryAsync(table, beforeId, limit, minLevelId, search, ct, tail).ConfigureAwait(false);
        var matchCount = search is null ? 0 : await _log.CountAsync(table, minLevelId, search, ct).ConfigureAwait(false);
        var window = new LogWindow
        {
            Lines = page.Rows.Select(AgentLog.Render).ToArray(),
            Ids = page.Rows.Select(row => row.Id).ToArray(),
            FirstId = page.Rows.Count == 0 ? 0 : page.Rows[^1].Id,
            HasOlder = page.HasOlder,
            IsDelta = page.IsDelta,
            MatchCount = matchCount,
        };
        var json = JsonSerializer.Serialize(window, IpcJson.Options);
        return new IpcAck(true, json);
    }

    private async Task<IpcAck> ClearLogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !IsKnownLogTable(args[0]))
        {
            return Fail();
        }

        await _log.ClearAsync(args[0], ct).ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> ExportLogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !IsKnownLogTable(args[0]))
        {
            return Fail();
        }

        return new IpcAck(true, await _log.RenderAllAsync(args[0], ct).ConfigureAwait(false));
    }

    private async Task<IpcAck> GetRuntimeConfigAsync(CancellationToken ct)
    {
        var configName = _selectedTarget;
        var report = new StringBuilder();
        report.Append("library      : ").Append(AgentPaths.Root).Append('\n');
        report.Append("config       : ").Append(configName ?? "(none)").Append('\n');
        report.Append("status       : ").Append(_boundStatus).Append('\n');
        report.Append("active       : ").Append(_tunnel.Running ? "yes" : "no").Append('\n');
        if (configName is not null && await _store.GetConfigTextAsync(configName, ct).ConfigureAwait(false) is { } text)
        {
            var endpoint = ProfileImport.Address(text);
            var shownEndpoint = endpoint.Length == 0 ? "(none)" : endpoint;
            report.Append("endpoint     : ").Append(shownEndpoint).Append('\n');
            if (XrayClientProfile.IsConfig(text))
            {
                var transport = await ClientProfileSettings.TransportAsync(_store, configName, ct).ConfigureAwait(false);
                var settings = XrayTunSettings.Resolve(transport);
                var ipv6 = settings.Ipv6 ? "on" : "off";
                report.Append("carrier      : Xray TUN\n");
                report.Append("mtu          : ").Append(settings.Mtu).Append('\n');
                report.Append("ipv6         : ").Append(ipv6).Append('\n');
            }
            else
            {
                var addresses = WgConfigEditor.GetAddresses(text);
                var allowed = WgConfigEditor.GetAllowedIps(text);
                var mtu = WgConfigEditor.GetMtu(text);
                var addressesText = string.Join(", ", addresses);
                var allowedText = string.Join(", ", allowed);
                report.Append("addresses    : ").Append(addressesText).Append('\n');
                report.Append("allowed ips  : ").Append(allowedText).Append('\n');
                report.Append("mtu          : ").Append(mtu).Append('\n');
            }
        }

        var selectedList = await ConfigRouting.AllowedAsync(_store, configName ?? string.Empty, ct).ConfigureAwait(false)
            && await ConfigRouting.CurrentListAsync(_store, ct).ConfigureAwait(false) is { } selectedId
                ? await _store.GetRoutingListAsync(selectedId, ct).ConfigureAwait(false)
                : null;
        report.Append("routing list : ").Append(selectedList?.Name ?? "(off)").Append('\n');
        if (selectedList is not null)
        {
            report.Append("  geoip routes   : ").Append(selectedList.Routes.Count).Append('\n');
            report.Append("  geosite domains: ").Append(selectedList.Domains.Count).Append('\n');
            var listSettings = await _store.GetRoutingSettingsAsync(selectedList.Id, ct).ConfigureAwait(false);
            report.Append("  all udp        : ").Append(listSettings is { AllUdp: true, UseGlobalProxy: false } ? "on" : "off").Append('\n');
        }

        report.Append("mode         : ").Append(_tunnel.Mode).Append('\n');
        if (_tunnel.Running)
        {
            report.Append("advertised   : ").Append(string.Join(", ", _tunnel.Advertised)).Append('\n');
            report.Append("live routes  : ").Append(_tunnel.Tunneled.Count).Append(" tunneled, ").Append(_tunnel.Bypassed.Count).Append(" bypassed").Append('\n');
            report.Append("route ttl    : ").Append(_routeTtlSeconds).Append(" s idle").Append('\n');
        }

        if (_connectFailDetail.Length > 0)
        {
            report.Append("last failure : ").Append(_connectFailDetail).Append('\n');
        }

        report.Append("log level    : ").Append(_logLevel).Append('\n');
        report.Append("route log    : ").Append(_routeLog ? "on" : "off").Append('\n');
        return new IpcAck(true, report.ToString());
    }

    // The destinations the running tunnel holds, one per line, for the support archive.
    private string CacheText()
    {
        var text = new StringBuilder();
        foreach (var host in _tunnel.Tunneled)
        {
            text.Append("tunnel  ").Append(host).Append('\n');
        }

        foreach (var host in _tunnel.Bypassed)
        {
            text.Append("direct  ").Append(host).Append('\n');
        }

        return text.Length == 0 ? "the tunnel holds nothing right now" : text.ToString();
    }

    // What the tunnel carries right now. Nothing here relays connections, so a destination is a live route with
    // its verdict, and there are no bytes on it to count.
    // Every destination the agent can put a name to: what it resolved for this config before, which outlives a
    // disconnect, and what the tunnel carries right now.
    private async Task<IpcAck> KnownHostsAsync(CancellationToken ct)
    {
        var hosts = new List<string>(await _log.Store.ListProbeTargetsAsync(KnownHostList.HistoryRows, ct).ConfigureAwait(false));
        if (_selectedTarget is { Length: > 0 } config)
        {
            foreach (var resolution in await _store.ListDomainResolutionsAsync(config, ct).ConfigureAwait(false))
            {
                hosts.Add(resolution.Domain);
            }
        }

        foreach (var host in _tunnel.Tunneled)
        {
            hosts.Add(host);
        }

        foreach (var host in _tunnel.Bypassed)
        {
            hosts.Add(host);
        }

        return new IpcAck(true, KnownHostList.Payload(hosts));
    }

    // What the tunnel decides for right now: one row per address, with the name it was resolved by, the path it
    // takes and what settled it. While routing is off the AllowedIPs of the configuration answer instead.
    private IpcAck GetSessions()
    {
        return new IpcAck(true, Sessions().ToPayload());
    }

    // The same as a report, which the diagnostics archive counts the named addresses in.
    private SessionReport Sessions()
    {
        var mode = _tunnel.RoutingMode.Length > 0 ? _tunnel.RoutingMode : SessionReport.ModeOff;
        var rows = new List<LiveSession>();
        var undecided = 0;
        if (mode == SessionReport.ModeOff)
        {
            foreach (var range in _tunnel.Advertised)
            {
                rows.Add(new LiveSession(range, "proxy", Path: LiveSession.PathTunnel,
                    Reason: LiveSession.ReasonConfig));
            }
        }
        else
        {
            var split = _tunnel.Cache?.Split ?? true;
            foreach (var held in _tunnel.Cache?.Snapshot() ?? [])
            {
                var verdict = held.Verdict == RouteVerdict.None
                    ? LiveSession.Undecided
                    : held.Verdict.ToString().ToLowerInvariant();
                if (verdict == LiveSession.Undecided)
                {
                    undecided++;
                }

                var address = held.Address.ToString();
                rows.Add(new LiveSession(address, verdict, IdleSeconds: held.IdleSeconds,
                    Name: _tunnel.NameOf(address), Path: PathOf(held, split), Reason: ReasonOf(held),
                    LeftSeconds: Math.Max(held.TtlSeconds - held.IdleSeconds, 0)));
            }
        }

        foreach (var range in _tunnel.Cache?.PinnedRoutes ?? [])
        {
            rows.Add(new LiveSession(range, "proxy", Path: LiveSession.PathTunnel,
                Reason: LiveSession.ReasonService));
        }

        foreach (var refused in _tunnel.RefusedNames())
        {
            rows.Add(new LiveSession(refused.Name, "block", Path: LiveSession.PathBlock,
                Reason: LiveSession.ReasonName, IdleSeconds: refused.IdleSeconds));
        }

        var tunnel = rows.Count(row => row.Route == LiveSession.PathTunnel);
        var direct = rows.Count(row => row.Route == LiveSession.PathDirect);
        var block = rows.Count(row => row.Route == LiveSession.PathBlock);
        return new SessionReport(
            DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(),
            [.. rows.OrderBy(row => row.IdleSeconds < 0 ? int.MaxValue : row.IdleSeconds).Take(SessionReport.MaxRows)],
            rows.Count,
            undecided,
            0,
            tunnel,
            direct,
            block,
            mode,
            _tunnel.ListName);
    }

    // Where the address goes; an entry the verdict installed nothing for follows the default of the mode.
    private static string PathOf(RoutingCache.Held held, bool split)
    {
        return held.Plan switch
        {
            RoutePlan.Tunnel or RoutePlan.External => LiveSession.PathTunnel,
            RoutePlan.Permit or RoutePlan.Bypass => LiveSession.PathDirect,
            RoutePlan.Drop => LiveSession.PathBlock,
            _ => split ? LiveSession.PathDirect : LiveSession.PathTunnel,
        };
    }

    // What settled the destination, in the order the cache settles it.
    private static string ReasonOf(RoutingCache.Held held)
    {
        if (held.Adopted)
        {
            return LiveSession.ReasonResolved;
        }

        if (held.ByName)
        {
            return LiveSession.ReasonName;
        }

        if (held.Verdict != RouteVerdict.None)
        {
            return LiveSession.ReasonRange;
        }

        return held.ByApp ? LiveSession.ReasonApp : LiveSession.ReasonNone;
    }

    // Asks every source whether its remote file changed, without downloading it.
    private async Task<IpcAck> CheckSourcesAsync(CancellationToken ct)
    {
        var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        if (sources.Count == 0)
        {
            return new IpcAck(true, IpcMessage.Key("Agent_NoSourcesToCheck"));
        }

        var available = 0;
        foreach (var source in sources)
        {
            if (await CheckOneSourceAsync(source, ct).ConfigureAwait(false) == GeoUpdateChecker.Status.Available)
            {
                available++;
            }
        }

        await PushAsync(ct).ConfigureAwait(false);
        return new IpcAck(true, available == 0
            ? IpcMessage.Key("Agent_CheckedNoUpdates", sources.Count)
            : IpcMessage.Key("Agent_CheckedUpdatesAvailable", sources.Count, available));
    }

    private async Task<IpcAck> CheckSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || args[0].Length == 0)
        {
            return Fail();
        }

        var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        var source = sources.FirstOrDefault(entry => string.Equals(entry.Name, args[0], StringComparison.Ordinal));
        if (source is null)
        {
            return NotFound(args[0]);
        }

        var status = await CheckOneSourceAsync(source, ct).ConfigureAwait(false);
        await PushAsync(ct).ConfigureAwait(false);
        return new IpcAck(true, status switch
        {
            GeoUpdateChecker.Status.Available => IpcMessage.Key("Agent_SourceUpdateAvailable", source.Name),
            GeoUpdateChecker.Status.UpToDate => IpcMessage.Key("Agent_SourceUpToDate", source.Name),
            _ => IpcMessage.Key("Agent_SourceCheckFailed", source.Name),
        });
    }

    // Checks one source under its own ceiling; an unreachable host must not hold the command gate.
    private async Task<GeoUpdateChecker.Status> CheckOneSourceAsync(GeoSource source, CancellationToken ct)
    {
        try
        {
            using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
            budget.CancelAfter(TimeSpan.FromSeconds(10));
            var status = await _geoChecker.CheckAsync(source, budget.Token).ConfigureAwait(false);
            if (status != GeoUpdateChecker.Status.Unknown)
            {
                await _store.SetGeoUpdateAvailableAsync(source.Name, status == GeoUpdateChecker.Status.Available, ct).ConfigureAwait(false);
            }

            return status;
        }
        catch (OperationCanceledException)
        {
            return GeoUpdateChecker.Status.Unknown;
        }
        catch (Exception ex)
        {
            _log.Failure("geo", $"'{source.Name}' could not be checked for a newer file; the copy at hand stays in use", NetworkFailure.Address(source.Url), ex);
            return GeoUpdateChecker.Status.Unknown;
        }
    }

    // Running programs for the per-application picker; rows are tab-separated: kind, label, value, detail.
    private static IpcAck ListProcesses()
    {
        var lines = ProcessCatalog.List().Select(e => string.Join('\t', e.Kind, e.Label, e.Value, e.Detail));
        return new IpcAck(true, string.Join('\n', lines));
    }

    // Counts the routes a rule set would put into the tunnel; a Linux host carries any number of them.
    private async Task<IpcAck> CountRoutesAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        var full = string.Equals(args[0], "full", StringComparison.OrdinalIgnoreCase);
        var draft = await _geo.MaterializeDraftAsync([.. args.Skip(1)], ct).ConfigureAwait(false);
        // A name carries no address until connect, where it resolves and cuts or adds about two routes.
        var names = draft.Domains.Count + draft.DirectDomains.Count + draft.BlockDomains.Count;
        var routes = SystemRoutes.Tunneled(full, draft.Routes, draft.DirectRoutes, draft.BlockRoutes).Count + (names * 2);
        return new IpcAck(true, $"{{\"routes\":{routes.ToString(CultureInfo.InvariantCulture)},\"limit\":0}}");
    }

    // The ladder from the local gateway out to a download through the tunnel.
    private async Task<IpcAck> CheckChannelAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var config = _selectedTarget;
        if (string.IsNullOrEmpty(config))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NoConfigSelected"));
        }

        var text = await _store.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? string.Empty;
        var transport = await _store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
        var carrier = await ServerProbe.EndpointAsync(_store, config, text, transport, ct).ConfigureAwait(false);
        var speed = await _offers.SpeedAsync(config, text, ct).ConfigureAwait(false);
        var peer = _tunnel.Running ? await _tunnel.PeerCountersAsync(ct).ConfigureAwait(false) : null;
        var options = new ChannelProbeOptions(
            config,
            _tunnel.Running,
            LocalGateway.Find(),
            await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
            LinkLossProbe.PeerTargets(WgConfigEditor.GetAddresses(text)),
            LinkLossProbe.BeyondTargets(WgConfigEditor.GetDns(text)),
            _tunnel.RoutingMode != SessionReport.ModeSplit,
            true,
            _tunnel.Running ? HandshakeSeconds(peer) : -1,
            _tunnel.Running ? _link.HandshakesPerMinute : -1,
            peer?.RxBytes ?? -1,
            peer?.TxBytes ?? -1,
            SourceHost: args.Count > 0 ? args[0] : null,
            ConfiguredMtu: WgConfigEditor.GetMtu(text),
            CarrierPort: carrier.Port,
            TunnelSpeedUrl: ServerOffers.Download(speed, true),
            DirectSpeedUrl: ServerOffers.Download(speed, false),
            Churning: _tunnel.Running && _link.Churning,
            RekeySeconds: _tunnel.Running ? _link.RekeySeconds : -1,
            ChurnPerMinute: _meter.ChurnPerMinute,
            Counters: _tunnel.Running ? _tunnel.TunnelCountersAsync : null,
            Carried: _tunnel.Running ? _tunnel.CarriesAsync : null);

        var report = await ChannelProbe.RunAsync(options, ct).ConfigureAwait(false);
        Record(report.Render(), report.Culprit.Length > 0, report.Advice);
        return new IpcAck(true, report.ToPayload());
    }

    // Seconds since the peer last answered, as the engine says at this moment; the step the screen is fed stands
    // in where the engine does not answer.
    private int HandshakeSeconds(PeerCounters? peer)
    {
        return peer is { HandshakeUnix: > 0 } answered
            ? (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - answered.HandshakeUnix)
            : _handshakeAge;
    }

    // Every saved server measured by the legs that cost only echoes.
    private async Task<IpcAck> CheckServersAsync(CancellationToken ct)
    {
        var servers = new List<SweepServer>();
        foreach (var name in await _store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            var text = await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false) ?? string.Empty;
            var transport = await _store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            var carrier = await ServerProbe.EndpointAsync(_store, name, text, transport, ct).ConfigureAwait(false);
            servers.Add(new SweepServer(
                name,
                await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
                carrier.Port,
                _tunnel.Running && string.Equals(name, _selectedTarget, StringComparison.Ordinal)));
        }

        var full = _tunnel.Running && _tunnel.RoutingMode != SessionReport.ModeSplit;
        var report = await ServerSweep
            .RunAsync(servers, new SweepOptions(LocalGateway.Find(), _tunnel.Running, full), ct)
            .ConfigureAwait(false);

        Record(report.Render(), report.VerdictKey != CheckVerdicts.SweepBest);
        return new IpcAck(true, report.ToPayload());
    }

    // Серверы для карточек каталога: тот же залп, что у свипа, но мимо туннеля и без записи в журнал проверок.
    private async Task<IpcAck> ProbeServersAsync(CancellationToken ct)
    {
        var servers = new List<SweepServer>();
        foreach (var name in await _store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            var text = await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false) ?? string.Empty;
            var transport = await _store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
            var carrier = await ServerProbe.EndpointAsync(_store, name, text, transport, ct).ConfigureAwait(false);
            servers.Add(new SweepServer(
                name,
                await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
                carrier.Port,
                _tunnel.Running && string.Equals(name, _selectedTarget, StringComparison.Ordinal)));
        }

        var carriesDefault = _tunnel.Running && _tunnel.RoutingMode != SessionReport.ModeSplit;
        var bypass = PhysicalPath.Bypass(await _tunnel.PhysicalDeviceAsync(ct).ConfigureAwait(false));
        var payload = await CardProbe.RunAsync(servers, carriesDefault, bypass, ct).ConfigureAwait(false);
        return new IpcAck(true, payload);
    }

    // Why one destination goes where it goes, under the rules in force.
    private async Task<IpcAck> CheckTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "check-target requires a domain, an address, an app token or a geo rule");
        }

        var list = await ConfigRouting.AllowedAsync(_store, _selectedTarget ?? string.Empty, ct).ConfigureAwait(false)
            && await ConfigRouting.CurrentListAsync(_store, ct).ConfigureAwait(false) is { } listId
            && await _store.GetRoutingListAsync(listId, ct).ConfigureAwait(false) is { } stored
                ? await AppFinds.ExpandListAsync(_store, stored, ct).ConfigureAwait(false)
                : null;
        var split = _tunnel.RoutingMode is not (SessionReport.ModeFull or SessionReport.ModeOff);
        // A probe nothing answers is counted on the tunnel, as the ladder counts its peer.
        var probes = new TargetProbes(
            Held,
            Trace: _tunnel.Running ? (address, token) => ChannelProbe.TraceAsync(address, _tunnel.TunnelCountersAsync, token) : null);
        var report = await new TargetInspector(list, split, directApps: !split)
            .InspectAsync(await AppFinds.TargetAsync(_store, args[0], ct).ConfigureAwait(false), _selectedTarget ?? string.Empty, probes, ct)
            .ConfigureAwait(false);

        Record(report.Render(), report.VerdictKey != TargetVerdicts.Proxy);
        return new IpcAck(true, report.ToPayload());
    }

    // Measures one destination over the path asked for; the routing cache holds it in the tunnel for the run only.
    private async Task<IpcAck> ProbeTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "probe-target requires a domain or an address");
        }

        var target = args[0];
        var path = args.Count > 1 && args[1].Length > 0 ? args[1] : ProbePaths.Auto;
        if (!_tunnel.Running && path != ProbePaths.Bypass)
        {
            var refused = TargetProbe.Refused(target, path, ProbeVerdicts.NotConnected);
            RecordProbe(refused);
            return new IpcAck(true, refused.ToPayload());
        }

        var (upload, own) = await UploadAsync(path, args.Count > 2 ? args[2] : string.Empty, ct).ConfigureAwait(false);
        var cache = _tunnel.Cache;
        var address = await ProbeAddressAsync(target, ct).ConfigureAwait(false);

        // Past the tunnel only the probe's own sockets leave by the physical device: a route would take everything
        // the machine sends to the address with them, and what the rules send through the tunnel would go past it
        // for the whole run. The route is left for a system that refuses the binding.
        var bypass = path == ProbePaths.Bypass && cache is not null
            ? PhysicalPath.Bypass(await _tunnel.PhysicalDeviceAsync(ct).ConfigureAwait(false))
            : null;
        var held = bypass is null ? HoldProbe(cache, address, path) : null;
        try
        {
            var options = new TargetProbeOptions(target, path, TakenPath(cache, address, path), upload, bypass, own);
            var report = await TargetProbe.RunAsync(options, ct).ConfigureAwait(false);
            RecordProbe(report);
            return new IpcAck(true, report.ToPayload());
        }
        finally
        {
            ReleaseProbe(cache, held);
        }
    }

    // Holds the address on the path asked for; auto holds nothing.
    private static RoutingCache.Forced? HoldProbe(RoutingCache? cache, System.Net.IPAddress? address, string path)
    {
        if (cache is null || address is null || path == ProbePaths.Auto)
        {
            return null;
        }

        return cache.Force(address, path == ProbePaths.Tunnel ? RouteVerdict.Proxy : RouteVerdict.Direct);
    }

    // Puts a held address back where it stood before the run: asking the cache what the rules make of it would
    // only hand back the verdict the hold forced.
    private static void ReleaseProbe(RoutingCache? cache, RoutingCache.Forced? held)
    {
        if (held is not null)
        {
            cache?.Unforce(held);
        }
    }

    // Where the run went: the path forced, or - for auto - what the rules in force make of the address.
    private static string TakenPath(RoutingCache? cache, System.Net.IPAddress? address, string path)
    {
        if (path != ProbePaths.Auto)
        {
            return path;
        }

        if (cache is null || address is null)
        {
            return ProbePaths.Bypass;
        }

        return cache.Classify(address) switch
        {
            RouteVerdict.Proxy => "tunnel by rule",
            RouteVerdict.Direct => "bypass by rule",
            RouteVerdict.Block => "blocked by rule",
            _ => cache.Split ? "bypass by default" : "tunnel by default",
        };
    }

    // The address a target stands for, as the tunnel resolves it.
    private static async Task<System.Net.IPAddress?> ProbeAddressAsync(string target, CancellationToken ct)
    {
        var found = await ResolveAsync(target, ct).ConfigureAwait(false);
        return System.Net.IPAddress.TryParse(found, out var address) ? address : null;
    }

    // Stores a probe in its own journal and puts its closing line in the agent log.
    private void RecordProbe(ProbeReport report)
    {
        var rendered = report.Render().TrimEnd();
        _log.Store.AppendProbe(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rendered);
        var rows = rendered.Split('\n');
        _log.Info("probe", rows[0].Trim());
        _log.Info("probe", rows[^1].Trim());
    }

    // What the running tunnel holds for an address right now.
    private HeldRoute? Held(System.Net.IPAddress address)
    {
        var value = address.ToString();
        if (_tunnel.Tunneled.Contains(value))
        {
            return new HeldRoute(RoleToken.Proxy, "routed into the tunnel right now");
        }

        return _tunnel.Bypassed.Contains(value)
            ? new HeldRoute(RoleToken.Direct, "routed past the tunnel right now")
            : null;
    }

    // Stores a finished run where no capture floor reaches it, and puts its closing line in the agent log.
    // An MTU that does not fit the measured path is warned about on its own, whoever the run blames.
    private void Record(string rendered, bool blamed, MtuAdvice? advice = null)
    {
        _log.Store.AppendCheck(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rendered.TrimEnd());
        if (advice is not null)
        {
            _log.Warn("check", advice.Describe());
        }

        var closing = rendered.TrimEnd().Split('\n')[^1].Trim();
        if (blamed)
        {
            _log.Warn("check", closing);
            return;
        }

        _log.Info("check", closing);
    }

    // Every stored configuration with its text, for their servers to be asked what they offer.
    private async Task<IReadOnlyList<(string Config, string? Text)>> OfferTargetsAsync(CancellationToken ct)
    {
        var targets = new List<(string Config, string? Text)>();
        foreach (var name in await _store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            targets.Add((name, await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false)));
        }

        return targets;
    }

    // Refreshes the proxy catalog from server offers.
    private async Task<IpcAck> RefreshProxyCatalogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return await AskServersAsync(new IpcAck(true, string.Empty), ct).ConfigureAwait(false);
        }

        if (args.Count != 1)
        {
            return new IpcAck(false, "bad-proxy-command");
        }

        try
        {
            var targets = await OfferTargetsAsync(ct).ConfigureAwait(false);
            var proxies = await _offers.RefreshProxiesAsync(args[0], targets, OfferChangedAsync, ct).ConfigureAwait(false);
            var result = JsonSerializer.Serialize(proxies, IpcJson.Options);
            return new IpcAck(true, result);
        }
        catch (TransportProxyFault ex)
        {
            return new IpcAck(false, ex.Code);
        }
    }

    // Asks the servers again behind a configuration that was stored.
    private async Task<IpcAck> AskServersAsync(IpcAck ack, CancellationToken ct)
    {
        if (ack.Ok)
        {
            _offers.Warm(await OfferTargetsAsync(ct).ConfigureAwait(false), OfferChangedAsync);
        }

        return ack;
    }

    // Asks the servers of the configurations a subscription or a bundle brought.
    private async Task<IpcAck> AskNewServersAsync(IpcAck ack, CancellationToken ct)
    {
        await WarmUnaskedAsync(ct).ConfigureAwait(false);

        return ack;
    }

    // Asks in the background the servers of the configurations that were never asked under their text.
    private async Task WarmUnaskedAsync(CancellationToken ct)
    {
        await _offers.WarmUnaskedAsync(await OfferTargetsAsync(ct).ConfigureAwait(false), OfferChangedAsync, ct).ConfigureAwait(false);
    }

    // What asking the servers has to say, at the level its news deserves.
    private void OfferNote(string message, Exception? ex)
    {
        if (ex is null)
        {
            _log.Info("agent", message);
        }
        else
        {
            _log.Failure("agent", message, string.Empty, ex);
        }
    }

    // A server that offers the tunnel something else now shows it in the next snapshot. An offer that changed may
    // change the routing too, by lists the server handed out or by a ban; the tunnel takes it once the command that
    // asked is done.
    private Task OfferChangedAsync(string config)
    {
        _ = CheckConfigurationUpdatesAsync(config);
        return OfferSettingsChangedAsync(config);
    }

    private Task OfferSettingsChangedAsync(string config)
    {
        _linkedChanges.SignalChange();
        _ = Task.Run(() => ReapplyRoutingAsync(config));
        FindAppsLater();

        return PushAsync(CancellationToken.None);
    }

    private async Task ReapplyRoutingAsync(string config)
    {
        try
        {
            await GatedAsync(
                async () =>
                {
                    await KeepServerListsAsync(config, CancellationToken.None).ConfigureAwait(false);
                    var transport = await _store.GetConfigTransportAsync(config, CancellationToken.None).ConfigureAwait(false);
                    await ApplyInboundAsync(config, transport, CancellationToken.None).ConfigureAwait(false);
                    await ApplyRoutingAsync(CancellationToken.None).ConfigureAwait(false);
                },
                CancellationToken.None).ConfigureAwait(false);
            await PushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "the routing the server changed was not applied", ex);
        }
    }

    // Puts on the routing list a configuration whose server allows none but its own lists, and puts one of them in use
    // in place of the list in use.
    private async Task KeepServerListsAsync(string config, CancellationToken ct)
    {
        if (await ServerListsOnly.RoutingOnAsync(_store, config, ct).ConfigureAwait(false))
        {
            _log.Info("agent", $"{config}: its server allows none but its own routing lists; the configuration takes the routing list");
        }

        var inUse = await ConfigRouting.SelectedListAsync(_store, config, ct).ConfigureAwait(false);
        if (ServerListsOnly.Switch(await ServerListsOnly.OfAsync(_store, config, ct).ConfigureAwait(false), inUse) is not { } pick)
        {
            return;
        }

        Journal(SwitchLog.RoutingList(
            await ListNameAsync(inUse, ct).ConfigureAwait(false),
            await ListNameAsync(pick, ct).ConfigureAwait(false)));
        await ConfigRouting.SelectListAsync(_store, config, pick, ct).ConfigureAwait(false);
        _log.Info("agent", $"{config}: its server allows none but its own routing lists; routing list {pick} is put in use");
    }

    // Has the programs of the machine searched again behind a command that changed a routing list.
    private IpcAck Searched(IpcAck ack)
    {
        if (ack.Ok)
        {
            FindAppsLater();
        }

        return ack;
    }

    // Searches the programs of the machine for the names of the routing lists in the background.
    private void FindAppsLater() => _ = Task.Run(FindAppsAsync);

    // Keeps what each app:<name> of the routing lists stands for; a find that changes what the list in use names is put
    // in force on the running tunnel, or dials it again where a live session cannot take it.
    private async Task FindAppsAsync()
    {
        await _finding.WaitAsync().ConfigureAwait(false);
        try
        {
            var search = await AppFinds.SearchListsAsync(_store, InstalledPrograms.List, note => _log.Info("agent", note)).ConfigureAwait(false);
            if (search is not { Changed.Count: > 0 })
            {
                return;
            }

            _log.Info("agent", $"programs found again for {string.Join(", ", search.Changed.Select(name => "app:" + name))}");
            await GatedAsync(() => TakeFoundAppsAsync(search.Changed), CancellationToken.None).ConfigureAwait(false);
            await PushAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "the programs of this machine were not searched for the names of the routing lists", ex);
        }
        finally
        {
            _finding.Release();
        }
    }

    // Puts the programs found again in force on the running tunnel when the list in use names them.
    private async Task TakeFoundAppsAsync(IReadOnlyList<string> changed)
    {
        if (!_tunnel.Running
            || await ConfigRouting.SelectedListAsync(_store, _boundTarget, CancellationToken.None).ConfigureAwait(false) is not { } listId
            || await _store.GetRoutingListStampAsync(listId, CancellationToken.None).ConfigureAwait(false) is not { } stamp
            || !AppFinds.NamesOf(stamp.Rules).Intersect(changed, StringComparer.OrdinalIgnoreCase).Any())
        {
            return;
        }

        var routing = await TunnelRouting.LoadAsync(_store, _boundTarget, CancellationToken.None).ConfigureAwait(false);
        if (_tunnel.ApplyRules(routing))
        {
            return;
        }

        if (!string.Equals(_boundTarget, _selectedTarget, StringComparison.Ordinal))
        {
            _restartRequired = true;
            _log.Info("agent", "the routed list names other programs now; they apply on the next connect");
            return;
        }

        _log.Info("agent", $"{_boundTarget}: the routed list names other programs now; reconnecting so the tunnel takes them");
        await SetConnectionAsync("disconnect", CancellationToken.None, keepSelection: true).ConfigureAwait(false);
        await SetConnectionAsync("connect", CancellationToken.None).ConfigureAwait(false);
    }

    // The limit the server of the configuration standing up sets on the routing lists.
    private async Task<ListsLimit?> ServerListsLimitAsync(CancellationToken ct) =>
        _desiredConnected && _boundTarget is { Length: > 0 } name
            ? await ServerListsOnly.OfAsync(_store, name, ct).ConfigureAwait(false)
            : null;

    // The newer versions of the lists the server keeps read-only are taken once the gate is free: the answer of the
    // server may come inside a command that holds it.
    private Task TakeLater(IReadOnlyList<long> ids, CancellationToken ct)
    {
        _ = Task.Run(() => GatedAsync(() => TakeVersionsAsync(ids), CancellationToken.None));

        return Task.CompletedTask;
    }

    // Takes the newer versions of the read-only lists the way the update of a list does, and tells the clients.
    private async Task TakeVersionsAsync(IReadOnlyList<long> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                var taken = await UpdateRoutingListAsync([id.ToString(CultureInfo.InvariantCulture)], CancellationToken.None).ConfigureAwait(false);
                if (taken.Ok)
                {
                    _log.Info("routing", $"routing list {id} took the newer version its server keeps read-only");
                }
                else
                {
                    _log.Warn("routing", $"routing list {id} did not take the newer version its server keeps read-only: {taken.Message}");
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                _log.Warn("routing", $"routing list {id} did not take the newer version its server keeps read-only{Environment.NewLine}{ex}");
            }
        }

        await PushAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // The files of the geo sources a server handed out are fetched in the background, after the command that asked.
    private void FetchOffered(IReadOnlyList<GeoSource> sources) => _ = Task.Run(() => FetchOfferedAsync(sources));

    private async Task FetchOfferedAsync(IReadOnlyList<GeoSource> sources)
    {
        try
        {
            foreach (var source in sources)
            {
                var ack = await RefreshSourcesAsync(source.Name, CancellationToken.None).ConfigureAwait(false);
                if (!ack.Ok)
                {
                    _log.Warn("geo", $"{source.Name}: the source the server handed out was not fetched: {ack.Message}");
                }
            }
        }
        catch (Exception ex)
        {
            _log.Error("geo", "the sources the server handed out were not fetched", ex);
        }
    }

    // What the server of the selected configuration offers; it is asked again behind the answer.
    private async Task<IpcAck> ServerOfferAsync(CancellationToken ct)
    {
        var config = _selectedTarget ?? string.Empty;
        var text = await _store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
        _offers.Warm([(config, text)], OfferChangedAsync);

        return new IpcAck(true, OfferReply.Render(config, await _offers.OfferAsync(config, text, ct).ConfigureAwait(false)));
    }

    // Where the send leg uploads to, and whether that is the server of the selected configuration.
    private async Task<(string Url, bool Own)> UploadAsync(string path, string chosen, CancellationToken ct)
    {
        if (chosen.Length > 0 || _selectedTarget is not { Length: > 0 } config)
        {
            return (chosen, false);
        }

        var text = await _store.GetConfigTextAsync(config, ct).ConfigureAwait(false);

        return ServerOffers.Upload(chosen, await _offers.SpeedAsync(config, text, ct).ConfigureAwait(false), path);
    }

    // One address for a host, as the tunnel resolves it.
    private static async Task<string?> ResolveAsync(string host, CancellationToken ct)
    {
        if (host.Length == 0)
        {
            return null;
        }

        if (System.Net.IPAddress.TryParse(host, out var parsed))
        {
            return parsed.ToString();
        }

        try
        {
            var addresses = await System.Net.Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
            return addresses.FirstOrDefault(one => one.AddressFamily == System.Net.Sockets.AddressFamily.InterNetwork)?.ToString();
        }
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException or OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<IpcAck> CollectDiagnosticsAsync(CancellationToken ct)
    {
        try
        {
            await _log.FlushAsync(ct).ConfigureAwait(false);
            var sessions = new Dictionary<string, BundleSession>(StringComparer.Ordinal);
            if (_tunnel.Running && _boundTarget is { Length: > 0 } bound)
            {
                var connected = _boundStatus == ConnectionStatus.Connected;
                sessions[bound] = BundleSession.Capture(connected, _tunnel.RunningTransport, _tunnel.RoutingMode);
            }

            var connections = new BundleConnections(
                _selectedTarget, sessions, MultiServer: false, SurviveReboot: _surviveReboot,
                Reconnect: _periodicReconnect, RetrySeconds: _reconnectIntervalSeconds,
                OtherVpn: null, Notifications: BundleNotifications.Unsupported,
                ResolveMtu: MtuPlan.ResolveForLearnedLink, ReadDns: WgConfigEditor.GetDns);
            var sources = new BundleSources(
                Runtime: async token => (await GetRuntimeConfigAsync(token).ConfigureAwait(false)).Message,
                Cache: _ => Task.FromResult(CacheText()),
                Recent: _ => Task.FromResult(_log.Recent.Snapshot()),
                Connections: connections);
            var directory = Path.Combine(AgentPaths.Root, "diagnostics");
            var header = DiagnosticsHeader();
            var path = await _diagnostics.WriteAsync(directory, header, AgentLog.Render, sources, ct).ConfigureAwait(false);
            _log.Info("agent", $"diagnostics archive written to {path}; keys and credentials in it are masked");
            return new IpcAck(true, path);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "the diagnostics archive could not be built; nothing was written", ex);
            return new IpcAck(false, IpcMessage.Key("Agent_DiagnosticsFailed", ex.Message));
        }
    }

    // Opens the diagnostics summary with the build, the machine and the agent's own state.
    private string DiagnosticsHeader()
    {
        var sb = new StringBuilder();
        sb.AppendLine("AmneziaGeo diagnostics");
        sb.AppendLine($"app version:     {AgentBuild.Version}");
        sb.AppendLine($"os:              {RuntimeInformation.OSDescription} ({RuntimeInformation.OSArchitecture})");
        sb.AppendLine($"runtime:         {RuntimeInformation.FrameworkDescription}");
        sb.AppendLine($"library:         {AgentPaths.Root}");
        sb.AppendLine();
        sb.AppendLine("[settings]");
        sb.AppendLine($"log level:       {_logLevel}");
        sb.AppendLine($"routing log:     {(_routeLog ? "on" : "off")}");
        sb.AppendLine($"route ttl:       {_routeTtlSeconds}s");
        sb.AppendLine($"hold traffic:    {(_hold.Guard ? "on" : "off")}");
        sb.AppendLine();
        sb.AppendLine("[state]");
        sb.AppendLine($"selected target: {_selectedTarget ?? "-"}");
        sb.AppendLine($"bound target:    {_boundTarget ?? "-"}");
        sb.AppendLine($"status:          {_boundStatus}");
        sb.AppendLine($"held:            {(_hold.Down ? "yes, the tunnel is kept up while it carries nothing" : "no")}");
        sb.AppendLine($"connect failed:  {_connectFailed}");
        sb.AppendLine();
        foreach (var line in _session.Lines(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), Sessions()))
        {
            sb.AppendLine(line);
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private async Task<(ConfigEntry Entry, ServerOffer Offer)> BuildConfigEntryAsync(
        string name,
        SubscriptionMember? member,
        IReadOnlyDictionary<string, string> stale,
        TransportProxyState proxyState,
        CancellationToken ct)
    {
        var text = await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false) ?? string.Empty;
        var geo = await _store.GetTunnelGeoAsync(name, ct).ConfigureAwait(false);
        var transport = await _store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
        var dns = await _store.GetConfigDnsAsync(name, ct).ConfigureAwait(false);
        var exclusions = await _store.GetConfigExclusionsAsync(name, ct).ConfigureAwait(false);
        var offer = await _offers.OfferAsync(name, text, ct).ConfigureAwait(false);
        var settings = ClientProfileSettings.Resolve(name, text, transport, dns, offer);
        transport = settings.Transport;
        dns = settings.Dns;
        var vpnDns = VpnDns.Showing(dns, offer.Dns(), WgConfigEditor.GetDns(text), _tunnel.Beside());
        var offered = member is null ? null : offer.Subscription();
        var staleRevision = member is null ? null : stale.GetValueOrDefault(member.Subscription);
        var bound = string.Equals(name, _boundTarget, StringComparison.Ordinal);
        var handshake = bound ? _handshakeAge : -1;
        var reading = bound ? _link : LinkReading.Empty;
        var shown = bound ? (_loss?.Now ?? LinkNow.Unknown) : LinkNow.Unknown;
        var proxy = proxyState.Selections.SingleOrDefault(one => one.Config == name)
            ?? new TransportProxySelection(name, null, Enabled: false, UserChosen: false);
        var isXray = XrayClientProfile.IsConfig(text);
        var xray = isXray ? XrayTunSettings.Resolve(transport) : null;
        var serverFakeDns = ServerRoutePlan.SupportsFakeDns(offer.Routes);
        var policy = ConfigPolicy.From(offer);
        var serverRouteRevision = ServerRoutePlan.Revision(offer.Routes);
        var activeNode = bound && _boundStatus == ConnectionStatus.Connected ? _activeVpnNode : null;
        var vpnCatalogVersion = ServerOfferStore.VpnCatalogVersion(_store, name);
        var entry = new ConfigEntry(
            name,
            ProfileImport.Address(text),
            geo?.GeoSplit ?? false,
            StatusFor(name),
            geo is null ? [] : [.. geo.Rules.Select(GeoConfigurator.Format)],
            transport?.UseWebSocket ?? false,
            dns?.Servers ?? string.Empty,
            exclusions?.Exclusions ?? string.Empty,
            transport?.Mtu ?? 0,
            xray?.Ipv6 ?? Ipv6Plan.Enabled(transport, text),
            handshake,
            reading.RxBitsPerSecond,
            reading.TxBitsPerSecond,
            reading.HandshakesPerMinute,
            shown.LossPercent,
            shown.RttMs,
            member?.Subscription ?? string.Empty,
            member is { Present: false },
            WgConfigEditor.GetMtu(text),
            transport?.MtuMode ?? MtuMode.Auto,
            xray?.Mtu ?? MtuPlan.ResolveForLearnedLink(transport, text),
            transport?.UseRouter ?? true,
            transport?.AllowInbound ?? false,
            transport?.InboundNetwork ?? false,
            string.Join(", ", WgConfigEditor.GetAddresses(text)),
            WsEndpoint.Of(text, offer, transport)?.Display() ?? string.Empty,
            transport?.UseRouting ?? true,
            transport?.WebSocketHost ?? string.Empty,
            transport?.WebSocketPort ?? 0,
            WsEndpoint.SourceOf(text, offer) == WsSource.Settings,
            staleRevision is not null,
            reading.Churning,
            shown.LossStreak,
            transport?.AllowSignal ?? true,
            offer.SignalAllowed,
            transport?.HoldTraffic ?? true,
            dns?.VpnMode ?? VpnDnsMode.Default,
            dns?.VpnServers ?? string.Empty,
            vpnDns.Shown,
            vpnDns.Network,
            vpnDns.Server,
            vpnDns.Default,
            vpnDns.DefaultNetwork,
            offer.PresetsOnly,
            offer.Ours,
            offered?.Fault ?? string.Empty,
            offered?.Detail ?? string.Empty,
            proxy.Reference,
            proxy.UserChosen, bound && _tunnel.Running ? _tunnel.RunningTransport : null,
            TransportProxyEnabled: proxy.Enabled,
            TransportProxyAutomatic: proxy.Automatic,
            IsXray: isXray, LockedSettings: settings.Locked, XrayTun: transport?.XrayTun, ServerFakeDns: serverFakeDns,
            ServerRouteRevision: serverRouteRevision, Policy: policy,
            ActiveVpnNode: activeNode, VpnCatalogVersion: vpnCatalogVersion,
            TransportProxyPlan: TransportProxyCatalog.ReadFailoverPlan(proxyState, proxy, text),
            SubscriptionOfferedRevision: staleRevision,
            ServicesPort: transport?.ServicesPort ?? 0, DefaultServicesPort: offer.ServicesPort() > 0 ? offer.ServicesPort() : ConfigServices.Port(text), Ipv6Mode: Ipv6Modes.Of(transport), Ipv6Available: Ipv6Plan.Available(text));
        return (entry, offer);
    }

    // Which subscription brought which configuration, read once for the whole snapshot.
    private async Task<Dictionary<string, SubscriptionMember>> SubscriptionMembersAsync(CancellationToken ct)
    {
        var members = new Dictionary<string, SubscriptionMember>(StringComparer.Ordinal);
        foreach (var member in await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false))
        {
            members[member.ConfigName] = member;
        }

        return members;
    }

    private async Task<IReadOnlyList<SourceEntry>> BuildSourcesAsync(CancellationToken ct)
    {
        var metaByName = (await _store.ListGeoFilesAsync(ct).ConfigureAwait(false)).ToDictionary(m => m.Name, StringComparer.Ordinal);
        var entries = new List<SourceEntry>();
        foreach (var source in await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false))
        {
            var meta = metaByName.GetValueOrDefault(source.Name);
            var updating = _updatingSources.Contains(source.Name);
            var volume = _sourceProgress.GetValueOrDefault(source.Name);
            entries.Add(new SourceEntry(
                source.Name,
                source.Kind,
                source.Url,
                meta?.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture),
                meta?.CategoryCount ?? 0,
                updating,
                updating ? volume.Percent : 0,
                meta?.UpdateAvailable ?? false,
                updating ? null : _sourceErrors.GetValueOrDefault(source.Name),
                updating ? volume.Read : 0,
                updating ? volume.Total : 0));
        }

        return entries;
    }

    private async Task StoreSelectedTargetAsync(string? target, CancellationToken ct)
    {
        if (!string.Equals(_selectedTarget, target, StringComparison.Ordinal))
        {
            ClearRetryPath();
        }

        _personalReconnect.Clear();
        _selectedTarget = target;
        await _store.SetSettingAsync(StateKeys.SelectedTarget, target ?? string.Empty, ct).ConfigureAwait(false);
    }

    private string StatusFor(string name)
    {
        return string.Equals(name, _boundTarget, StringComparison.Ordinal) ? _boundStatus : ConnectionStatus.Idle;
    }

    private sealed class SourceProgress : IProgress<GeoDownload>
    {
        private readonly LinuxAgent _agent;
        private readonly string _name;
        private readonly GeoProgressPublisher _publisher;
        private readonly Lock _gate = new();
        private GeoDownload _latest;
        private GeoDownload _sent;

        /// <summary>
        /// ctor
        /// </summary>
        public SourceProgress(LinuxAgent agent, string name)
        {
            _agent = agent;
            _name = name;
            var logger = new AgentLogger<GeoProgressPublisher>(agent._log, "geo");
            _publisher = new GeoProgressPublisher(
                PublishAsync,
                ex => logger.LogWarning(ex, "the rule database download status could not be sent"));
        }

        public void Report(GeoDownload value)
        {
            lock (_gate)
            {
                if (_latest == value)
                {
                    return;
                }

                _latest = value;
            }

            _publisher.Notify();
        }

        public Task RunAsync(CancellationToken ct) => _publisher.RunAsync(ct);

        private async Task PublishAsync()
        {
            var value = Latest();
            if (_sent == value)
            {
                return;
            }

            _agent._sourceProgress[_name] = value;
            await _agent.PushAsync(CancellationToken.None).ConfigureAwait(false);
            _sent = value;
        }

        private GeoDownload Latest()
        {
            lock (_gate)
            {
                return _latest;
            }
        }
    }

    private async Task PushAsync(CancellationToken ct)
    {
        _supervisorWake.Wake();
        UpdateRetryPathWatch();
        UpdateGeoSchedule();
        var installing = _updater.Installing ? 1 : 0;
        if (Interlocked.Exchange(ref _installObserved, installing) != installing)
        {
            _installWake.Wake();
        }

        if (StateChanged is { } handler)
        {
            await handler(ct).ConfigureAwait(false);
        }
    }

    // The text of every stored configuration.
    // The private networks and hosts the stored configurations reach, each behind the name of the one reaching it
    // and a tab.
    private async Task<IReadOnlyList<string>> ConfigSubnetsAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var name in await _store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            if (await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false) is not { Length: > 0 } text)
            {
                continue;
            }

            foreach (var network in PrivateNetworks.Reachable(text))
            {
                lines.Add($"{name}\t{network}");
            }
        }

        return lines;
    }

    internal static bool IsKnownLogTable(string name) => name is SqliteLogStore.AgentTable or SqliteLogStore.DnsTable
        or SqliteLogStore.RoutesTable or SqliteLogStore.ChecksTable or SqliteLogStore.ProbeTable;

    // Reconnect interval in seconds, clamped to a sane window.
    private static int ReconnectInterval(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var seconds)
            ? Math.Clamp(seconds, 5, 3600)
            : 30;

    private static int GeoInterval(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            ? Math.Clamp(hours, MinGeoIntervalHours, MaxGeoIntervalHours)
            : 24;

    private static int SubscriptionInterval(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            ? Math.Clamp(hours, SettingKeys.SubscriptionIntervalMinHours, SettingKeys.SubscriptionIntervalMaxHours)
            : DefaultSubscriptionIntervalHours;

    private static bool IsOn(string? token) => token is "on" or "true" or "1";

    private static string KnownLogLevel(string token)
    {
        return token switch
        {
            "none" or "trace" or "debug" or "info" or "warning" or "error" => token,
            _ => "error",
        };
    }

    private static IpcAck Ok() => new(true, string.Empty);

    private static IpcAck Fail() => new(false, "malformed command");

    private static IpcAck NotFound(string name) => new(false, $"'{name}' not found");

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _offers.Received -= OnVpnOfferReceived;
        _offers.VpnCatalogUpdated -= OnVpnCatalogUpdated;
        _offers.SubscriptionUpdateNeeded -= OnSubscriptionUpdateNeeded;
        _connectionPreparation.Cancel();
        _connectWork.GetAwaiter().GetResult();
        StopLossProbe();
        _proxy.Dispose();
        _hotspot.Dispose();
        _updater.Dispose();
        _tunnel.Dispose();
        _handoff.Dispose();
        _geoHttp.Dispose();
        _httpClient.Dispose();
        _commandGate.Dispose();
        _sourcesGate.Dispose();
        _store.ClearPool();
    }
}
