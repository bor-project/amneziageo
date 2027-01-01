using System.Collections.Concurrent;
using System.Globalization;
using System.Net.Http;
using System.Text.Json;
using Android.App;
using Android.Content;
using Android.Net;
using Android.OS;
using AmneziaGeo.Android.Engine;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Routing;
using AmneziaGeo.Ui.Services;
using Microsoft.Extensions.Logging.Abstractions;

namespace AmneziaGeo.Android.Ui.Services;

/// <summary>
/// In-process agent for the Android head: persists configs, projects status snapshots, and drives
/// the tunnel through <see cref="GeoVpnService"/>.
/// </summary>
internal sealed partial class AndroidAgentConnection : IAgentConnection, ILinkSampleSource, ILogFollowSource, IVpnCatalogSource
{
    private readonly Dictionary<string, string> _configs = new(StringComparer.Ordinal);
    private readonly ConfigNameClaims _configNames;
    private sealed record AwaitingBackup((Guid Issuer, Guid Subscription) Source);
    private AwaitingBackup? _awaitingBackup;
    private readonly object _saveGate = new();

    // The order the list is shown in; the store file keeps it as the order its config map is written in.
    private List<string> _order = [];
    private readonly string _storePath;

    // Age past which the tunnel's own snapshot of what it carries is no longer an answer about what runs now.
    private const int SessionWindowSeconds = 60;

    // What the system broadcasts when this device starts or stops sharing its network.
    private const string TetherChanged = "android.net.conn.TETHER_STATE_CHANGED";

    // How long after that broadcast the links are read once more.
    private const int TetherSettleMs = 2000;

    // How long a burst of changes in the networks is waited out before the links are read.
    private const int LinkSettleMs = 300;

    // How long a probe handed to the tunnel is waited for, and how often its result is looked for.
    private const int ProbeWaitMs = 40_000;

    // How long the tunnel is waited for while it asks the server of a configuration before a switch.
    private const int SwitchWaitMs = 15_000;

    // How long after a refused switch the snapshot is told once more.
    private const int RetellMs = 100;

    // Raises of a session that went with its process, and the time they are counted over.
    private const int GoneRaises = 3;
    private const int GoneWindowMs = 120_000;

    // Leaves the start-up rush to the interface before the first geo check goes out.
    private const int GeoStartDelaySeconds = 5;

    // The pause before a source a scheduled check did not reach is asked again, and how many times.
    private const int GeoRecheckMinutes = 10;
    private const int GeoRechecks = 3;
    private const int MinGeoIntervalHours = 1;
    private const int MaxGeoIntervalHours = 24 * 7;

    private const int DefaultSubscriptionIntervalHours = 12;

    // How long the networks the device stands in are taken as read for the window.
    private const int LocalReadMs = 10_000;
    internal static string AppVersion { get; } = ReadAppVersion();

    private readonly SqliteStateStore _store;
    private IReadOnlyList<TransportProxySummary> _transportProxies = [];
    private IReadOnlyDictionary<string, (TransportProxySelection Selection, ProxyFailoverPlan Plan)> _transportSelections =
        new Dictionary<string, (TransportProxySelection, ProxyFailoverPlan)>();
    private readonly SemaphoreSlim _transportRefreshGate = new(1, 1);
    private readonly SemaphoreSlim _offerRefreshGate = new(1, 1);
    private string? _signalRebuilding;
    private readonly GeoConfigurator _geo;
    private readonly GeoFileUpdater _geoUpdater;
    private readonly GeoProgressPublisher _geoProgress;
    private readonly AndroidGeoFileStore _geoFiles;
    private readonly GeoUpdateChecker _geoChecker;
    private readonly AndroidAgentLog _log;
    private readonly GeoHttp _geoHttp;
    private readonly HttpClient _httpClient = new();
    private readonly AndroidUpdater _updater;
    private readonly ServerOffers _offers;
    private readonly object _loadGate = new();
    private readonly object _startGate = new();
    // Null until the store has been read: the snapshot says "not loaded yet", not "no lists".
    private IReadOnlyList<RoutingListEntry>? _routingSummaries;
    private IReadOnlyDictionary<string, ConfigTransport> _transports = new Dictionary<string, ConfigTransport>(StringComparer.Ordinal);

    // The name servers of each config: what the names through the tunnel are asked of.
    private IReadOnlyDictionary<string, ConfigDns> _dns = new Dictionary<string, ConfigDns>(StringComparer.Ordinal);
    private IReadOnlyDictionary<string, ServerOffer> _offered = new Dictionary<string, ServerOffer>(StringComparer.Ordinal);

    // The networks the device stands in, as the window last read them, and when.
    private IReadOnlyList<string> _localNets = [];
    private long _localReadAt;

    // The limit the server of the configuration standing up sets on the routing lists, as last read.
    private ListsLimit? _serverLists;

    // What the device found for each app:<name> of the routing lists, as last kept.
    private IReadOnlyDictionary<string, IReadOnlyList<string>> _appFinds = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);

    // One search of the programs of the device at a time.
    private readonly SemaphoreSlim _finding = new(1, 1);

    // Which subscription brought which configuration; empty until the store has been read.
    private IReadOnlyDictionary<string, SubscriptionMember> _members = new Dictionary<string, SubscriptionMember>(StringComparer.Ordinal);

    // Subscriptions whose server holds another revision than the one read last.
    private IReadOnlyDictionary<string, string> _stale = new Dictionary<string, string>(StringComparer.Ordinal);
    private IReadOnlyList<GeoSource> _geoSources = [];
    private IReadOnlyList<GeoFileMetadata> _geoFileMeta = [];
    private readonly ConcurrentDictionary<string, byte> _updatingSources = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<string, string> _sourceErrors = new(StringComparer.Ordinal);

    // Per-source download volume while a base is being fetched.
    private readonly ConcurrentDictionary<string, GeoDownload> _sourceProgress = new(StringComparer.Ordinal);
    private readonly Lazy<Task> _loadTask;
    private readonly Lazy<Task> _initTask;
    private Task? _geoFilesTask;
    private VpnBridge.Listener? _events;
    private readonly object _linkGate = new();
    private VpnBridge.Listener? _tether;
    private LinkWatch? _links;
    private int _linksDue;
    private readonly TunnelWatch _watch = new(GoneRaises, GoneWindowMs);
    private readonly Handler _ticks = new(Looper.MainLooper!);
    private readonly object _tickGate = new();
    private int _watchGeneration;
    private bool _watchScheduled;

    // Когда голова собирала снимок по показанию связи.
    private long _linkToldAt;

    // Показание связи пришло без окна на экране и в снимок не попало.
    private volatile bool _linkUntold;

    private string? _selectedTarget;
    private long? _selectedRoutingList;
    private ConfigRoutingMemory _routingChoices = new();

    // What the notification of a tunnel taken down was last told, so the same is not posted again.
    private string _downNotice = string.Empty;

    // Set while the tunnel process is gone and the session is to be raised again without the window.
    private bool _raiseOwed;
    private string? _boundTarget;
    private string _boundStatus = ConnectionStatus.Disconnected;
    private long _handshakeUnix;
    private LinkReading _link = LinkReading.Empty;
    private volatile LinkNow _linkNow = LinkNow.Unknown;
    private DateTimeOffset _linkLoggedAt;
    private bool _churnLogged;
    private DateTimeOffset _churnSince;
    private bool _active;
    private bool _restartRequired;
    private string _restartSessionId = string.Empty;

    // Просил ли пользователь быть подключённым: держится через падения связи и гаснет только по отбою.
    private bool _dialWanted;

    // Сколько ждать остановки туннеля перед подъёмом заново.
    private static readonly TimeSpan RestartWait = TimeSpan.FromSeconds(5);

    // Setting keys of the retry, which this platform holds fixed.
    private const string PeriodicReconnectKey = "periodic-reconnect-enabled";
    private const string ReconnectIntervalKey = "periodic-reconnect-interval-seconds";
    private bool _connectFailed;
    private string _connectFailReason = string.Empty;
    private string _connectFailDetail = string.Empty;

    // Failed attempts in a row of the connect the tunnel is dialling.
    private int _retryAttempt;
    private DialPathIssue _retryPathIssue;
    private bool _started;

    // Whether a listener was there when the agent announced itself.
    private bool _heard;
    private bool _loaded;
    private bool _disposed;
    private string _logLevel = "error";
    private bool _routeLog;
    private bool _directTcp = true;
    private bool _excludeRoutes = true;
    private bool _localInTunnel;
    private string _tunnelNotice = TunnelNoticeModes.Full;
    private int _routeTtl = 300;
    private int _splitLimit = SplitBudget.DefaultLimit;
    // Whether the plan in force adds the named applications to the rules by connection; read off the plan when the
    // process has not built one yet.
    private bool? _planAttributed;
    private volatile bool _geoAutoCheck = true;
    private volatile int _geoCheckIntervalHours = 24;
    private volatile bool _subscriptionAutoRefresh = true;
    private volatile int _subscriptionStamp;
    private CancellationTokenSource? _subscriptionChecks;
    private volatile int _subscriptionIntervalHours = DefaultSubscriptionIntervalHours;
    private readonly ScheduleSignal _subscriptionSchedule = new();
    private readonly SemaphoreSlim _subscriptionMonitorGate = new(1, 1);
    private readonly LinkedChangeMonitor _linkedSubscriptions = new();
    private IReadOnlyList<(string Name, int Hours, DateTimeOffset? CheckedAt, string Offered)> _subscriptionDates = [];
    private DateTimeOffset _geoCheckedAt;
    private readonly GeoRecheck _geoRecheck = new(TimeSpan.FromMinutes(GeoRecheckMinutes), GeoRechecks);
    private readonly CancellationTokenSource _geoChecks = new();
    private readonly ScheduleSignal _geoSchedule = new();
    private readonly SemaphoreSlim _geoDownloadGate = new(1, 1);
    private readonly ConnectionPreparation _connectionPreparation = new();
    private PreparedTunnel? _preparationTun;
    private PreparedTunnel? _awaitingRoutes;
    private bool _alwaysOn;
    private bool _alwaysOnLockdown;
    private LocalProxyOptions _proxyOptions = new();
    private string _proxyOfferLine = string.Empty;

    public event Action? Connected;

    public event Action? Disconnected;

    public event Action<StatusSnapshot>? SnapshotReceived;

    public event Action<LinkUpdate>? LinkSampleReceived;

    /// <summary>
    /// The in-process agent instance.
    /// </summary>
    public static AndroidAgentConnection? Current => Instance.IsValueCreated ? Instance.Value : null;

    private static readonly Lazy<AndroidAgentConnection> Instance = new(() => new());

    internal static AndroidAgentConnection GetOrCreate() => Instance.Value;

    /// <summary>
    /// Latest snapshot pushed to the listeners.
    /// </summary>
    public StatusSnapshot? Latest { get; private set; }

    /// <summary>
    /// Awaits the store load and republishes the snapshot it filled.
    /// </summary>
    public async Task ReadyAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        PushSnapshot();
    }

    /// <summary>
    /// ctor
    /// </summary>
    private AndroidAgentConnection()
    {
        _configNames = new ConfigNameClaims(_configs);
        var dir = Application.Context.FilesDir?.AbsolutePath ?? ".";
        _storePath = System.IO.Path.Combine(dir, "agent.json");
        var geoFiles = new AndroidGeoFileStore(System.IO.Path.Combine(dir, "geo"));
        _geoFiles = geoFiles;
        _store = new SqliteStateStore(System.IO.Path.Combine(dir, "state.db"));
        TransportProxyCatalog.For(_store, _ => Task.FromResult<IReadOnlyDictionary<string, string>>(new Dictionary<string, string>(_configs, StringComparer.Ordinal)));
        _geoHttp = new GeoHttp(_httpClient, NullLogger<GeoHttp>.Instance, PastTunnel.ConnectAsync);
        _geoUpdater = new GeoFileUpdater(_store, _geoHttp, geoFiles);
        _geoChecker = new GeoUpdateChecker(_store, _geoHttp, geoFiles);
        _geo = new GeoConfigurator(_store, geoFiles);
        _log = new AndroidAgentLog(System.IO.Path.Combine(dir, "log.db"));
        _log.Context = NetworkContext;
        _geoProgress = new GeoProgressPublisher(() =>
        {
            if (!_disposed)
            {
                PushSnapshot();
            }

            return Task.CompletedTask;
        }, ex => _log.Warn("geo", "the rule database download status could not be sent", ex));
        _updater = new AndroidUpdater(_httpClient, _log, PushSnapshot, AppVersion, UpdateServers, Save);
        _offers = new ServerOffers(
            _store,
            OfferNote,
            (point, ct) => ServerHello.AskAsync(point, PastTunnel.ConnectAsync, ct),
            geo: _geo,
            fetch: sources => _ = Task.Run(() => FetchOfferedAsync(sources)),
            take: (ids, ct) => Task.Run(() => TakeVersionsAsync(ids), ct),
            carried: Carries,
            dialed: DialedAsync,
            insidePath: (config, address, _) => Task.FromResult(Carries(config) && TunnelHello.Reaches(_configs.GetValueOrDefault(config, ""), address)),
            askConfined: (config, point, ct) => Carries(config) ? TunnelHello.AskAsync(_configs.GetValueOrDefault(config, ""), point, ct)
                : Task.FromResult(new HelloReply(null, false)),
            askManual: (point, ct) => ServerHello.AskAsync(point,
                (context, token) => PastTunnel.ConnectProxyAsync(context.DnsEndPoint, token), ct),
            runningProxy: VpnBridge.ReadRunningTransport);
        _offers.Received += OnVpnOfferReceived;
        _offers.VpnCatalogUpdated += OnVpnCatalogUpdated;
        _offers.SubscriptionUpdateNeeded += OnSubscriptionUpdateNeeded;
        _offers.RoutesChanged += name =>
        {
            if (Carries(name))
            {
                RequireRestart();
            }
        };
        _loadTask = new(() => Task.Run(EnsureLoaded));
        _initTask = new(() => Task.Run(InitAsync));
    }

    internal Task PreloadAsync() => _loadTask.Value;

    // Whether the tunnel of a config is up now: the hello then goes inside it.
    private bool Carries(string config) =>
        (_activeVpnNode?.Id is null or LinkedVpn.Original)
        && _boundStatus == ConnectionStatus.Connected && string.Equals(_boundTarget, config, StringComparison.Ordinal);

    // Returns the address the tunnel of a config dials, as the network under the tunnel names its server.
    private async Task<string?> DialedAsync(string config, CancellationToken ct)
    {
        var host = ConfigServices.Host(_configs.GetValueOrDefault(config));

        return host.Length == 0 ? null : (await PastTunnel.AddressAsync(host, ct).ConfigureAwait(false))?.ToString();
    }

    // Tells whether an address lies in a network the device stands in; the window takes the networks it read within
    // the last ten seconds, a connect reads them anew.
    private Func<string, bool> Beside(bool fresh = false)
    {
        var now = System.Environment.TickCount64;
        if (fresh || _localReadAt == 0 || now - _localReadAt > LocalReadMs)
        {
            _localNets = [.. GeoVpnService.LocalSubnets()];
            _localReadAt = now;
        }

        return PrivateNetworks.Beside(_localNets);
    }

    public void Start()
    {
        lock (_startGate)
        {
            StartCore();
        }
    }

    private void StartCore()
    {
        if (_disposed)
        {
            return;
        }

        // A window that joins an agent the console raised is told what the agent has told nobody.
        if (_started)
        {
            if (!_heard && Connected is not null)
            {
                _heard = true;
                Connected.Invoke();
                PushSnapshot();
            }

            // Looks at the tunnel process before a command reads the stage.
            LookAtTunnel();
            return;
        }

        _started = true;
        _heard = Connected is not null;
        EnsureLoaded();
        _log.SetCaptureLevel(_logLevel);
        _log.SetRouteLog(_routeLog);
        _events = new VpnBridge.Listener { Handler = OnVpnEvent };
        VpnBridge.Listen(Application.Context, _events, VpnBridge.ActionEvent);
        MainActivity.Resumed += SyncTunnelState;
        MainActivity.Resumed += _geoSchedule.Notify;
        MainActivity.ShownChanged += PaceWatch;
        MainActivity.ShownChanged += WatchLinks;
        MainActivity.ShownChanged += WatchSubscriptions;
        WatchLinks(MainActivity.Shown);
        TakeTunnelStage();
        Connected?.Invoke();
        PushSnapshot();
        SyncTunnelState();
        _ = EnsureInitAsync().ContinueWith(_ => PushSnapshot(), TaskScheduler.Default);
        _ = _geoProgress.RunAsync(_geoChecks.Token);
        _ = CheckGeoUpdatesAsync(_geoChecks.Token);
        WatchSubscriptions(MainActivity.Shown);
    }

    /// <summary>
    /// Sends a command and localizes the reply.
    /// </summary>
    public async Task<IpcAck> SendCommandAsync(IpcCommand command)
    {
        var ack = await DispatchAsync(command).ConfigureAwait(false);
        return IpcMessage.TryParse(ack.Message, out var key, out var args)
            ? ack with { Message = Loc.Instance.Get(key, args) }
            : ack;
    }

    /// <inheritdoc/>
    public Task LogUiStallAsync(string message)
    {
        _log.Debug("ui", message);
        return Task.CompletedTask;
    }

    // Reads the version the package manager reports for this build.
    private static string ReadAppVersion()
    {
        try
        {
            var context = Application.Context;
            var name = context.PackageName;
            var info = name is null ? null : context.PackageManager?.GetPackageInfo(name, 0);
            return info?.VersionName ?? string.Empty;
        }
        catch (Exception ex)
        {
            global::Android.Util.Log.Warn("AndroidAgent", "reading the package version failed: " + ex);
            return string.Empty;
        }
    }

    public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => DispatchAsync(command);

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
        ReleasePreparationTun();
        _geoChecks.Cancel();
        MainActivity.Resumed -= SyncTunnelState;
        MainActivity.Resumed -= _geoSchedule.Notify;
        MainActivity.ShownChanged -= PaceWatch;
        MainActivity.ShownChanged -= WatchLinks;
        MainActivity.ShownChanged -= WatchSubscriptions;
        WatchSubscriptions(false);
        WatchLinks(false);
        VpnBridge.RequestWatch(Application.Context, string.Empty, null);
        ScheduleTunnelWatch();
        if (_events is not null)
        {
            Application.Context.UnregisterReceiver(_events);
            _events = null;
        }

        _geoChecks.Dispose();
        _updater.Dispose();
        _geoHttp.Dispose();
        _httpClient.Dispose();
        _log.Dispose();
        if (_started)
        {
            Disconnected?.Invoke();
        }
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

    private async Task<IpcAck> DispatchAsync(IpcCommand command)
    {
        await PreloadAsync().ConfigureAwait(false);
        if (command.Op is IpcContract.OpListTransportProxies or IpcContract.OpGetTransportProxy
            or IpcContract.OpSaveTransportProxy or IpcContract.OpRemoveTransportProxy
            or IpcContract.OpSelectTransportProxy or IpcContract.OpProxyFailover or IpcContract.OpProbeTransportProxy or IpcContract.OpProbeTransportProxyDraft)
        {
            await EnsureInitAsync().ConfigureAwait(false);
            var proxyAck = (await TransportProxyCommands.TryExecuteAsync(_store, command, probe: ProbeTransportAsync, probeTarget: ProbeTransportTargetAsync,
                running: _active && _boundTarget is { Length: > 0 } ? [_boundTarget] : [],
                changed: config =>
                {
                    if (_active && _boundTarget == config)
                    {
                        RequireRestart();
                    }
                }, actual: _active && _boundTarget is { Length: > 0 } actualTargetName && VpnBridge.ReadRunningTransport(actualTargetName) is { } actualTransport
                    ? new Dictionary<string, RunningTransportProxy>(StringComparer.Ordinal) { [actualTargetName] = actualTransport } : null).ConfigureAwait(false))!;

            await RefreshTransportProxiesAsync().ConfigureAwait(false);
            if (proxyAck.Ok && command.Op == IpcContract.OpProxyFailover && command.Args.Count is 2 or 3)
            {
                if (_boundTarget == command.Args[0] && VpnBridge.ReadRequest() is { ProxyCandidates: null }
                    && await TransportProxyCatalog.For(_store).FailoverAsync(command.Args[0]).ConfigureAwait(false) is not null)
                {
                    RequireRestart();
                }

                await RefreshRunningTransportLaterAsync().ConfigureAwait(false);
            }

            PushSnapshot();
            return proxyAck;
        }

        var args = command.Args;
        switch (command.Op)
        {
            case IpcContract.OpImportConfig:
            case IpcContract.OpEditConfig:
            {
                if (args.Count < 2)
                {
                    return Fail();
                }

                if (XrayLinkCodec.IsImportBlocked(args[1], AndroidXrayEngine.Available))
                {
                    return ProfileImport.XrayImportRefusal();
                }

                var rejected = RejectBadConfig(args[1]);
                if (rejected is not null)
                {
                    return rejected;
                }

                await EnsureInitAsync().ConfigureAwait(false);
                var create = command.Op == IpcContract.OpImportConfig;
                var result = await ProfileLinkImport.SaveAsync(_store, args, create, StoreAsync, RefreshOrigin, CancellationToken.None, _configs)
                    .ConfigureAwait(false);
                if (result.Ok && result.ImportedConfig is null && !XrayLinkCodec.IsLink(args[1]))
                {
                    var current = _configs.GetValueOrDefault(args[0]);
                    _offers.Warm([(args[0], current)], OfferChangedAsync);
                }

                return result;

                void RefreshOrigin(string name, string current)
                {
                    _offers.WarmFresh(name, current, OfferChangedAsync, CancellationToken.None);
                }

                Task<IpcAck> StoreAsync(IReadOnlyList<string> input, CancellationToken ct)
                {
                    ct.ThrowIfCancellationRequested();
                    var name = input[0];
                    using var importedName = TryClaimConfigNames([name], out var busy);
                    if (importedName is null || !importedName.Write(name, input[1], create))
                    {
                        var conflict = busy ?? name;
                        var message = IpcMessage.Key("Agent_ConfigNameTaken", conflict);
                        var refused = new IpcAck(false, message);
                        return Task.FromResult(refused);
                    }

                    if (create && _selectedTarget is null)
                    {
                        SelectTarget(name);
                    }

                    Save();
                    PushSnapshot();
                    var saved = Ok();
                    return Task.FromResult(saved);
                }
            }

            // One head, one process: presence needs no announcing here; the servers are asked what they offer.
            case IpcContract.OpAttachUi:
                _offers.Warm(OfferTargets(), OfferChangedAsync);
                return Ok();

            case IpcContract.OpAddConfig:
                return AskServers(await AddConfigAsync(args).ConfigureAwait(false));

            case IpcContract.OpCopyConfig:
                return await CopyConfigAsync(args).ConfigureAwait(false);

            case IpcContract.OpAddSubscription:
                return await AskNewServersAsync(await AddSubscriptionAsync(args).ConfigureAwait(false)).ConfigureAwait(false);

            case IpcContract.OpListSubscriptions:
                return await ListSubscriptionsAsync(args).ConfigureAwait(false);

            case IpcContract.OpListVpnNodes:
            case IpcContract.OpPrioritizeVpnNode:
            case IpcContract.OpSelectVpnNode:
            case IpcContract.OpRenameVpnNode:
            case IpcContract.OpMoveVpnNode:
                return await ExecuteVpnNodeAsync(command).ConfigureAwait(false);

            case IpcContract.OpResetHelloCache:
                return await ResetHelloCacheAsync(args).ConfigureAwait(false);

            case IpcContract.OpApplyConfigUpdate:
                return await ApplyConfigurationUpdateAsync(args).ConfigureAwait(false);
            case IpcContract.OpRefreshSubscription:
            case IpcContract.OpRetrySubscriptionProfile:
                return await RefreshSubscriptionAsync(command).ConfigureAwait(false);

            case IpcContract.OpRemoveSubscription:
                return await RemoveSubscriptionAsync(args).ConfigureAwait(false);

            case IpcContract.OpConfigSubscription:
                return await ConfigSubscriptionAsync(args).ConfigureAwait(false);

            case IpcContract.OpRemoveConfig:
                return await RemoveConfigAsync(args).ConfigureAwait(false);

            case IpcContract.OpGetConfig:
                return args.Count > 0 && _configs.TryGetValue(args[0], out var text)
                    ? await ProfileLinkImport.ReadAsync(_store, args, text, CancellationToken.None).ConfigureAwait(false)
                    : Fail();

            case IpcContract.OpSelectConfig:
                return await SelectConfigAsync(args).ConfigureAwait(false);

            case IpcContract.OpSetConnection:
                return await SetConnectionAsync(args.Count > 0 ? args[0] : string.Empty);

            case IpcContract.OpRenameConfig:
                return await RenameConfigAsync(args).ConfigureAwait(false);

            case IpcContract.OpReorderConfigs:
                return ReorderConfigs(args);

            case IpcContract.OpAssignRouting:
                return await AssignRoutingAsync(args).ConfigureAwait(false);

            case IpcContract.OpAddSource:
                return await AddSourceAsync(args);

            case IpcContract.OpRemoveSource:
                return await RemoveSourceAsync(args);

            case IpcContract.OpEditSource:
                return await EditSourceAsync(args);

            case IpcContract.OpUpdateSource:
                return await UpdateSourceAsync(args);

            case IpcContract.OpRestoreGeoDefaults:
                await EnsureInitAsync().ConfigureAwait(false);
                var restored = await GeoDefaults.RestoreAsync(_store, CancellationToken.None).ConfigureAwait(false);
                return await UpdateSourcesAsync(restored).ConfigureAwait(false);

            case IpcContract.OpUpdateSources:
            case IpcContract.OpDownloadGeo:
                return await UpdateAllSourcesAsync();

            case IpcContract.OpCheckSource:
                return await CheckSourceAsync(args);

            case IpcContract.OpCheckSources:
                return await CheckSourcesAsync();

            case IpcContract.OpRefreshSources:
                await EnsureInitAsync().ConfigureAwait(false);
                await RefreshGeoSourcesAsync().ConfigureAwait(false);
                PushSnapshot();
                return Ok();

            case IpcContract.OpListLocalSubnets:
                return new IpcAck(true, string.Join('\n', GeoVpnService.LocalSubnets()));

            case IpcContract.OpListTunnelSubnets:
                await EnsureInitAsync().ConfigureAwait(false);
                return new IpcAck(true, string.Join('\n', ConfigSubnets()));

            // Гео-базы разбираются в пуле: разворачивание правил держит вызывающий поток, а он тут UI-шный.
            case IpcContract.OpListGeo:
                return await Task.Run(ListGeoAsync).ConfigureAwait(false);

            case IpcContract.OpGetGeoEntries:
                return await Task.Run(() => GetGeoEntriesAsync(args)).ConfigureAwait(false);

            case IpcContract.OpSaveRoutingList:
                return Searched(await Task.Run(() => UnlessReadOnlyAsync(args, SaveRoutingListAsync)).ConfigureAwait(false));

            case IpcContract.OpGetRoutingList:
                return await Task.Run(() => GetRoutingListAsync(args)).ConfigureAwait(false);

            case IpcContract.OpCountRoutes:
                return await Task.Run(() => CountRoutesAsync(args)).ConfigureAwait(false);

            case IpcContract.OpRemoveRoutingList:
                return await Task.Run(() => UnlessReadOnlyAsync(args, RemoveRoutingListAsync)).ConfigureAwait(false);

            case IpcContract.OpUpdateRoutingList:
                return Searched(await Task.Run(() => UpdateRoutingListAsync(args)).ConfigureAwait(false));

            case IpcContract.OpReorderRoutingLists:
                return await Task.Run(() => ReorderRoutingListsAsync(args)).ConfigureAwait(false);

            case IpcContract.OpGetRoutingSettings:
                return await Task.Run(() => GetRoutingSettingsAsync(args)).ConfigureAwait(false);

            case IpcContract.OpSetRoutingSettings:
                return await Task.Run(() => UnlessReadOnlyAsync(args, SetRoutingSettingsAsync)).ConfigureAwait(false);

            case IpcContract.OpSetWebSocket:
                return await SetWebSocketAsync(args);

            case IpcContract.OpSetXrayTun:
            case IpcContract.OpSetProfileChoices:
                return await SaveProfileOptionsAsync(command.Op, args).ConfigureAwait(false);

            case IpcContract.OpSetServicesPort:
                await EnsureInitAsync().ConfigureAwait(false);
                var servicesAck = await ConfigServicePortCommands.SetAsync(_store, args, args.Count > 0 && _configs.ContainsKey(args[0])).ConfigureAwait(false);
                await RefreshTransportsAsync().ConfigureAwait(false);
                PushSnapshot();
                return servicesAck;

            case IpcContract.OpSetSignal:
                return await SetSignalAsync(args).ConfigureAwait(false);

            case IpcContract.OpSetHoldTraffic:
                return await SetHoldTrafficAsync(args).ConfigureAwait(false);

            case IpcContract.OpSetConfigVpnDns:
                return await SetConfigVpnDnsAsync(args).ConfigureAwait(false);

            case IpcContract.OpSetGeo:
                return await SetGeoAsync(args);

            // The tunnel here resolves names through its own trap and routes by list, so neither of these
            // reaches the session: the setting would be stored and never applied.
            case IpcContract.OpSetConfigDns:
            case IpcContract.OpSetConfigExclusions:
                return new IpcAck(false, IpcMessage.Key("Android_PerConfigResolverUnsupported"));

            case IpcContract.OpListProcesses:
                return ListProcesses();

            case IpcContract.OpCollectDiagnostics:
                return await CollectDiagnosticsAsync();

            case IpcContract.OpCheckUpdate:
                return await _updater.CheckAsync(args.Count > 0 && args[0] == "silent", CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpDownloadUpdate:
            {
                var version = args.Count > 0 ? args[0] : null;
                var started = _updater.StartDownload(version, CancellationToken.None);
                PushSnapshot();
                return started;
            }

            case IpcContract.OpCancelUpdateDownload:
                return _updater.Cancel();

            case IpcContract.OpApplyUpdate:
            {
                var version = args.Count > 0 ? args[0] : null;
                return await _updater.InstallAsync(version, CancellationToken.None).ConfigureAwait(false);
            }

            // The agent owns the download here, so a client report changes nothing.
            case IpcContract.OpReportUpdateDownload:
                return Ok();

            case IpcContract.OpReadLog:
                return await ReadLogAsync(args);

            case IpcContract.OpClearLog:
                return await ClearLogAsync(args);

            case IpcContract.OpExportLog:
                return await ExportLogAsync(args);

            case IpcContract.OpSetSetting:
                return SetSetting(args);

            case IpcContract.OpLogClient:
                return LogClient(args);

            case IpcContract.OpGetRuntimeConfig:
                return await GetRuntimeConfigAsync();

            case IpcContract.OpGetSessions:
                return await GetSessionsAsync();

            case IpcContract.OpKnownHosts:
                return await KnownHostsAsync(CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpCheckChannel:
                return await CheckChannelAsync(args, CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpLinkNow:
                return LookAtLink();

            case IpcContract.OpWatchLink:
                return WatchLink(args);

            case IpcContract.OpProbeServers:
                return await ProbeServersAsync(CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpCheckServers:
                return await CheckServersAsync(CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpCheckTarget:
                return await CheckTargetAsync(args, CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpProbeTarget:
                return await ProbeTargetAsync(args, CancellationToken.None).ConfigureAwait(false);

            case IpcContract.OpServerOffer when args.Count > 0:
                await EnsureInitAsync().ConfigureAwait(false);
                return await _offers.RoutesAsync(args, OfferChangedAsync, RefreshSubscriptionAsync, CancellationToken.None,
                    name => _configs.GetValueOrDefault(name)).ConfigureAwait(false);

            case IpcContract.OpServerOffer:
                return await ServerOfferAsync().ConfigureAwait(false);

            case IpcContract.OpAskServers:
                await EnsureInitAsync().ConfigureAwait(false);
                return await RefreshProxyCatalogAsync(args).ConfigureAwait(false);

            case IpcContract.OpExportBundle:
                return await ExportBundleAsync(args);

            case IpcContract.OpImportBundle:
                return await AskNewServersAsync(await ImportBundleAsync(args)).ConfigureAwait(false);

            case IpcContract.OpOpenVpnSettings:
                return OpenVpnSettings();

            default:
                _log.Warn("agent", $"command '{command.Op}' is not wired in the Android agent");
                return new IpcAck(false, IpcMessage.Key("Android_OpNotWired", command.Op));
        }
    }

    private async Task<IpcAck> SetConnectionAsync(
        string desired,
        string? target = null,
        bool keepSelection = false)
    {
        Interlocked.Increment(ref _connectionVersion);
        Interlocked.Exchange(ref _awaitingBackup, null);
        if (desired == "disconnect")
        {
            _connectionPreparation.Cancel();
            ReleasePreparationTun();
            return await ChangeConnectionAsync(desired, CancellationToken.None, keepSelection: keepSelection).ConfigureAwait(false);
        }

        if (desired != "connect")
        {
            return new IpcAck(false, $"unknown connection state: {desired}");
        }

        var attempt = _connectionPreparation.Begin(_geoChecks.Token);
        try
        {
            return await ChangeConnectionAsync(desired, attempt.Token, target).ConfigureAwait(false);
        }
        catch (System.OperationCanceledException) when (attempt.IsCancellationRequested)
        {
            return new IpcAck(true, "cancelled");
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
        bool keepSelection = false)
    {
        if (desired == "disconnect")
        {
            _dialWanted = false;
            _raiseOwed = false;
            _retryPathIssue = DialPathIssue.None;
            _watch.Dropped();
            Save();
            _log.Info("agent", "disconnect requested");
            if (!keepSelection && (_boundTarget ?? _selectedTarget) is { } stopped)
            {
                var stoppedChoices = VpnNodeSelections.For(_store);
                stoppedChoices.Clear(stopped);
            }

            _activeVpnNode = null;
            VpnBridge.ClearRequest();
            // Stops through a broadcast: a head in the background is barred from starting the service.
            if (VpnBridge.IsRunning(Application.Context))
            {
                var stage = VpnBridge.ReadStage();
                if (stage?.Stage is VpnStage.Disconnected or VpnStage.Failed)
                {
                    VpnBridge.RequestStop(Application.Context);
                    OnVpnStateChanged(VpnStage.Disconnected, null);
                }
                else
                {
                    _active = false;
                    _boundTarget ??= stage?.Detail ?? _selectedTarget;
                    _boundStatus = ConnectionStatus.Disconnecting;
                    VpnBridge.RequestStop(Application.Context);
                    PushSnapshot();
                }
            }
            else
            {
                OnVpnStateChanged(VpnStage.Disconnected, null);
            }

            return Ok();
        }

        // Two different refusals: nothing to connect to, and a selection whose config is gone.
        if ((target ?? _selectedTarget) is not { Length: > 0 })
        {
            SetConnectFailure(nameof(ConnectFailureReason.NoTargetSelected), string.Empty);
            _log.Error("agent", "connect refused: no configuration selected");
            PushSnapshot();
            return new IpcAck(false, "nothing selected");
        }

        await EnsureInitAsync().WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var configName = target ?? _selectedTarget;
        if (configName is null)
        {
            return Fail();
        }

        var preparing = await NeedsPreparationTunAsync(configName, ct).ConfigureAwait(false);
        if (!preparing)
        {
            return await ConnectProfileAsync(configName, target, ct).ConfigureAwait(false);
        }

        var granted = await EnsureVpnPermissionAsync().WaitAsync(ct).ConfigureAwait(false);
        if (!granted)
        {
            SetConnectFailure(nameof(ConnectFailureReason.PermissionDenied), string.Empty);
            PushSnapshot();
            return new IpcAck(false, "vpn permission denied");
        }

        var profile = await PreparationProfileAsync(configName, ct).ConfigureAwait(false);
        var tun = await RoutePreparationService.OpenAsync(profile, ct).ConfigureAwait(false);
        if (tun is null)
        {
            SetConnectFailure(nameof(ConnectFailureReason.ServerRoutesUnavailable), string.Empty);
            PushSnapshot();
            var unavailable = IpcMessage.Key(OfferedRoutes.Unavailable);
            return new IpcAck(false, unavailable);
        }

        var started = false;
        PreparedTunnel? InstallGuard()
        {
            Volatile.Write(ref _awaitingRoutes, tun);
            return Interlocked.Exchange(ref _preparationTun, tun);
        }

        try
        {
            var previous = _connectionPreparation.Start(ct, InstallGuard);
            ClosePreparationTun(previous);
        }
        catch (System.OperationCanceledException)
        {
            ClosePreparationTun(tun);
            throw;
        }

        try
        {
            ct.ThrowIfCancellationRequested();
            var result = await ConnectProfileAsync(configName, target, ct).ConfigureAwait(false);
            started = result.Ok;
            return result;
        }
        finally
        {
            Interlocked.CompareExchange(ref _awaitingRoutes, null, tun);
            if (!started)
            {
                ReleasePreparationTun(tun);
            }
        }
    }

    private async Task<PreparationProfile> PreparationProfileAsync(string name, CancellationToken ct)
    {
        var text = _configs.GetValueOrDefault(name, string.Empty);
        var transport = _transports.GetValueOrDefault(name);
        var preference = await _store.GetConfigDnsAsync(name, ct).ConfigureAwait(false);
        var offer = _offered.GetValueOrDefault(name) ?? ServerOffer.None;
        var settings = ClientProfileSettings.Resolve(name, text, transport, preference, offer);
        var xray = XrayClientProfile.IsConfig(text);
        var dnsLocked = settings.Locked.HasFlag(ProfileChoice.Dns);
        var plan = offer.Routes is { State: "ready" }
            ? ServerRoutePlan.Resolve(offer, settings.Transport, xray, dnsLocked: dnsLocked)
            : null;
        var chosen = plan?.ApplyDns(settings.Dns) ?? settings.Dns;
        var servers = offer.Dns();
        var configured = WgConfigEditor.GetDns(text);
        var beside = Beside(true);
        var dns = VpnDns.Pick(chosen, servers, configured, beside);
        return PreparationProfile.Create(name, text, settings.Transport, dns);
    }

    private async Task<bool> NeedsPreparationTunAsync(string name, CancellationToken ct)
    {
        if (_active && VpnBridge.IsRunning(Application.Context))
        {
            return false;
        }

        var text = _configs.GetValueOrDefault(name);
        return await _offers.NeedsRouteHoldAsync(name, text, ct).ConfigureAwait(false);
    }

    private void ReleasePreparationTun(PreparedTunnel? expected = null)
    {
        var held = expected is null
            ? Interlocked.Exchange(ref _preparationTun, null)
            : Interlocked.CompareExchange(ref _preparationTun, null, expected);
        if (held is not null && (expected is null || ReferenceEquals(expected, held)))
        {
            Interlocked.CompareExchange(ref _awaitingRoutes, null, held);
            ClosePreparationTun(held);
        }
    }

    private void ClosePreparationTun(PreparedTunnel? tun)
    {
        if (tun is null)
        {
            return;
        }

        // Leave the Binder alive for pending transactions.
        try
        {
            tun.Close();
        }
        catch (Java.IO.IOException ex)
        {
            _log.Error("agent", "route preparation close failed", ex);
        }
    }

    private async Task<IpcAck> ConnectProfileAsync(
        string configName,
        string? target,
        CancellationToken ct)
    {
        if (!await _offers.WaitForImportAsync(configName, ct).ConfigureAwait(false))
        {
            SetConnectFailure(nameof(ConnectFailureReason.ServerRoutesUnavailable), string.Empty);
            PushSnapshot();
            var message = IpcMessage.Key(OfferedRoutes.Unavailable);
            return new IpcAck(false, message);
        }

        using var claimed = TryClaimConfigNames([configName], out var busy);
        if (claimed is null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", busy ?? configName));
        }

        if (claimed.Read(configName) is not { } configText)
        {
            SetConnectFailure(nameof(ConnectFailureReason.ConfigMissing), configName);
            _log.Error("agent", $"connect refused: configuration '{configName}' is gone");
            PushSnapshot();
            return new IpcAck(false, $"configuration '{configName}' not found");
        }

        var isXray = XrayClientProfile.IsConfig(configText);
        if (isXray && !AndroidXrayEngine.Available)
        {
            return ProfileImport.XrayImportRefusal();
        }

        var granted = await EnsureVpnPermissionAsync().WaitAsync(ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!granted)
        {
            SetConnectFailure(nameof(ConnectFailureReason.PermissionDenied), string.Empty);
            _log.Warn("agent", "connect refused: vpn permission denied");
            PushSnapshot();
            return new IpcAck(false, "vpn permission denied");
        }

        if (target is null && _selectedTarget != configName)
        {
            return Fail();
        }

        // A tunnel connected on another configuration stays until the server of this one answers.
        var live = _active && VpnBridge.IsRunning(Application.Context);
        var beforeTarget = _boundTarget;
        var beforeStatus = _boundStatus;
        var beforeDialWanted = _dialWanted;
        var standing = SwitchGuard.Standing(live, _boundStatus, _boundTarget, configName);
        var restart = _restartRequired;
        _raiseOwed = false;
        ClearConnectFailure();
        _retryAttempt = 0;
        _retryPathIssue = DialPathIssue.None;
        _restartRequired = false;
        _dialWanted = true;
        _watch.Asked(live);
        Save();
        // Reports the connecting stage from the request: the tunnel process speaks only once it is up, and until
        // then a snapshot would pull the card back to disconnected.
        _active = true;
        _boundStatus = ConnectionStatus.Connecting;
        _boundTarget = configName;
        PushSnapshot();

        // The server is asked what it offers before the plan and the tunnel take its word.
        var offer = ServerOffer.None;
        try
        {
            offer = await _offers.BeforeConnectAsync(configName, configText, OfferChangedAsync, ct).ConfigureAwait(false);
        }
        catch (InvalidOperationException ex) when (ex.Message == OfferedRoutes.Unavailable)
        {
            _log.Error("agent", "server routes unavailable", ex);
            _active = live;
            _boundTarget = live ? beforeTarget : configName;
            _boundStatus = live ? beforeStatus : ConnectionStatus.Failed;
            _dialWanted = live && beforeDialWanted;
            _restartRequired = restart;
            SetConnectFailure(nameof(ConnectFailureReason.ServerRoutesUnavailable), string.Empty);
            Save();
            PushSnapshot();
            var message = IpcMessage.Key(OfferedRoutes.Unavailable);
            return new IpcAck(false, message);
        }
        ct.ThrowIfCancellationRequested();
        await RefreshOffersAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        var candidates = isXray ? null : await ProxyCandidatesAsync(configName, ct).ConfigureAwait(false);
        var selectedProxy = isXray ? (Proxy: (ResolvedTransportProxy?)null, Fault: "") :
            candidates is null ? await SelectedProxyAsync(configName).ConfigureAwait(false)
                : (Proxy: candidates.FirstOrDefault(), Fault: candidates.Count == 0 ? "proxy-missing" : "");
        ct.ThrowIfCancellationRequested();
        if (selectedProxy.Fault.Length > 0)
        {
            _active = live;
            _boundTarget = live ? beforeTarget : configName;
            _boundStatus = live ? beforeStatus : ConnectionStatus.Failed;
            _dialWanted = live && beforeDialWanted;
            _restartRequired = restart;
            SetConnectFailure(TransportProxyProbes.FailureReason(selectedProxy.Fault).ToString(), selectedProxy.Fault);
            Save();
            PushSnapshot();
            return new IpcAck(false, IpcMessage.Key("Proxies_RequestFailed"));
        }

        // A list the server put in use joins the plan of this connect, and the lists it handed out show at once.
        if (await TakeStorePickAsync().ConfigureAwait(false))
        {
            _restartRequired = false;
        }

        ct.ThrowIfCancellationRequested();
        await KeepServerListsAsync(configName).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (!isXray && standing is not null && candidates is null
            && SwitchGuard.Keeps(await AskedAsync(configName, configText, selectedProxy.Proxy, ct).ConfigureAwait(false)))
        {
            return Kept(configName, standing, restart);
        }

        var preference = await _store.GetConfigDnsAsync(configName, ct).ConfigureAwait(false);
        var localTransport = _transports.GetValueOrDefault(configName);
        var applied = ClientProfileSettings.Resolve(configName, configText, localTransport, preference, offer);
        var dnsLocked = applied.Locked.HasFlag(ProfileChoice.Dns);
        var serverPlan = ServerRoutePlan.Resolve(offer, applied.Transport, isXray, dnsLocked: dnsLocked);
        var useRouter = RouterEnabled(configName);

        // Правила разворачиваются в пуле: агент живёт в процессе UI, и план большого списка держит поток.
        var planStarted = System.Environment.TickCount64;
        var session = serverPlan is { UseRoutes: true }
            ? (Mode: "off", Packages: Array.Empty<string>(), Bypass: Array.Empty<string>(), Rebuilt: true)
            : await Task.Run(() => RaiseSessionPlanAsync(useRouter, isXray), ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        _log.Info("agent", $"connect requested: config '{configName}', app rules {AppRulesLine(session.Mode, session.Packages.Length, AttributedNow())}"
            + $"{BypassLine(session.Bypass.Length)}, plan {(session.Rebuilt ? "ready" : "unchanged")} in {System.Environment.TickCount64 - planStarted} ms");
        var words = await NoticeWordsAsync().ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        _downNotice = DownKey(configName, words);
        var linked = !isXray && selectedProxy.Proxy is null && candidates is null
            ? await LinkedVpn.ExportAsync(_store, configName, configText, ct).ConfigureAwait(false)
            : null;
        var front = selectedProxy.Proxy?.Record.Proxy.Transport == "websocket" ? WsEndpoint.From(selectedProxy.Proxy) : (WsEndpoint?)null;
        var chosenDns = serverPlan?.ApplyDns(applied.Dns) ?? applied.Dns;
        var offeredDns = offer.Dns();
        var configuredDns = WgConfigEditor.GetDns(configText);
        var beside = Beside(true);
        var dns = VpnDns.Pick(chosenDns, offeredDns, configuredDns, beside);
        ct.ThrowIfCancellationRequested();
        if ((target is null && _selectedTarget != configName) || claimed.Read(configName) != configText)
        {
            if (_boundTarget == configName && _boundStatus == ConnectionStatus.Connecting)
            {
                _active = live;
                _boundTarget = live ? beforeTarget : null;
                _boundStatus = live ? beforeStatus : ConnectionStatus.Disconnected;
                _dialWanted = live && beforeDialWanted;
                _restartRequired = restart;
                Save();
                PushSnapshot();
            }

            return Fail();
        }

        var appMode = session.Mode == "off" ? null : session.Mode;
        var packages = appMode is null ? null : session.Packages;
        var engineLog = EngineLogLevel(_logLevel);
        var ipv6 = Ipv6Plan.Enabled(applied.Transport, configText);
        var allowSignal = applied.Transport?.AllowSignal != false;
        var signal = TunnelSignal.Of(offer, configText, ipv6, allowSignal);
        var bases = _geoSources.Select(source => source.Url).Append(LinkCause.UpdateBase).ToArray();
        var prepared = appMode is null && session.Bypass.Length == 0 ? Volatile.Read(ref _awaitingRoutes) : null;
        if (prepared is not null && !isXray && serverPlan is not { UseRoutes: true } && VpnBridge.ReadPlan().HasDomains)
        {
            prepared = null;
        }

        if (prepared is not null)
        {
            var effective = PreparationProfile.Create(configName, configText, applied.Transport, dns, prepared.Profile.LinkSize);
            if (!prepared.Profile.Matches(effective))
            {
                _active = live;
                _boundTarget = live ? beforeTarget : configName;
                _boundStatus = live ? beforeStatus : ConnectionStatus.Failed;
                _dialWanted = live && beforeDialWanted;
                _restartRequired = restart;
                SetConnectFailure(nameof(ConnectFailureReason.ServerRoutesUnavailable), string.Empty);
                Save();
                PushSnapshot();
                var unavailable = IpcMessage.Key(OfferedRoutes.Unavailable);
                return new IpcAck(false, unavailable);
            }
        }

        var choices = VpnNodeSelections.For(_store);
        var vpnSelection = choices.Get(configName);
        var started = _connectionPreparation.Start(ct, () => StartService(GeoVpnService.ActionConnect, configText,
            configName, appMode, packages, applied.Transport, front, foreground: true, engineLog, _directTcp,
            _excludeRoutes, session.Bypass, _localInTunnel, words, signal, bases, dns, selectedProxy: selectedProxy.Proxy,
            proxyCandidates: candidates, linked: linked, preference: preference, proxyFault: selectedProxy.Fault,
            serverPlan: serverPlan, prepared: prepared, vpnSelection: vpnSelection));
        if (!started.Started)
        {
            if (started.Restored && _boundTarget == configName && _boundStatus == ConnectionStatus.Connecting)
            {
                _active = live;
                _boundTarget = live ? beforeTarget : null;
                _boundStatus = live ? beforeStatus : ConnectionStatus.Failed;
                _dialWanted = beforeDialWanted;
                _restartRequired = restart;
            }

            TakeTunnelStage();
            SyncTunnelState();
            SetConnectFailure(nameof(ConnectFailureReason.ServiceStartFailed), configName);
            Save();
            PushSnapshot();
            return new IpcAck(false, IpcMessage.Key("Proxies_RequestFailed"));
        }

        if (beforeTarget is not null && beforeTarget != configName)
        {
            choices.Clear(beforeTarget);
        }

        return new IpcAck(true, "connecting");
    }

    // Hands the server of a configuration to the tunnel, which dials it past itself, and waits for its word; a
    // tunnel that says nothing leaves the verdict unknown.
    private async Task<string> AskedAsync(string name, string text, ResolvedTransportProxy? selectedProxy, CancellationToken ct = default)
    {
        var front = selectedProxy?.Record.Proxy.Transport == "websocket" ? WsEndpoint.From(selectedProxy) : (WsEndpoint?)null;
        var request = new SwitchRequest(text, name, front?.Address(), front?.Port ?? 0, front?.Offered ?? false,
            EngineLogLevel(_logLevel), selectedProxy);
        var timeout = TimeSpan.FromMilliseconds(SwitchWaitMs);
        var verdict = await VpnBridge.SendCommandAsync(Application.Context, VpnBridge.ActionSwitch, request, timeout, ct)
            .ConfigureAwait(false);
        return verdict?.Trim() ?? SwitchVerdict.Unknown;
    }

    // Puts the head back on the configuration the tunnel stands on: the server of the one asked for kept silent.
    private IpcAck Kept(string asked, string standing, bool restart)
    {
        _log.Warn("agent", $"connect refused: the server of '{asked}' did not answer, so the tunnel stays on '{standing}'");
        if (string.Equals(_selectedTarget, asked, StringComparison.Ordinal))
        {
            Journal(SwitchLog.Config(asked, standing));
            SelectTarget(standing);
        }

        _boundStatus = ConnectionStatus.Connected;
        _boundTarget = standing;
        _restartRequired = restart;
        SetConnectFailure(nameof(ConnectFailureReason.SwitchNoHandshake), asked);
        Save();
        PushSnapshot();
        _ = RetellAsync();
        return new IpcAck(false, $"the server of '{asked}' did not answer; '{standing}' stays connected");
    }

    // Tells the snapshot once more, after the window has taken the refusal of its command.
    private async Task RetellAsync()
    {
        await Task.Delay(RetellMs).ConfigureAwait(false);
        PushSnapshot();
    }

    private static async Task<bool> EnsureVpnPermissionAsync()
    {
        var prepare = VpnService.Prepare(Application.Context);
        if (prepare is null)
        {
            return true;
        }

        var activity = MainActivity.Current;
        return activity is not null && await activity.RequestVpnPermissionAsync(prepare);
    }

    // Движок пишет каждое своё решение через JNI: на диагностическом уровне это заметная доля времени пакета.
    private static int EngineLogLevel(string level)
    {
        return level switch
        {
            "none" => 0,
            "trace" or "debug" => 2,
            _ => 1,
        };
    }

    private static (bool Started, bool Restored) StartService(
        string action,
        string? config,
        string? name,
        string? appMode,
        string[]? appPkgs,
        ConfigTransport? transport,
        WsEndpoint? front,
        bool foreground,
        int engineLog = 1,
        bool directTcp = true,
        bool excludeRoutes = false,
        string[]? bypassPkgs = null,
        bool localInTunnel = false,
        NoticeWords? notice = null,
        SignalPlace? signal = null,
        string[]? bases = null,
        VpnDnsPick? vpnDns = null,
        ResolvedTransportProxy? selectedProxy = null,
        IReadOnlyList<ResolvedTransportProxy>? proxyCandidates = null,
        LinkedVpnPlan? linked = null,
        ConfigDns? preference = null,
        string proxyFault = "",
        ServerRoutePlan? serverPlan = null,
        PreparedTunnel? prepared = null,
        VpnNodeSelection? vpnSelection = null)
    {
        var context = Application.Context;
        var intent = new Intent(context, typeof(GeoVpnService));
        intent.SetAction(action);
        if (config is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraConfig, config);
        }

        if (name is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraName, name);
        }

        if (appMode is not null && appPkgs is { Length: > 0 })
        {
            intent.PutExtra(GeoVpnService.ExtraAppMode, appMode);
            intent.PutExtra(GeoVpnService.ExtraAppList, appPkgs);
        }

        if (bypassPkgs is { Length: > 0 })
        {
            intent.PutExtra(GeoVpnService.ExtraBypassApps, bypassPkgs);
        }

        intent.PutExtra(GeoVpnService.ExtraEngineLog, engineLog);
        intent.PutExtra(GeoVpnService.ExtraDirectTcp, directTcp);
        intent.PutExtra(GeoVpnService.ExtraExcludeRoutes, excludeRoutes);
        intent.PutExtra(GeoVpnService.ExtraLocalInTunnel, localInTunnel);
        if (notice is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraNotice, JsonSerializer.Serialize(notice));
        }

        if (signal is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraSignalPort, signal.Port);
            intent.PutExtra(GeoVpnService.ExtraSignalFrom, [.. signal.Sources]);
            intent.PutExtra(GeoVpnService.ExtraAllowSignalDisconnect, signal.AllowDisconnect);
        }

        if (bases is { Length: > 0 })
        {
            intent.PutExtra(GeoVpnService.ExtraBases, bases);
        }

        if (vpnDns is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraVpnDns, [.. vpnDns.Servers]);
            intent.PutExtra(GeoVpnService.ExtraVpnDnsNetwork, vpnDns.Network);
        }

        intent.PutExtra(GeoVpnService.ExtraIpv6, Ipv6Plan.Enabled(transport, config ?? string.Empty));
        if (transport is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraMtu, transport.Mtu);
            intent.PutExtra(GeoVpnService.ExtraMtuMode, (int)transport.MtuMode);
            intent.PutExtra(GeoVpnService.ExtraHoldTraffic, transport.HoldTraffic);
        }

        if (selectedProxy is not null)
        {
            intent.PutExtra(GeoVpnService.ExtraTransportProxy, JsonSerializer.Serialize(selectedProxy));
        }

        if (front is { } carried)
        {
            intent.PutExtra(GeoVpnService.ExtraWsHost, carried.Address());
            intent.PutExtra(GeoVpnService.ExtraWsPort, carried.Port);
            intent.PutExtra(GeoVpnService.ExtraWsOffered, carried.Offered);
        }

        var isXray = XrayClientProfile.IsConfig(config);
        var xraySettings = isXray ? XrayTunSettings.Resolve(transport) : null;
        var requested = new VpnRequest(config ?? string.Empty, name ?? "AmneziaGeo",
            appMode is not null && appPkgs is { Length: > 0 } ? appMode : null,
            appMode is not null && appPkgs is { Length: > 0 } ? appPkgs : null,
            xraySettings?.Mtu ?? transport?.Mtu ?? 0,
            xraySettings?.Ipv6 ?? Ipv6Plan.Enabled(transport, config ?? string.Empty), front?.Address(), front?.Port ?? 0,
            engineLog, transport is null ? 0 : (int)transport.MtuMode, directTcp, excludeRoutes,
            bypassPkgs is { Length: > 0 } ? bypassPkgs : null, localInTunnel, front?.Offered ?? false,
            notice, signal?.Port ?? 0, signal is null ? null : [.. signal.Sources],
            bases is { Length: > 0 } ? bases : null, transport?.HoldTraffic ?? true,
            vpnDns is null ? null : [.. vpnDns.Servers], vpnDns?.Network ?? false, selectedProxy, TransportProxyFault: proxyFault, ProxyCandidates: proxyCandidates,
            AllowSignalDisconnect: signal?.AllowDisconnect ?? true, Linked: linked, LinkedDns: preference,
            LinkedIpv6: Ipv6Modes.Of(transport), XrayOptions: transport?.XrayTun, ServerPlan: serverPlan,
            VpnSelection: vpnSelection);
        var staged = VpnBridge.TryStageRequest(requested);
        if (staged.Request is not { } wanted)
        {
            return (false, staged.Restored);
        }

        intent.PutExtra(GeoVpnService.ExtraSessionId, wanted.SessionId);
        try
        {
            prepared?.Attach(intent);
            if (foreground && Build.VERSION.SdkInt >= BuildVersionCodes.O)
            {
                context.StartForegroundService(intent);
            }
            else
            {
                context.StartService(intent);
            }

            return (true, false);
        }
        catch (Exception ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Warn("AndroidAgent", error, "dispatching the wanted session failed");
            return (false, VpnBridge.TryRestoreStagedRequest(wanted.SessionId, staged.Previous));
        }
    }

    // The words of the tunnel notification in the language the window is set to, with the routing list in use.
    private async Task<NoticeWords> NoticeWordsAsync()
    {
        var language = UiPreferences.Load().Language;
        var target = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
        var takes = target is not { Length: > 0 } name
            || EffectiveTransport(name)?.UseRouting != false;
        var list = takes ? await ListNameAsync(_routingChoices.For(target)).ConfigureAwait(false) ?? string.Empty : string.Empty;
        var lists = takes && (list.Length > 0 || await AnyListAsync().ConfigureAwait(false));
        return new NoticeWords(
            Loc.GetIn(language, "Status_Connected"),
            Loc.GetIn(language, "Status_Connecting"),
            Loc.GetIn(language, "Notice_Attempt"),
            Loc.GetIn(language, "Status_Disconnected"),
            Loc.GetIn(language, "Notice_Stopped"),
            Loc.GetIn(language, "Notice_SpeedMbit"),
            Loc.GetIn(language, "Notice_SpeedKbit"),
            Loc.GetIn(language, "Notice_Routing"),
            Loc.GetIn(language, "Notice_RoutingOff"),
            Loc.GetIn(language, "Notice_Disconnect"),
            Loc.GetIn(language, "Notice_Connect"),
            Loc.GetIn(language, "Notice_StoppedChannel"),
            Loc.CultureOf(language).Name,
            list,
            lists,
            _tunnelNotice == TunnelNoticeModes.Brief);
    }

    // Whether there is a routing list at all.
    private async Task<bool> AnyListAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        return (await _store.ListRoutingListsAsync().ConfigureAwait(false)).Count > 0;
    }

    // What the notification of a tunnel taken down says of a configuration and its words.
    private static string DownKey(string name, NoticeWords words) =>
        string.Join('\n', name, words.List, words.Lists ? "1" : "0", words.Culture);

    // Keeps the notification a tunnel that is down left on the shade true to the configuration and the list chosen
    // now, or takes it off when the notification is brief; a tunnel whose process is gone and which is to be raised
    // again shows as connecting.
    private async Task RetellDownAsync()
    {
        try
        {
            var context = Application.Context;
            if (_active || _selectedTarget is not { Length: > 0 } name || !TunnelNotices.Shown(context, TunnelNotices.TunnelId))
            {
                return;
            }

            var words = await NoticeWordsAsync().ConfigureAwait(false);
            var owed = _raiseOwed;
            if (words.Brief && !owed)
            {
                TunnelNotices.Cancel(context, TunnelNotices.TunnelId);
                return;
            }

            var key = DownKey(name, words) + (owed ? "|raise" : string.Empty);
            if (_active || string.Equals(key, _downNotice, StringComparison.Ordinal))
            {
                return;
            }

            _downNotice = key;
            TunnelNotices.Post(context, TunnelNotices.TunnelId, TunnelNotices.Compose(context, words, name,
                owed ? NoticeStage.Connecting : NoticeStage.Disconnected, 0, 0, 0, Java.Lang.JavaSystem.CurrentTimeMillis()));
        }
        catch (Exception ex)
        {
            _log.Warn("agent", "the notification of the tunnel was not brought up to date: " + ex);
        }
    }

    // Hands a running tunnel the words of its notification again.
    private async Task RetellRunningAsync()
    {
        try
        {
            var context = Application.Context;
            if (!VpnBridge.IsRunning(context))
            {
                return;
            }

            var words = await NoticeWordsAsync().ConfigureAwait(false);
            VpnBridge.RequestNotice(context, JsonSerializer.Serialize(words));
        }
        catch (Exception ex)
        {
            _log.Warn("agent", "the words of the notification were not handed to the tunnel: " + ex);
        }
    }

    // Takes the stage the running tunnel wrote last, so the first snapshot shows what runs.
    private void TakeTunnelStage()
    {
        if (VpnBridge.ReadStage() is not { } told)
        {
            return;
        }

        if (told.Stage == VpnStage.Failed && Enum.TryParse<ConnectFailureReason>(told.Detail, out var cause)
            && AdmissionFailure.IsDenied(cause))
        {
            SetConnectFailure(told.Detail, string.Empty);
            _dialWanted = false;
            return;
        }

        if (!VpnBridge.IsRunning(Application.Context) || told.Stage is not (VpnStage.Connecting or VpnStage.Connected))
        {
            return;
        }

        _active = true;
        _watch.Heard();
        _boundStatus = told.Stage == VpnStage.Connected ? ConnectionStatus.Connected : ConnectionStatus.Connecting;
        _boundTarget = told.Detail.Length > 0 ? told.Detail : null;
        RestoreVpnNode();
        RestoreRestartRequirement();
        global::Android.Util.Log.Info("AndroidAgent", $"the head comes up on the stage the tunnel wrote: {told.Stage} {_boundTarget}");
    }

    // Reads what is running: the tunnel lives in another process and can be gone without a word, so the window
    // asks again whenever it comes up.
    private void SyncTunnelState()
    {
        if (_disposed)
        {
            return;
        }

        var running = VpnBridge.IsRunning(Application.Context);
        if (ReconcileDisconnect(running))
        {
            return;
        }

        if (running)
        {
            VpnBridge.RequestState(Application.Context, MainActivity.Shown);
            return;
        }

        if (LookAtTunnel() || _boundStatus == ConnectionStatus.Connecting)
        {
            return;
        }

        if (_active)
        {
            OnVpnStateChanged(VpnStage.Disconnected, null);
            return;
        }

        if (_watch.Due(_active, StillWanted(), System.Environment.TickCount64))
        {
            _log.Note("agent", "the window is back on the screen; the session that went with the tunnel process is raised again");
            ResumeRunning();
        }
    }

    // Resumes the durable session after its process exits.
    private void ResumeRunning()
    {
        if (_disposed || !_dialWanted || VpnBridge.ReadRequest() is not { } request)
        {
            return;
        }

        _raiseOwed = false;
        _watch.Asked(false);
        _active = true;
        _boundStatus = ConnectionStatus.Connecting;
        _boundTarget = request.Name;
        PushSnapshot();
        var context = Application.Context;
        var intent = new Intent(context, typeof(GeoVpnService));
        if (Build.VERSION.SdkInt >= BuildVersionCodes.O)
        {
            context.StartForegroundService(intent);
        }
        else
        {
            context.StartService(intent);
        }
    }

    private void WatchTick(int generation)
    {
        lock (_tickGate)
        {
            if (!_watchScheduled || generation != _watchGeneration)
            {
                return;
            }

            _watchScheduled = false;
        }

        if (WatchesTunnel)
        {
            LookAtTunnel();
            ScheduleTunnelWatch();
        }
    }

    private bool WatchesTunnel => _started && !_disposed
        && (_active || _boundStatus == ConnectionStatus.Disconnecting);

    private void PaceWatch(bool shown)
    {
        ScheduleTunnelWatch(reset: true);
        if (WatchesTunnel)
        {
            VpnBridge.RequestState(Application.Context, shown);
        }
    }

    private void ScheduleTunnelWatch(bool reset = false)
    {
        lock (_tickGate)
        {
            var watches = WatchesTunnel;
            if (!reset && _watchScheduled == watches)
            {
                return;
            }

            _ticks.RemoveCallbacksAndMessages(null);
            var generation = ++_watchGeneration;
            _watchScheduled = watches;
            if (watches)
            {
                var delay = HeadPace.WatchMs(MainActivity.Shown);
                _ticks.PostDelayed(() => WatchTick(generation), delay);
            }
        }
    }

    /// <summary>
    /// Собирает снимок заново, если показание связи в него не попало или включён прокси.
    /// </summary>
    public void CatchUp()
    {
        if (_linkUntold || _proxyOptions.Enabled)
        {
            PushSnapshot();
        }
    }

    private IpcAck WatchLink(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return Fail();
        }

        var name = MainActivity.Shown && _active && _boundTarget is { } bound
            && args.Skip(1).Contains(bound, StringComparer.Ordinal) ? bound : null;
        VpnBridge.RequestWatch(Application.Context, args[0], name);
        return Ok();
    }

    private IpcAck LookAtLink()
    {
        if (!_active || _boundTarget is not { Length: > 0 } name)
        {
            return new IpcAck(true, string.Empty);
        }

        return new IpcAck(true, _linkNow.ToRow(name));
    }

    // Собирает снимок по показанию связи; без окна на экране делает это редко.
    private void TellLink()
    {
        var now = System.Environment.TickCount64;
        if (!HeadPace.TellsLink(MainActivity.Shown, now, _linkToldAt))
        {
            _linkUntold = true;
            return;
        }

        _linkToldAt = now;
        PushSnapshot();
    }

    private bool ReconcileDisconnect(bool running)
    {
        if (_boundStatus != ConnectionStatus.Disconnecting)
        {
            return false;
        }

        if (running && VpnBridge.ReadStage() is not { Stage: VpnStage.Disconnected or VpnStage.Failed })
        {
            return false;
        }

        OnVpnStateChanged(VpnStage.Disconnected, null);
        return true;
    }

    // Restores the VPN state after the tunnel process exits.
    private bool LookAtTunnel()
    {
        if (Volatile.Read(ref _awaitingRoutes) is not null)
        {
            return true;
        }

        var running = VpnBridge.IsRunning(Application.Context);
        if (ReconcileDisconnect(running))
        {
            return true;
        }

        var active = _active;
        var wanted = active && !running && StillWanted();
        var step = _watch.Look(active, running, wanted, MainActivity.Shown, System.Environment.TickCount64);
        if (step is not { } taken)
        {
            return false;
        }

        _log.Note("agent", GoneNote(taken));
        _raiseOwed = taken == TunnelGoneStep.Owed;
        OnVpnStateChanged(VpnStage.Disconnected, null);
        switch (taken)
        {
            case TunnelGoneStep.Raise:
                ResumeRunning();
                break;
            case TunnelGoneStep.GiveUp:
                SetConnectFailure(nameof(ConnectFailureReason.ServiceStartFailed), "the tunnel process keeps dying");
                PushSnapshot();
                break;
        }

        return true;
    }

    // Whether the session that stood is still asked for: nobody took it down and the tunnel did not close it itself.
    private bool StillWanted() =>
        _dialWanted && VpnBridge.HasRequest()
        && VpnBridge.ReadStage() is { Stage: VpnStage.Connecting or VpnStage.Connected };

    // The line of the journal about a session that went with its process.
    private static string GoneNote(TunnelGoneStep step) => step switch
    {
        TunnelGoneStep.Raise => "the tunnel process is gone; the session is raised again",
        TunnelGoneStep.Owed => "the tunnel process is gone while the window is off the screen; the guard of the tunnel raises the session, or the window once it is back",
        TunnelGoneStep.GiveUp => $"the tunnel process is gone for the {GoneRaises + 1}th time in {GoneWindowMs / 1000} s; the session is not raised again",
        _ => "the tunnel process is gone; nobody asked for the session any more",
    };

    // What a stage the tunnel told means for the head beyond the snapshot: a session taken down from the
    // notification is no longer wanted, and a failure told to a window on the screen needs no notification.
    private void Heard(VpnStage stage)
    {
        if (stage == VpnStage.Disconnected && _dialWanted && _boundStatus != ConnectionStatus.Connecting && !VpnBridge.HasRequest())
        {
            Interlocked.Increment(ref _connectionVersion);
            if ((_boundTarget ?? _selectedTarget) is { } previous)
            {
                var choices = VpnNodeSelections.For(_store);
                choices.Clear(previous);
            }

            _dialWanted = false;
            _watch.Dropped();
            Save();
        }

        if (stage == VpnStage.Failed && MainActivity.Shown)
        {
            TunnelNotices.Cancel(Application.Context, TunnelNotices.StoppedId);
        }

        _raiseOwed = false;
    }

    // Takes what the tunnel process reports: a stage change or a line for the routing log.
    private void OnVpnEvent(Intent intent)
    {
        if (_disposed)
        {
            return;
        }

        var note = intent.GetStringExtra(VpnBridge.ExtraNote);
        if (note is not null)
        {
            _log.Note(intent.GetStringExtra(VpnBridge.ExtraNoteSource) ?? "tunnel", note);
            return;
        }

        if (intent.GetStringExtra(VpnBridge.ExtraRoutingChanged) is { Length: > 0 } config)
        {
            if (string.Equals(config, _boundTarget, StringComparison.Ordinal))
            {
                _offers.WarmFresh(config, _configs.GetValueOrDefault(config), OfferChangedAsync, CancellationToken.None,
                    refreshed: () => FollowSignalAsync(config));
            }

            return;
        }

        var trace = intent.GetStringExtra(VpnBridge.ExtraTrace);
        if (trace is not null)
        {
            _log.Route(trace);
            return;
        }

        var handshake = intent.GetLongExtra(VpnBridge.ExtraHandshake, -1);
        if (handshake >= 0)
        {
            _handshakeUnix = handshake;
            _link = new LinkReading(
                intent.GetLongExtra(VpnBridge.ExtraRxBits, 0),
                intent.GetLongExtra(VpnBridge.ExtraTxBits, 0),
                intent.GetIntExtra(VpnBridge.ExtraChurn, 0),
                intent.GetIntExtra(VpnBridge.ExtraLoss, LinkHealth.LossUnknown),
                intent.GetIntExtra(VpnBridge.ExtraRtt, -1),
                intent.GetBooleanExtra(VpnBridge.ExtraChurning, false),
                intent.GetIntExtra(VpnBridge.ExtraLossStreak, 0),
                intent.GetIntExtra(VpnBridge.ExtraRekey, -1))
            {
                Now = VpnBridge.ReadNow(intent) ?? LinkNow.Unknown,
            };
            _linkNow = _link.Now;
            LogLink(_link);
            TellLink();
            return;
        }

        if (VpnBridge.ReadLinkSample(intent) is { } sample)
        {
            if (_active && sample.Config == _boundTarget)
            {
                _linkNow = sample.Now;
                LinkSampleReceived?.Invoke(sample);
            }

            return;
        }

        var stage = intent.GetIntExtra(VpnBridge.ExtraStage, -1);
        if (stage >= 0)
        {
            if ((VpnStage)stage is VpnStage.Connecting or VpnStage.Connected)
            {
                _watch.Heard();
            }

            _alwaysOn = intent.GetBooleanExtra(VpnBridge.ExtraAlwaysOn, false);
            _alwaysOnLockdown = intent.GetBooleanExtra(VpnBridge.ExtraLockdown, false);
            Heard((VpnStage)stage);
            OnVpnStateChanged((VpnStage)stage, intent.GetStringExtra(VpnBridge.ExtraDetail),
                intent.GetStringExtra(VpnBridge.ExtraReason), intent.GetIntExtra(VpnBridge.ExtraRetry, 0),
                ReadRetryPathIssue(intent));
        }
    }

    private static DialPathIssue ReadRetryPathIssue(Intent intent)
    {
        var issue = (DialPathIssue)intent.GetIntExtra(VpnBridge.ExtraRetryPathIssue, 0);
        return (issue is DialPathIssue.Server or DialPathIssue.Proxy)
            && intent.GetStringExtra(VpnBridge.ExtraRetryPathSession) is { Length: > 0 } sessionId
            && VpnBridge.ReadRequest()?.SessionId == sessionId
            ? issue : DialPathIssue.None;
    }

    private void OnVpnStateChanged(VpnStage stage, string? detail, string? reason = null, int retry = 0,
        DialPathIssue retryPathIssue = DialPathIssue.None)
    {
        if (stage is VpnStage.Connected or VpnStage.Failed or VpnStage.Disconnected)
        {
            ReleasePreparationTun();
        }

        if (stage is VpnStage.Connecting or VpnStage.Connected && !_dialWanted && !VpnBridge.HasRequest())
        {
            VpnBridge.RequestStop(Application.Context);
            return;
        }

        // The session name comes back from the tunnel, so a head that started after it still names what runs.
        var session = string.IsNullOrEmpty(detail) && stage != VpnStage.Connecting ? _selectedTarget : detail;
        var again = stage == VpnStage.Connecting && retry > _retryAttempt;
        _retryAttempt = stage == VpnStage.Connecting ? retry : 0;
        _retryPathIssue = stage == VpnStage.Connecting ? retryPathIssue : DialPathIssue.None;
        _vpnNodeFallback = stage == VpnStage.Connected && reason == VpnBridge.NodeFallback;
        switch (stage)
        {
            case VpnStage.Connecting:
                _active = true;
                _boundStatus = ConnectionStatus.Connecting;
                _boundTarget = session;
                RestoreVpnNode();
                break;
            case VpnStage.Connected:
                _active = true;
                var connected = _boundStatus != ConnectionStatus.Connected || _boundTarget != session;
                _boundStatus = ConnectionStatus.Connected;
                _boundTarget = session;
                RestoreVpnNode();
                if (connected)
                {
                    VpnBridge.RequestState(Application.Context, MainActivity.Shown);
                    FindAppsLater();
                    if (!string.IsNullOrEmpty(session) && Carries(session))
                    {
                        _offers.WarmFresh(session, _configs.GetValueOrDefault(session), OfferChangedAsync, CancellationToken.None,
                            refreshed: () => FollowSignalAsync(session));
                    }
                    else if (!string.IsNullOrEmpty(session))
                    {
                        OnVpnOfferReceived(session);
                    }
                }

                ClearConnectFailure();
                break;
            case VpnStage.Disconnected:
                _active = false;
                _restartRequired = false;
                _restartSessionId = string.Empty;
                _boundStatus = ConnectionStatus.Disconnected;
                _boundTarget = null;
                _handshakeUnix = 0;
                ResetLink();
                ResetAlwaysOn();
                ForgetKeptSwitch();
                break;
            case VpnStage.Failed:
                _active = false;
                _restartRequired = false;
                _restartSessionId = string.Empty;
                _boundStatus = ConnectionStatus.Disconnected;
                RestoreVpnNode();
                _boundTarget = null;
                _handshakeUnix = 0;
                ResetLink();
                ResetAlwaysOn();
                if (Enum.TryParse<ConnectFailureReason>(reason, out var cause) && AdmissionFailure.IsDenied(cause))
                {
                    _dialWanted = false;
                    Save();
                }

                SetConnectFailure(reason ?? nameof(ConnectFailureReason.Unknown), detail ?? string.Empty);
                break;
        }

        if (_active)
        {
            RestoreRestartRequirement();
        }

        LogVpnStage(stage, detail);
        PushSnapshot();
        if (_active)
        {
            _ = RefreshRunningTransportLaterAsync();
        }

        if (again)
        {
            AskDialed(session);
        }
    }

    // Asks the publishers of a retrying session again.
    private void AskDialed(string? config)
    {
        var request = VpnBridge.ReadRequest();
        if (request is null || request.Name != config)
        {
            return;
        }

        var selected = request.TransportProxy;
        var front = TransportProxyRefresh.LegacyFront(request.WsHost, request.WsPort, request.WsOffered);
        if (selected is { Record.Local: true } || selected is null && front is null)
        {
            return;
        }

        var targets = new List<(string Config, string? Text)> { (request.Name, request.Config) };
        if (selected is { Publisher.Length: > 0 } && selected.Publisher != request.Name
            && _configs.TryGetValue(selected.Publisher, out var publisher))
        {
            targets.Add((selected.Publisher, publisher));
        }

        _offers.Warm(targets, OfferChangedAsync);
    }

    // Opens the system screen carrying the always-on switch; no application may set always-on for itself.
    private IpcAck OpenVpnSettings()
    {
        try
        {
            var intent = new Intent(global::Android.Provider.Settings.ActionVpnSettings);
            intent.AddFlags(ActivityFlags.NewTask);
            Application.Context.StartActivity(intent);
            return Ok();
        }
        catch (Exception ex)
        {
            _log.Warn("agent", "the system vpn settings did not open: " + ex);
            return new IpcAck(false, "vpn settings unavailable");
        }
    }

    // Only a running tunnel is asked about always-on, so a stopped one leaves no answer behind.
    private void ResetAlwaysOn()
    {
        _alwaysOn = false;
        _alwaysOnLockdown = false;
    }

    // Drops the link view a stopped tunnel left behind.
    private void ResetLink()
    {
        if (_churnLogged)
        {
            _log.Note("link", $"the tunnel stopped after {ChurnSeconds()} s of re-establishing the session");
        }

        _link = LinkReading.Empty;
        _linkNow = LinkNow.Unknown;
        _churnLogged = false;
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
                _churnSince = DateTimeOffset.UtcNow;
                // Loud enough to survive the default capture floor: this is the record a transient outage leaves.
                _log.Error("link", $"the session is re-established {reading.HandshakesPerMinute} times a minute, so the link carries almost nothing");
            }
            else
            {
                _log.Note("link", $"the session stopped re-establishing after {ChurnSeconds()} s");
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _linkLoggedAt < TimeSpan.FromSeconds(60))
        {
            return;
        }

        _linkLoggedAt = now;
        _log.Info("link", reading.Describe(ChurnPerMinute(_boundTarget)));
    }

    // Handshake rate from which the session of a configuration counts as re-establishing.
    private int ChurnPerMinute(string? config)
    {
        return LinkHealth.ChurnPerMinuteFor(WgConfigEditor.GetRekeyAfterSeconds(_configs.GetValueOrDefault(config ?? string.Empty, string.Empty)));
    }

    // How long the session has been re-established over and over.
    private int ChurnSeconds() => (int)(DateTimeOffset.UtcNow - _churnSince).TotalSeconds;

    // The tunnel and the networks under it as a failed request found them.
    private string NetworkContext()
    {
        var view = AndroidNetworks.Read(Application.Context);
        var age = _handshakeUnix > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _handshakeUnix) : -1;
        return new NetworkSnapshot(_boundStatus, age, _link.RxBitsPerSecond, _link.LossPercent, _link.Churning,
            view.Under, view.UnderValidated, view.TunnelValidated, view.PrivateDnsHost, view.PrivateDnsActive).Describe();
    }

    // Marks the last connect as failed and names its cause for the notice.
    private void SetConnectFailure(string reason, string detail)
    {
        _connectFailed = true;
        _connectFailReason = reason;
        _connectFailDetail = detail;
    }

    private void ClearConnectFailure()
    {
        _connectFailed = false;
        _connectFailReason = string.Empty;
        _connectFailDetail = string.Empty;
    }

    // Drops the failure of a move to another configuration: the tunnel that was kept is down.
    private void ForgetKeptSwitch()
    {
        if (_connectFailReason == nameof(ConnectFailureReason.SwitchNoHandshake))
        {
            ClearConnectFailure();
        }
    }

    // Records a tunnel state transition in the agent log; a failure is logged at error level with its cause.
    private void LogVpnStage(VpnStage stage, string? detail)
    {
        var suffix = string.IsNullOrEmpty(detail) ? string.Empty : ": " + detail;
        if (stage == VpnStage.Failed)
        {
            _log.Error("tunnel", "failed" + suffix);
        }
        else
        {
            _log.Info("tunnel", stage.ToString().ToLowerInvariant() + suffix);
        }
    }

    // Whether a list rebuilt from the bases carries what it carried before.
    private static bool SameCarry(RoutingList before, RoutingList? after) =>
        after is not null
        && before.Routes.SequenceEqual(after.Routes)
        && before.Domains.SequenceEqual(after.Domains)
        && before.DirectRoutes.SequenceEqual(after.DirectRoutes)
        && before.DirectDomains.SequenceEqual(after.DirectDomains)
        && before.BlockRoutes.SequenceEqual(after.BlockRoutes)
        && before.BlockDomains.SequenceEqual(after.BlockDomains);

    // A live tun keeps the routes establish() was given, so an edited list only reaches the tunnel on a reconnect.
    private void MarkRoutingChanged(long listId)
    {
        if (_active && RoutedList == listId)
        {
            RequireRestart();
            _log.Info("agent", "the edited routing list applies on the next connect");
        }
    }

    private void RequireRestart()
    {
        _restartRequired = true;
        if (_active && _boundTarget is { Length: > 0 } name && VpnBridge.MarkRestartRequired(name) is { } sessionId)
        {
            _restartSessionId = sessionId;
        }
    }

    private void RestoreRestartRequirement()
    {
        if (!_active || _boundTarget is not { Length: > 0 } name || VpnBridge.ReadRestartRequirement(name) is not { } held)
        {
            return;
        }

        _restartRequired = _restartSessionId.Length == 0 || held.SessionId == _restartSessionId
            ? _restartRequired || held.Required
            : held.Required;
        _restartSessionId = held.SessionId;
    }

    private void PushSnapshot()
    {
        ScheduleTunnelWatch();
        _linkUntold = false;
        if (!_active)
        {
            _ = RetellDownAsync();
        }

        var configs = OrderedNames().Select(name => Entry(name, _configs[name])).ToList();
        var proxy = VpnBridge.ReadProxyState();
        var reach = ProxyReach(_proxyOptions.Enabled);
        LogProxyOffer(proxy.Running, reach);
        var updateCheckCompleted = _updater.CheckCompleted;
        var (updateSources, updateSource, updateFault) = _updater.Sources();
        var selected = _selectedTarget ?? string.Empty;
        var offer = _offered.GetValueOrDefault(selected) ?? ServerOffer.None;
        var probe = ProbeOffer.From(selected, offer);
        var activeConfig = _boundTarget is { } bound ? _configs.GetValueOrDefault(bound) : null;
        var nameTransport = _boundStatus == ConnectionStatus.Connected && XrayClientProfile.IsConfig(activeConfig)
            ? "Xray"
            : string.Empty;

        Latest = new StatusSnapshot(
            AgentVersion: AppVersion,
            BoundTarget: _boundTarget,
            Configs: configs,
            RoutingLists: _routingSummaries,
            Active: _active,
            BoundStatus: _boundStatus,
            NameTransport: nameTransport,
            RestartRequired: _restartRequired,
            SelectedTarget: selected,
            SelectedRoutingList: _selectedRoutingList,
            Sources: BuildSources(),
            ConnectFailed: _connectFailed,
            ConnectFailReason: _connectFailReason,
            ConnectFailDetail: _connectFailDetail,
            RetryAttempt: _retryAttempt,
            RetryPathIssue: _retryPathIssue,
            RetryPathTarget: _retryPathIssue == DialPathIssue.None ? null : _boundTarget,
            PeriodicReconnect: true,
            PeriodicReconnectIntervalSeconds: ConnectRetry.CeilingSeconds,
            EngineVersion: AndroidBuild.EngineVersion,
            LogLevel: _logLevel,
            RouteLog: _routeLog,
            TunnelNotice: _tunnelNotice,
            RouteTtlSeconds: _routeTtl,
            SplitRouteLimit: _splitLimit,
            GeoAutoCheck: _geoAutoCheck,
            GeoCheckIntervalHours: _geoCheckIntervalHours,
            SubscriptionAutoRefresh: _subscriptionAutoRefresh,
            SubscriptionRefreshIntervalHours: _subscriptionIntervalHours,
            UpdateUrl: _updater.Url,
            UpdateAvailable: _updater.Available && _updater.OfferIsCurrent,
            UpdateVersion: _updater.Version,
            UpdateSetupUrl: _updater.SetupUrl,
            UpdateDescription: _updater.Description,
            AllowPrerelease: _updater.AllowPrerelease,
            UpdateChannel: _updater.Channel,
            ReleaseChannel: AndroidBuild.ReleaseChannel,
            TestUpdateAvailable: _updater.TestUpdateAvailable,
            TestUpdateUrl: _updater.TestUpdateAvailable ? _updater.TestUpdateUrl : string.Empty,
            UpdateSources: updateSources,
            UpdateSource: updateSource,
            UpdateSourceError: updateFault.Text,
            UpdateSourceErrorSince: updateFault.Since,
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
            AlwaysOn: _alwaysOn,
            AlwaysOnLockdown: _alwaysOnLockdown,
            ProxyEnabled: _proxyOptions.Enabled,
            ProxySocksPort: _proxyOptions.SocksPort,
            ProxyHttpPort: _proxyOptions.HttpPort,
            ProxyAnonymous: _proxyOptions.AllowAnonymous,
            ProxyCredentials: _proxyOptions.Credentials,
            ProxyRunning: proxy.Running,
            ProxyError: proxy.Error,
            ProxyAddresses: reach.Addresses,
            ProxyPlaces: reach.Places,
            ProxyClients: proxy.Clients,
            ServerListsOf: ShownServerLists?.Config ?? string.Empty,
            ServerLists: ShownServerLists?.Lists,
            FoundApps: _appFinds,
            TransportProxies: _transportProxies)
        {
            SupportsLogFollow = true,
            SupportsXray = AndroidXrayEngine.Available,
            SubscriptionStamp = _subscriptionStamp,
            ProbeOffer = probe,
            UpdateCheckCompleted = updateCheckCompleted
        };

        SnapshotReceived?.Invoke(Latest);
    }

    // Where the proxy answers. Named from the moment it is switched on: the screen that offers it is where the
    // user reads what to point a client at, and here it only listens while the tunnel stands.
    private static LocalProxyServer.Reach ProxyReach(bool enabled)
    {
        return enabled ? GeoVpnService.ProxyReach() : new LocalProxyServer.Reach([], string.Empty, []);
    }

    // Writes where the proxy is offered and the links the answer was picked from.
    private void LogProxyOffer(bool running, LocalProxyServer.Reach reach)
    {
        var line = (running ? "up" : "down") + " "
            + (reach.Addresses.Count > 0 ? string.Join(", ", reach.Addresses) : "nowhere");
        var told = line + "\n" + reach.Links;
        if (string.Equals(told, _proxyOfferLine, StringComparison.Ordinal))
        {
            return;
        }

        _proxyOfferLine = told;
        global::Android.Util.Log.Info("AmneziaGeo", "proxy offered " + line);
        if (reach.Links.Length > 0)
        {
            global::Android.Util.Log.Info("AmneziaGeo", "proxy links " + reach.Links);
        }
    }

    // Watches the networks and the sharing of this device while the window is on the screen.
    private void WatchLinks(bool shown)
    {
        lock (_linkGate)
        {
            DropLinkWatch();
            if (!shown || _disposed)
            {
                return;
            }

            try
            {
                var context = Application.Context;
                var tether = new VpnBridge.Listener { Handler = _ => OnTetherChanged() };
                var filter = new IntentFilter(TetherChanged);
                if (OperatingSystem.IsAndroidVersionAtLeast(33))
                {
                    context.RegisterReceiver(tether, filter, ReceiverFlags.Exported);
                }
                else
                {
                    context.RegisterReceiver(tether, filter);
                }

                _tether = tether;
                if (context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager
                    && new NetworkRequest.Builder().Build() is { } request)
                {
                    var links = new LinkWatch { Changed = OnLinksChanged };
                    manager.RegisterNetworkCallback(request, links);
                    _links = links;
                }
            }
            catch (Exception ex)
            {
                _log.Warn("agent", "the networks of this device are not watched: " + ex);
            }
        }
    }

    // Drops the watch of the networks and of the sharing; the caller holds the gate.
    private void DropLinkWatch()
    {
        try
        {
            if (_tether is not null)
            {
                Application.Context.UnregisterReceiver(_tether);
            }

            if (_links is not null
                && Application.Context.GetSystemService(Context.ConnectivityService) is ConnectivityManager manager)
            {
                manager.UnregisterNetworkCallback(_links);
            }
        }
        catch (Exception ex)
        {
            _log.Warn("agent", "the watch of the networks was not dropped: " + ex);
        }

        _tether = null;
        _links = null;
    }

    // Reads the links once for a burst of changes in the networks.
    private void OnLinksChanged()
    {
        if (Interlocked.Exchange(ref _linksDue, 1) == 0)
        {
            _ = Task.Delay(LinkSettleMs).ContinueWith(_ =>
            {
                Interlocked.Exchange(ref _linksDue, 0);
                _linkedSubscriptions.SignalChange();
                RetellReach();
            }, TaskScheduler.Default);
        }
    }

    // Reads the links when the sharing changed, and once more when the address of the shared network settled.
    private void OnTetherChanged()
    {
        OnLinksChanged();
        _ = Task.Delay(TetherSettleMs).ContinueWith(_ => RetellReach(), TaskScheduler.Default);
    }

    // Brings the addresses of the proxy in the snapshot up to date.
    private void RetellReach()
    {
        if (!_disposed && _proxyOptions.Enabled)
        {
            PushSnapshot();
        }
    }

    // Tells when a network of this device came, went or changed its addresses.
    private sealed class LinkWatch : ConnectivityManager.NetworkCallback
    {
        /// <summary>
        /// Called on each change.
        /// </summary>
        public Action? Changed { get; set; }

        /// <inheritdoc/>
        public override void OnAvailable(Network network) => Changed?.Invoke();

        /// <inheritdoc/>
        public override void OnLost(Network network) => Changed?.Invoke();

        /// <inheritdoc/>
        public override void OnLinkPropertiesChanged(Network network, LinkProperties linkProperties) => Changed?.Invoke();
    }

    // The names in the order the user set, with anything it does not name after them.
    private List<string> OrderedNames()
    {
        var names = _order.Where(_configs.ContainsKey).ToList();
        names.AddRange(_configs.Keys.Where(name => !names.Contains(name)));
        return names;
    }

    private ConfigEntry Entry(string name, string config)
    {
        var transport = _transports.GetValueOrDefault(name);
        var (proxySelection, proxyPlan) = _transportSelections.GetValueOrDefault(name);
        var bound = _active && string.Equals(_boundTarget, name, StringComparison.Ordinal);
        var handshake = bound && _handshakeUnix > 0
            ? HandshakeAge.Step(Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _handshakeUnix))
            : -1;
        var reading = bound ? _link : LinkReading.Empty;
        var member = _members.GetValueOrDefault(name);
        var staleRevision = member is null ? null : _stale.GetValueOrDefault(member.Subscription);
        var shown = bound ? _linkNow : LinkNow.Unknown;
        var offer = _offered.GetValueOrDefault(name);
        var dns = _dns.GetValueOrDefault(name);
        var settings = ClientProfileSettings.Resolve(name, config, transport, dns, offer);
        transport = settings.Transport;
        dns = settings.Dns;
        var vpnDns = VpnDns.Showing(dns, offer?.Dns(), WgConfigEditor.GetDns(config), Beside());
        var isXray = XrayClientProfile.IsConfig(config);
        var xraySettings = isXray ? XrayTunSettings.Resolve(transport) : null;
        var offered = member is null ? null : offer?.Subscription();
        var serverFakeDns = ServerRoutePlan.SupportsFakeDns(offer?.Routes);
        var policy = ConfigPolicy.From(offer);
        var serverRouteRevision = ServerRoutePlan.Revision(offer?.Routes);
        var activeNode = bound && _boundStatus == ConnectionStatus.Connected ? _activeVpnNode : null;
        return new ConfigEntry(name, ProfileImport.Address(config), false, StatusFor(name), [],
            WebSocket: transport?.UseWebSocket ?? false,
            Mtu: transport?.Mtu ?? 0,
            UseIpv6: xraySettings?.Ipv6 ?? Ipv6Plan.Enabled(transport, config),
            UseRouter: transport?.UseRouter ?? true,
            AllowInbound: transport?.AllowInbound ?? false,
            InboundNetwork: transport?.InboundNetwork ?? false,
            Address: string.Join(", ", WgConfigEditor.GetAddresses(config)),
            WebSocketFront: WsEndpoint.Of(config, offer, transport)?.Display() ?? string.Empty,
            UseRouting: transport?.UseRouting ?? true,
            WebSocketHost: transport?.WebSocketHost ?? string.Empty,
            WebSocketPort: transport?.WebSocketPort ?? 0,
            WebSocketManual: WsEndpoint.SourceOf(config, offer) == WsSource.Settings,
            HandshakeAgeSeconds: handshake,
            RxBitsPerSecond: reading.RxBitsPerSecond,
            TxBitsPerSecond: reading.TxBitsPerSecond,
            HandshakesPerMinute: reading.HandshakesPerMinute,
            LinkChurning: reading.Churning,
            LossStreak: shown.LossStreak,
            LossPercent: shown.LossPercent,
            RttMs: shown.RttMs,
            Subscription: member?.Subscription ?? string.Empty,
            SubscriptionGone: member is { Present: false },
            SubscriptionStale: staleRevision is not null,
            SubscriptionOfferedRevision: staleRevision,
            ConfigMtu: WgConfigEditor.GetMtu(config),
            MtuMode: transport?.MtuMode ?? MtuMode.Auto,
            ResolvedMtu: xraySettings?.Mtu ?? MtuPlan.ResolveForLearnedLink(transport, config),
            AllowSignal: transport?.AllowSignal ?? true,
            SignalOffered: offer?.SignalAllowed == true,
            HoldTraffic: transport?.HoldTraffic ?? true,
            VpnDnsMode: dns?.VpnMode ?? VpnDnsMode.Default,
            VpnDns: dns?.VpnServers ?? string.Empty,
            VpnDnsShown: vpnDns.Shown,
            VpnDnsNetwork: vpnDns.Network,
            ServerDns: vpnDns.Server,
            DefaultDns: vpnDns.Default,
            DefaultDnsNetwork: vpnDns.DefaultNetwork,
            ServerListsOnly: offer?.PresetsOnly == true,
            ServerOurs: offer?.Ours == true,
            SubscriptionFault: offered?.Fault ?? string.Empty,
            SubscriptionDetail: offered?.Detail ?? string.Empty,
            TransportProxy: proxySelection?.Reference,
            TransportProxyChosen: proxySelection?.UserChosen ?? false,
            RunningTransport: bound ? VpnBridge.ReadRunningTransport(name) : null,
            TransportProxyEnabled: proxySelection?.Enabled ?? true,
            TransportProxyAutomatic: proxySelection?.Automatic ?? false,
            IsXray: isXray, LockedSettings: settings.Locked, XrayTun: transport?.XrayTun, ServerFakeDns: serverFakeDns,
            ServerRouteRevision: serverRouteRevision, Policy: policy,
            ActiveVpnNode: activeNode,
            VpnNodeFallback: activeNode is not null && _vpnNodeFallback,
            TransportProxyPlan: proxyPlan,
            ServicesPort: transport?.ServicesPort ?? 0, DefaultServicesPort: offer?.ServicesPort() is > 0 ? offer.ServicesPort() : ConfigServices.Port(config), Ipv6Mode: Ipv6Modes.Of(transport), Ipv6Available: Ipv6Plan.Available(config), Update: _configurationUpdates.GetValueOrDefault(name));
    }

    private string StatusFor(string target)
    {
        return (_active || _boundStatus == ConnectionStatus.Disconnecting)
            && string.Equals(_boundTarget, target, StringComparison.Ordinal)
            ? _boundStatus
            : ConnectionStatus.Disconnected;
    }

    // Initializes the SQLite store and seeds default geo sources once.
    private Task EnsureInitAsync() => _initTask.Value;

    private async Task InitAsync()
    {
        await PreloadAsync().ConfigureAwait(false);
        await _log.InitializeAsync().ConfigureAwait(false);
        var ct = _geoChecks.Token;
        _ = Task.Run(() => _log.RunRetentionAsync(ct), ct);
        _log.Info("agent", "android agent started");
        _ = Task.Run(() => CrashLog.ReportPastExits(_log));
        await _store.InitializeAsync().ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, null, _routingChoices.Default).ConfigureAwait(false);
        foreach (var name in _configs.Keys.ToArray())
        {
            await ConfigRouting.SelectListAsync(_store, name, _routingChoices.For(name)).ConfigureAwait(false);
        }
        await GeoDefaults.SeedAsync(_store, _geoFiles, null, CancellationToken.None).ConfigureAwait(false);
        await RematerializeIfStaleAsync().ConfigureAwait(false);
        await TakeStorePickAsync().ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        WarmSelectedOffer();
    }

    // Rebuilds the stored lists when the app started covering a rule token differently than the run that wrote them.
    private async Task RematerializeIfStaleAsync()
    {
        try
        {
            if (await _geo.RematerializeIfStaleAsync().ConfigureAwait(false))
            {
                _log.Info("geo", "rule expansion changed, the stored routing lists were rebuilt");
            }
        }
        catch (Exception ex)
        {
            _log.Warn("geo", "the routing lists could not be rebuilt: " + ex);
        }
    }

    private async Task RefreshGeoSourcesAsync()
    {
        var sources = await _store.ListGeoSourcesAsync().ConfigureAwait(false);
        var changed = !_geoSources.SequenceEqual(sources);
        _geoSources = sources;
        _geoFileMeta = await _store.ListGeoFilesAsync().ConfigureAwait(false);
        if (changed)
        {
            _geoSchedule.Notify();
        }
    }

    // The geo bases shown on the sources screen: both geoip and geosite; geosite domains route on Android via resolution to IPs.
    private IReadOnlyList<SourceEntry> BuildSources()
    {
        var metaByName = _geoFileMeta.ToDictionary(m => m.Name, StringComparer.Ordinal);
        var list = new List<SourceEntry>();
        foreach (var source in _geoSources)
        {
            var meta = metaByName.GetValueOrDefault(source.Name);
            var updated = meta is null
                ? null
                : meta.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture);
            var updating = _updatingSources.ContainsKey(source.Name);
            var error = !updating && _sourceErrors.TryGetValue(source.Name, out var e) ? e : null;
            var volume = _sourceProgress.GetValueOrDefault(source.Name);
            list.Add(new SourceEntry(source.Name, source.Kind, source.Url, updated, meta?.CategoryCount ?? 0, updating,
                updating ? volume.Percent : 0, meta?.UpdateAvailable ?? false, error,
                updating ? volume.Read : 0, updating ? volume.Total : 0));
        }

        return list;
    }

    private async Task<IpcAck> AddSourceAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        var kind = args[0];
        var url = args[1].Trim();
        if (url.Length == 0)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var position = _geoSources.Count == 0 ? 1 : _geoSources.Max(s => s.Position) + 1;
        var name = NextSourceName(kind, position);
        var source = new GeoSource(name, kind, url, position);
        await _store.SaveGeoSourceAsync(source).ConfigureAwait(false);
        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        await UpdateOneSourceAsync(source).ConfigureAwait(false);
        await AfterSourcesChangedAsync().ConfigureAwait(false);
        return _sourceErrors.TryGetValue(name, out var err) && err is not null ? new IpcAck(false, err) : Ok();
    }

    // A source name not already taken; positions can repeat after removals, so bump until free.
    private string NextSourceName(string kind, int position)
    {
        var n = position;
        var candidate = $"{kind}-{n}";
        while (_geoSources.Any(s => string.Equals(s.Name, candidate, StringComparison.Ordinal)))
        {
            n++;
            candidate = $"{kind}-{n}";
        }

        return candidate;
    }

    private async Task<IpcAck> RemoveSourceAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        await _store.RemoveGeoSourceAsync(args[0]).ConfigureAwait(false);
        _sourceErrors.TryRemove(args[0], out _);
        await AfterSourcesChangedAsync().ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> EditSourceAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 3)
        {
            return Fail();
        }

        var name = args[0];
        var kind = args[1];
        var url = args[2].Trim();
        await EnsureInitAsync().ConfigureAwait(false);
        var current = _geoSources.FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        if (current is null)
        {
            return Fail();
        }

        var edited = current with { Kind = kind, Url = url, Pin = current.Url == url ? current.Pin : string.Empty, ExpectedSha256 = current.Url == url ? current.ExpectedSha256 : string.Empty };
        await _store.SaveGeoSourceAsync(edited).ConfigureAwait(false);
        await UpdateOneSourceAsync(edited).ConfigureAwait(false);
        await AfterSourcesChangedAsync().ConfigureAwait(false);
        return _sourceErrors.TryGetValue(name, out var err) && err is not null ? new IpcAck(false, err) : Ok();
    }

    private async Task<IpcAck> UpdateSourceAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var source = _geoSources.FirstOrDefault(s => string.Equals(s.Name, args[0], StringComparison.Ordinal));
        if (source is null)
        {
            return Fail();
        }

        await UpdateOneSourceAsync(source).ConfigureAwait(false);
        await AfterSourcesChangedAsync().ConfigureAwait(false);
        return Ok();
    }

    private async Task<IpcAck> UpdateAllSourcesAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        return await UpdateSourcesAsync(_geoSources.ToList()).ConfigureAwait(false);
    }

    private async Task<IpcAck> UpdateSourcesAsync(IReadOnlyList<GeoSource> targets)
    {
        foreach (var source in targets)
        {
            _updatingSources.TryAdd(source.Name, 0);
        }

        PushSnapshot();
        foreach (var source in targets)
        {
            await UpdateOneSourceAsync(source).ConfigureAwait(false);
        }

        await AfterSourcesChangedAsync().ConfigureAwait(false);
        return Ok();
    }

    private async Task UpdateOneSourceAsync(GeoSource source)
    {
        var ct = _geoChecks.Token;
        await _geoDownloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            await DownloadOneSourceAsync(source, ct).ConfigureAwait(false);
        }
        finally
        {
            _geoDownloadGate.Release();
        }
    }

    private async Task DownloadOneSourceAsync(GeoSource source, CancellationToken ct)
    {
        if (_updatingSources.TryAdd(source.Name, 0))
        {
            await _geoProgress.PublishAsync(ct).ConfigureAwait(false);
        }

        try
        {
            var progress = new SourceProgress(_sourceProgress, source.Name, _geoProgress);
            await _geoUpdater.UpdateAsync(source, progress, ct).ConfigureAwait(false);
            _sourceErrors.TryRemove(source.Name, out _);
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _sourceErrors[source.Name] = ex.Message;
            _log.Warn("geo", "the rule database could not be updated", ex);
        }
        finally
        {
            _sourceProgress.TryRemove(source.Name, out _);
            _updatingSources.TryRemove(source.Name, out _);
            await _geoProgress.PublishAsync(ct).ConfigureAwait(false);
        }
    }

    private sealed class SourceProgress : IProgress<GeoDownload>
    {
        private readonly ConcurrentDictionary<string, GeoDownload> _map;
        private readonly string _name;
        private readonly GeoProgressPublisher _publisher;

        /// <summary>
        /// ctor
        /// </summary>
        public SourceProgress(
            ConcurrentDictionary<string, GeoDownload> map,
            string name,
            GeoProgressPublisher publisher)
        {
            _map = map;
            _name = name;
            _publisher = publisher;
        }

        public void Report(GeoDownload value)
        {
            if (!_map.TryGetValue(_name, out var previous) || value != previous)
            {
                _map[_name] = value;
                _publisher.Notify();
            }
        }
    }

    // Есть ли база на диске.
    private bool HasGeoFile(string name)
    {
        using var stream = _geoFiles.OpenRead(name);
        return stream is not null;
    }

    // Re-materializes routing lists against the changed bases, refreshes caches, and pushes a fresh snapshot.
    private async Task AfterSourcesChangedAsync()
    {
        var routed = _active ? RoutedList : null;
        var before = routed is { } held ? await _store.GetRoutingListAsync(held).ConfigureAwait(false) : null;
        try
        {
            await _geo.RematerializeAllRoutingListsAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        // The tunnel routes by the plan it was raised with. A base that changed what the routed list carries reaches
        // it only with a fresh tunnel, and the owner is told so rather than having the tunnel raised behind their
        // back: what the list sends through it goes past it while the tunnel is down.
        if (before is not null && routed is { } listId && !_restartRequired
            && !SameCarry(before, await _store.GetRoutingListAsync(listId).ConfigureAwait(false)))
        {
            RequireRestart();
            _log.Info("agent", "the refreshed rule databases change what the routing list carries; they apply on the next connect");
        }

        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        PushSnapshot();
    }

    private async Task CheckGeoUpdatesAsync(CancellationToken ct)
    {
        var initialDelay = TimeSpan.FromSeconds(GeoStartDelaySeconds);
        var retryDelay = TimeSpan.FromMinutes(GeoRecheckMinutes);
        try
        {
            await Task.Delay(initialDelay, ct).ConfigureAwait(false);
            await EnsureInitAsync().WaitAsync(ct).ConfigureAwait(false);
            while (!ct.IsCancellationRequested)
            {
                _geoSchedule.Consume();
                if (!_geoAutoCheck || _geoSources.Count == 0)
                {
                    await _geoSchedule.WaitAsync(null, ct).ConfigureAwait(false);
                    continue;
                }

                var now = DateTimeOffset.UtcNow;
                if (_geoCheckedAt > now)
                {
                    _geoCheckedAt = now;
                }

                var interval = TimeSpan.FromHours(_geoCheckIntervalHours);
                var wholeAt = _geoCheckedAt + interval;
                var due = _geoRecheck.NextAt is { } retryAt && retryAt < wholeAt ? retryAt : wholeAt;
                if (now < due)
                {
                    await _geoSchedule.WaitAsync(due, ct).ConfigureAwait(false);
                    continue;
                }

                if (!OnFreeLink())
                {
                    await WaitForGeoNetworkAsync(retryDelay, ct).ConfigureAwait(false);
                    continue;
                }

                await _geoDownloadGate.WaitAsync(ct).ConfigureAwait(false);
                var failed = false;
                try
                {
                    if (_geoAutoCheck && OnFreeLink())
                    {
                        var checkAt = DateTimeOffset.UtcNow;
                        var whole = checkAt - _geoCheckedAt >= TimeSpan.FromHours(_geoCheckIntervalHours);
                        var again = _geoRecheck.Due(checkAt);
                        if (whole || again.Count > 0)
                        {
                            await RunGeoCheckAsync(whole ? null : again, ct).ConfigureAwait(false);
                        }
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    _log.Error("geo", "the scheduled check of the rule databases failed", ex);
                    failed = true;
                }
                finally
                {
                    _geoDownloadGate.Release();
                }

                if (failed)
                {
                    await _geoSchedule.WaitAsync(DateTimeOffset.UtcNow + retryDelay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error("geo", "the scheduled check of the rule databases stopped", ex);
        }
    }

    private async Task WaitForGeoNetworkAsync(TimeSpan retryDelay, CancellationToken ct)
    {
        var manager = Application.Context.GetSystemService(Context.ConnectivityService) as ConnectivityManager;
        using var watch = new GeoNetworkWatch(_geoSchedule);
        var watching = false;
        try
        {
            if (manager is not null)
            {
                manager.RegisterDefaultNetworkCallback(watch);
                watching = true;
            }
        }
        catch (Exception ex)
        {
            _log.Warn("geo", "changes to the active network could not be watched", ex);
        }

        try
        {
            if (!OnFreeLink())
            {
                var retryAt = watching ? (DateTimeOffset?)null : DateTimeOffset.UtcNow + retryDelay;
                await _geoSchedule.WaitAsync(retryAt, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            if (watching)
            {
                manager!.UnregisterNetworkCallback(watch);
            }
        }
    }

    private sealed class GeoNetworkWatch : ConnectivityManager.NetworkCallback
    {
        private readonly ScheduleSignal _schedule;

        public GeoNetworkWatch(ScheduleSignal schedule)
        {
            _schedule = schedule;
        }

        public override void OnCapabilitiesChanged(Network network, NetworkCapabilities capabilities)
        {
            if (capabilities.HasTransport(TransportType.Wifi) || capabilities.HasTransport(TransportType.Ethernet))
            {
                _schedule.Notify();
            }
        }
    }

    // Asks every source, or the ones named, whether its file changed and downloads the ones that did.
    private async Task RunGeoCheckAsync(IReadOnlyList<string>? only, CancellationToken ct)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var stale = new List<GeoSource>();
        var missed = new List<string>();
        foreach (var source in _geoSources.Where(one => only is null || only.Contains(one.Name)).ToList())
        {
            ct.ThrowIfCancellationRequested();
            var status = await CheckOneSourceAsync(source).ConfigureAwait(false);
            if (status == GeoUpdateChecker.Status.Available)
            {
                stale.Add(source);
            }
            else if (status == GeoUpdateChecker.Status.Unknown)
            {
                missed.Add(source.Name);
            }
        }

        var now = DateTimeOffset.UtcNow;
        _geoRecheck.Took(missed, now, only is null);
        if (only is null)
        {
            _geoCheckedAt = now;
            Save();
        }
        if (stale.Count == 0)
        {
            await RefreshGeoSourcesAsync().ConfigureAwait(false);
            PushSnapshot();
            return;
        }

        _log.Info("geo", $"a newer file stands for {stale.Count} rule database(s), downloading");
        foreach (var source in stale)
        {
            _updatingSources.TryAdd(source.Name, 0);
        }

        PushSnapshot();
        foreach (var source in stale)
        {
            await DownloadOneSourceAsync(source, ct).ConfigureAwait(false);
        }

        await AfterSourcesChangedAsync().ConfigureAwait(false);
    }

    // Whether the device sits on a link that carries no traffic bill: wifi, or the cable a set-top box runs on.
    private bool OnFreeLink()
    {
        try
        {
            if (Application.Context.GetSystemService(Context.ConnectivityService) is not ConnectivityManager manager
                || manager.ActiveNetwork is not { } network
                || manager.GetNetworkCapabilities(network) is not { } capabilities)
            {
                return false;
            }

            // A tunnel of ours carries the transports of the link under it, so this reads the same either way.
            return capabilities.HasTransport(TransportType.Wifi) || capabilities.HasTransport(TransportType.Ethernet);
        }
        catch (Exception ex)
        {
            _log.Warn("geo", "the kind of the network link could not be read: " + ex);
            return false;
        }
    }

    private async Task RefreshRoutingSummariesAsync()
    {
#if DEBUG_COMMANDS
        var started = System.Diagnostics.Stopwatch.GetTimestamp();
#endif
        var summaries = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
#if DEBUG_COMMANDS
        var elapsed = System.Diagnostics.Stopwatch.GetElapsedTime(started);
        global::Android.Util.Log.Info("RoutingSummaries", $"read {summaries.Count} routing lists in {elapsed.TotalMilliseconds:F3} ms");
#endif
        _routingSummaries = summaries
            .Select(s => new RoutingListEntry(s.Id, s.Name, s.RuleCount, s.RouteCount, s.DomainCount,
                s.ProxyRuleCount, s.DirectRuleCount, s.BlockRuleCount, s.AllUdp, s.UseGlobalProxy, s.Source, s.HasUpdate, s.ReadOnly))
            .ToList();
        _serverLists = await ServerListsLimitAsync().ConfigureAwait(false);
        _appFinds = await AppFinds.ReadAsync(_store).ConfigureAwait(false);
    }

    // Has the programs of the device searched again behind a command that changed a routing list.
    private IpcAck Searched(IpcAck ack)
    {
        if (ack.Ok)
        {
            FindAppsLater();
        }

        return ack;
    }

    // Searches the programs of the device for the names of the routing lists in the background.
    private void FindAppsLater() => _ = Task.Run(FindAppsAsync);

    // Keeps what each app:<name> of the routing lists stands for; a find that changes what the routed list names
    // builds the session again with it.
    private async Task FindAppsAsync()
    {
        await _finding.WaitAsync().ConfigureAwait(false);
        try
        {
            var search = await AppFinds.SearchListsAsync(_store, ListedApps, note => _log.Info("agent", note)).ConfigureAwait(false);
            _appFinds = await AppFinds.ReadAsync(_store).ConfigureAwait(false);
            if (search is not { Changed.Count: > 0 })
            {
                return;
            }

            _log.Info("agent", $"programs found again for {string.Join(", ", search.Changed.Select(name => "app:" + name))}");
            if (_active && RoutedList is { } listId
                && await _store.GetRoutingListStampAsync(listId).ConfigureAwait(false) is { } stamp
                && AppFinds.NamesOf(stamp.Rules).Intersect(search.Changed, StringComparer.OrdinalIgnoreCase).Any())
            {
                _log.Info("agent", "the routed list names other programs now; the session is built again with them");
                _ = SetConnectionAsync("connect");
            }

            PushSnapshot();
        }
        catch (Exception ex)
        {
            _log.Error("agent", "the programs of the device were not searched", ex);
        }
        finally
        {
            _finding.Release();
        }
    }

    // The programs of the device the way a search of app:<name> sees them.
    private static IReadOnlyList<NamedApp> ListedApps() =>
        [.. AppCensus.List(Application.Context).Select(entry => new NamedApp(entry.Label, string.Empty, entry.Package, "pkg=" + entry.Package))];

    // The limit the server of the configuration standing up sets on the routing lists.
    private async Task<ListsLimit?> ServerListsLimitAsync() =>
        _active && _boundTarget is { Length: > 0 } name
            ? await ServerListsOnly.OfAsync(_store, name, _configs.GetValueOrDefault(name), CancellationToken.None).ConfigureAwait(false)
            : null;

    // The limit as the snapshot shows it: the one of the configuration standing up.
    private ListsLimit? ShownServerLists =>
        _active && _serverLists is { } limit && string.Equals(limit.Config, _boundTarget, StringComparison.Ordinal) ? limit : null;

    // Puts on the routing list a configuration whose server allows none but its own lists, and puts one of them in
    // use in place of the list in use; returns whether either changed.
    private async Task<bool> KeepServerListsAsync(string config)
    {
        var text = _configs.GetValueOrDefault(config);
        var routed = await ServerListsOnly.RoutingOnAsync(_store, config, text, CancellationToken.None).ConfigureAwait(false);
        if (routed)
        {
            await RefreshTransportsAsync().ConfigureAwait(false);
            _log.Info("agent", $"{config}: its server allows none but its own routing lists; the configuration takes the routing list");
        }

        var limit = await ServerListsOnly.OfAsync(_store, config, text, CancellationToken.None).ConfigureAwait(false);
        var inUse = _routingChoices.For(config);
        if (ServerListsOnly.Switch(limit, inUse) is not { } pick)
        {
            return routed;
        }

        Journal(SwitchLog.RoutingList(await ListNameAsync(inUse).ConfigureAwait(false), await ListNameAsync(pick).ConfigureAwait(false)));
        _routingChoices.Remember(config, pick);
        await ConfigRouting.SelectListAsync(_store, config, pick).ConfigureAwait(false);
        if (string.Equals(config, _selectedTarget, StringComparison.Ordinal))
        {
            _selectedRoutingList = pick;
        }

        Save();
        _log.Info("agent", $"{config}: its server allows none but its own routing lists; routing list {pick} is put in use");

        return true;
    }

    // Downloads the geoip databases on first use; retries after a failed attempt.
    private Task EnsureGeoFilesAsync()
    {
        var task = _geoFilesTask;
        if (task is { IsCompletedSuccessfully: true })
        {
            return task;
        }

        if (task is null || task.IsFaulted || task.IsCanceled)
        {
            _geoFilesTask = task = DownloadGeoFilesAsync();
        }

        return task;
    }

    private async Task DownloadGeoFilesAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        // Только отсутствующие базы: лежащую на диске обновляет экран источников, а не открытие списка.
        var missing = (await _store.ListGeoSourcesAsync().ConfigureAwait(false))
            .Where(source => !HasGeoFile(source.Name))
            .ToList();
        if (missing.Count == 0)
        {
            return;
        }

        foreach (var source in missing)
        {
            _updatingSources.TryAdd(source.Name, 0);
        }

        PushSnapshot();
        foreach (var source in missing)
        {
            await UpdateOneSourceAsync(source).ConfigureAwait(false);
        }

        await AfterSourcesChangedAsync().ConfigureAwait(false);
        if (missing.All(source => _sourceErrors.GetValueOrDefault(source.Name) is not null))
        {
            throw new InvalidOperationException("geo download failed");
        }
    }

    private async Task<IpcAck> ListGeoAsync()
    {
        try
        {
            await EnsureGeoFilesAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        var tokens = await _geo.CategoriesAsync().ConfigureAwait(false);
        return new IpcAck(true, string.Join('\n', tokens));
    }

    private async Task<IpcAck> GetGeoEntriesAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        try
        {
            await EnsureGeoFilesAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        var entries = await _geo.EntriesAsync(args[0]).ConfigureAwait(false);
        // A limit of 0 asks for the whole category; without one the answer stays a short page.
        var cap = args.Count > 1 && int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var c)
            ? (c <= 0 ? entries.Count : c)
            : 300;
        return new IpcAck(true, JsonSerializer.Serialize(new { total = entries.Count, entries = entries.Take(cap).ToArray() }));
    }

    private async Task<IpcAck> SaveRoutingListAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        try
        {
            await EnsureGeoFilesAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        var id = long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed) ? parsed : 0;
        var name = args[1].Trim();
        if (name.Length == 0)
        {
            return Fail();
        }

        var lists = await _store.ListRoutingListsAsync().ConfigureAwait(false);

        var savedId = await _geo.ApplyToRoutingListAsync(id, name, [.. args.Skip(2)]).ConfigureAwait(false);

        // The first list applies at once.
        if (id == 0 && lists.Count == 0)
        {
            _selectedRoutingList = savedId;
            await ConfigRouting.SelectListAsync(_store, _selectedTarget, savedId).ConfigureAwait(false);
            Save();
        }

        MarkRoutingChanged(savedId);
        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        PushSnapshot();
        return new IpcAck(true, savedId.ToString(CultureInfo.InvariantCulture));
    }

    private async Task<IpcAck> GetRoutingListAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var list = await _store.GetRoutingListStampAsync(id).ConfigureAwait(false);
        if (list is null)
        {
            return Fail();
        }

        return new IpcAck(true, string.Join('\n', list.Rules.Select(GeoConfigurator.FormatWithRole)));
    }

    // Counts the routes a draft rule set puts into the tun, so the editor can refuse a list this device cannot
    // carry. A device with the relay reports no ceiling, and for a list that carries only what it names it says
    // whether the relay would stand under it.
    private async Task<IpcAck> CountRoutesAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var full = string.Equals(args[0], "full", StringComparison.OrdinalIgnoreCase);
        // A session behind the relay has no ceiling: what the route table will not hold, the relay decides.
        var relayable = RouteBudget.Relayable && RouterEnabled();
        if (relayable && full)
        {
            return new IpcAck(true, "{\"limit\":0,\"trims\":0}");
        }

        try
        {
            await EnsureGeoFilesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("geo", $"route count runs on the geo files at hand: {ex.Message}");
        }

        var draft = await _geo.MaterializeDraftAsync([.. args.Skip(1)]).ConfigureAwait(false);
        // A name carries no address until connect, where it resolves and cuts or adds about two routes.
        var names = draft.Domains.Count + draft.DirectDomains.Count + draft.BlockDomains.Count;
        if (relayable)
        {
            var listed = draft.Routes.Count + draft.DirectRoutes.Count + draft.BlockRoutes.Count;
            var share = SplitBudget.Share([.. (await _geo.UnfoldTokensAsync([.. args.Skip(1)]).ConfigureAwait(false)).Select(rule => rule.Weight)], _splitLimit);
            return new IpcAck(true, $"{{\"limit\":0,\"trims\":0,\"relay\":{(share.AnyLive ? "1" : "0")}"
                + $",\"ranges\":{listed.ToString(CultureInfo.InvariantCulture)}"
                + $",\"names\":{names.ToString(CultureInfo.InvariantCulture)}"
                + $",\"weight\":{SplitBudget.Weight(listed, names).ToString(CultureInfo.InvariantCulture)}"
                + $",\"threshold\":{_splitLimit.ToString(CultureInfo.InvariantCulture)}"
                + $",\"live\":{share.LiveWeight.ToString(CultureInfo.InvariantCulture)}}}");
        }
        var routes = SystemRoutes.Tunneled(full, draft.Routes, draft.DirectRoutes, draft.BlockRoutes).Count + (names * 2);
        // The tun keeps the direct ranges that do not fit and leaves out the widest, so a list over the budget still
        // runs - shorter of reach, in either mode: every range left outside costs the routes around it.
        var trims = routes > RouteBudget.Max;
        var kept = trims
            ? SystemRoutes.Carve(draft.DirectRoutes, [], draft.BlockRoutes, RouteBudget.Max)
            : [];
        if (trims)
        {
            routes = SystemRoutes.Tunneled(full, draft.Routes, kept, draft.BlockRoutes).Count + (names * 2);
        }

        return new IpcAck(true, $"{{\"routes\":{routes.ToString(CultureInfo.InvariantCulture)}"
            + $",\"limit\":{RouteBudget.Max.ToString(CultureInfo.InvariantCulture)}"
            + $",\"trims\":{(trims ? 1 : 0).ToString(CultureInfo.InvariantCulture)}"
            + $",\"kept\":{kept.Count.ToString(CultureInfo.InvariantCulture)}"
            + $",\"total\":{draft.DirectRoutes.Count.ToString(CultureInfo.InvariantCulture)}}}");
    }

    // Stores the order the routing-list catalogue is shown in; a name the store does not know leaves it alone.
    private async Task<IpcAck> ReorderRoutingListsAsync(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var stored = (await _store.ListRoutingListSummariesAsync().ConfigureAwait(false))
            .Select(summary => summary.Id)
            .ToHashSet();
        var ids = RoutingListIds.Parse(args);
        if (ids is null || ids.Any(id => !stored.Contains(id)))
        {
            return Fail();
        }

        await _store.SetRoutingListOrderAsync(ids).ConfigureAwait(false);
        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    private async Task<IpcAck> RemoveRoutingListAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var profiles = new Dictionary<string, string>(_configs, StringComparer.Ordinal);
        var refusal = await ServerListsOnly.RemovalRefusalAsync(
            _store, id, CancellationToken.None, profiles).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        await _store.RemoveRoutingListAsync(id).ConfigureAwait(false);
        MarkRoutingChanged(id);
        _routingChoices.RemoveList(id);

        // Turns routing off when the removed list was the selected one.
        if (_selectedRoutingList == id)
        {
            _selectedRoutingList = null;
        }
        Save();

        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    private async Task<IpcAck> GetRoutingSettingsAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var settings = await _store.GetRoutingSettingsAsync(id).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(new
        {
            exclusions = settings?.Exclusions ?? string.Empty,
            allUdp = settings?.AllUdp ?? false,
            mode = settings?.Mode ?? "split",
            useGlobalProxy = settings?.UseGlobalProxy ?? false,
        });
        return new IpcAck(true, json);
    }

    // Takes the newer version the server handed out for a list, by the commands that save a list and its settings.
    // A list the server keeps read-only takes no change and no removal on the device.
    private async Task<IpcAck> UnlessReadOnlyAsync(IReadOnlyList<string> args, Func<IReadOnlyList<string>, Task<IpcAck>> command)
    {
        await EnsureInitAsync().ConfigureAwait(false);

        return await OfferedLists.ReadOnlyRefusalAsync(_store, args, CancellationToken.None).ConfigureAwait(false)
            ?? await command(args).ConfigureAwait(false);
    }

    // Takes the newer versions of the lists the server keeps read-only the way the update of a list does.
    private async Task TakeVersionsAsync(IReadOnlyList<long> ids)
    {
        foreach (var id in ids)
        {
            try
            {
                var taken = await UpdateRoutingListAsync([id.ToString(CultureInfo.InvariantCulture)]).ConfigureAwait(false);
                if (taken.Ok)
                {
                    _log.Info("routing", $"routing list {id} took the newer version its server keeps read-only");
                }
                else
                {
                    _log.Warn("routing", $"routing list {id} did not take the newer version its server keeps read-only: {taken.Message}");
                }
            }
            catch (Exception ex) when (ex is not System.OperationCanceledException)
            {
                _log.Warn("routing", $"routing list {id} did not take the newer version its server keeps read-only{System.Environment.NewLine}{ex}");
            }
        }

        PushSnapshot();
    }

    private async Task<IpcAck> UpdateRoutingListAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        if (await OfferedLists.WaitingAsync(_store, id, CancellationToken.None).ConfigureAwait(false) is not { } waiting)
        {
            return Fail();
        }

        var saved = await SaveRoutingListAsync(waiting.SaveArgs).ConfigureAwait(false);
        if (!saved.Ok)
        {
            return saved;
        }

        await OfferedLists.SettleAsync(_store, id, CancellationToken.None).ConfigureAwait(false);

        return await SetRoutingSettingsAsync(waiting.SettingsArgs).ConfigureAwait(false);
    }

    private async Task<IpcAck> SetRoutingSettingsAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !long.TryParse(args[0], NumberStyles.Integer, CultureInfo.InvariantCulture, out var id))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var exclusions = args.Count > 1 ? args[1] : string.Empty;
        var allUdp = args.Count > 2 && IsOn(args[2]);
        var useGlobalProxy = args.Count > 4 && IsOn(args[4]);
        if (exclusions.Length == 0 && !allUdp && !useGlobalProxy)
        {
            await _store.RemoveRoutingSettingsAsync(id).ConfigureAwait(false);
        }
        else
        {
            var mode = useGlobalProxy ? "full" : "split";
            await _store.SetRoutingSettingsAsync(new RoutingSettings(id, exclusions, allUdp, mode, useGlobalProxy)).ConfigureAwait(false);
        }

        MarkRoutingChanged(id);

        // Сводки списков держатся в памяти: без перечитывания снимок отдаёт прежние режимы.
        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    // Export selection from OpExportBundle's arg0 json; all arrays optional. A routing list goes by its number or
    // by its name; RoutingRules maps that word to the rule tokens to keep; an absent list keeps all its rules.
    private sealed record BundleSelection(
        string[]? Configs,
        string[]? RoutingLists,
        Dictionary<string, string[]>? RoutingRules);

    // Packs the picked configs and routing lists into a portable bundle.
    private async Task<IpcAck> ExportBundleAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return Fail();
        }

        var selection = ParseSelection(args[0]);
        if (selection is null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_ExportSelectionParseFailed"));
        }

        await EnsureInitAsync().ConfigureAwait(false);

        var configNames = new HashSet<string>(selection.Configs ?? [], StringComparer.Ordinal);
        var routingNames = new HashSet<string>(selection.RoutingLists ?? [], StringComparer.Ordinal);

        if (configNames.Count == 0 && routingNames.Count == 0)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NothingSelectedForExport"));
        }

        var configBlocks = new List<PortableBundle.ConfigBlock>();
        foreach (var name in configNames)
        {
            if (!_configs.TryGetValue(name, out var text))
            {
                continue;
            }

            var transport = await _store.GetConfigTransportAsync(name).ConfigureAwait(false);
            configBlocks.Add(await new PortableBundle.ConfigBlock(
                name,
                text,
                transport is null
                    ? null
                    : new PortableBundle.TransportBlock(
                        transport.UseWebSocket,
                        transport.WebSocketHost,
                        transport.WebSocketPort,
                        transport.Mtu,
                        Ipv6Plan.Enabled(transport, text),
                        transport.MtuMode,
                        transport.UseRouter,
                        transport.AllowInbound,
                        transport.InboundNetwork,
                        transport.UseRouting,
                        transport.AllowSignal,
                        transport.HoldTraffic, transport.ServicesPort, transport.Ipv6Mode),
                null).WithVpnDns(await _store.GetConfigDnsAsync(name).ConfigureAwait(false)).WithTransportProxyAsync(_store, name).ConfigureAwait(false));
        }

        var routingBlocks = new List<PortableBundle.RoutingBlock>();
        var activeList = default(RoutingList);
        if (routingNames.Count > 0)
        {
            var (picked, _) = BundleLists.Pick(await _store.ListRoutingListsAsync().ConfigureAwait(false), routingNames);
            foreach (var (key, list) in picked)
            {
                if (_selectedRoutingList == list.Id)
                {
                    activeList = list;
                }

                // Role-tagged tokens: bare ones would re-import every rule as Proxy.
                var rules = list.Rules.Select(GeoConfigurator.FormatWithRole).ToList();
                if (selection.RoutingRules is not null && selection.RoutingRules.TryGetValue(key, out var kept))
                {
                    var keep = new HashSet<string>(kept, StringComparer.Ordinal);
                    rules = rules.Where(keep.Contains).ToList();
                }

                var settings = await _store.GetRoutingSettingsAsync(list.Id).ConfigureAwait(false);
                routingBlocks.Add(new PortableBundle.RoutingBlock(
                    list.Name,
                    rules,
                    settings is null ? null : new PortableBundle.RoutingSettingsBlock(settings.Exclusions, settings.AllUdp),
                    list.Uid));
            }
        }

        var activeConfig = _selectedTarget is { Length: > 0 } selected
            && configBlocks.Exists(block => string.Equals(block.Name, selected, StringComparison.Ordinal))
                ? selected
                : null;

        var bundle = new PortableBundle.Bundle(
            PortableBundle.FormatTag,
            PortableBundle.CurrentVersion,
            configBlocks,
            routingBlocks,
            ActiveConfig: activeConfig,
            ActiveRoutingList: activeList?.Name,
            ActiveRoutingListId: activeList?.Uid);
        _log.Info("agent", $"exported bundle: {configBlocks.Count} configs, {routingBlocks.Count} routing lists");
        return new IpcAck(true, PortableBundle.Serialize(bundle));
    }

    // Recreates the bundle's configs and routing lists; policy picks what to do on a name clash.
    private async Task<IpcAck> ImportBundleAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return Fail();
        }

        var policy = args.Count > 1 ? args[1] : "new";

        PortableBundle.Bundle? bundle;
        try
        {
            bundle = PortableBundle.Deserialize(args[0]);
        }
        catch (JsonException ex)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_BundleParseFailed", ex.Message));
        }

        if (bundle is null || !string.Equals(bundle.Format, PortableBundle.FormatTag, StringComparison.Ordinal))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NotAnAmneziaGeoFile"));
        }

        if (bundle.Version > PortableBundle.CurrentVersion)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_BundleTooNew", bundle.Version));
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var planned = new List<(string Name, bool Apply, bool Created)>();
        using var claimed = _configNames.TryAcquirePlanned((current, taken) =>
        {
            var names = new List<string>();
            foreach (var block in bundle.Configs)
            {
                if (current.ContainsKey(block.Name) && policy != "new")
                {
                    planned.Add((block.Name, policy != "skip", false));
                    names.Add(block.Name);
                    continue;
                }

                var name = FreeName(block.Name, taken, "Конфигурация");
                taken.Add(name);
                current[name] = block.ConfigText;
                planned.Add((name, true, true));
                names.Add(name);
            }

            return names;
        }, out var busy);
        if (claimed is null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", busy ?? string.Empty));
        }

        try
        {
            await EnsureGeoFilesAsync().ConfigureAwait(false);
        }
        catch (Exception)
        {
        }

        var existingLists = await _store.ListRoutingListsAsync().ConfigureAwait(false);
        var renames = new List<string>();
        var importedConfigs = new Dictionary<string, string>(StringComparer.Ordinal);
        var importedLists = new List<(PortableBundle.RoutingBlock Block, long Id)>();

        for (var index = 0; index < bundle.Configs.Count; index++)
        {
            var block = bundle.Configs[index];
            var picked = planned[index];
            if (picked.Apply)
            {
                if (!claimed.Write(picked.Name, block.ConfigText, picked.Created))
                {
                    return Fail();
                }

                await ApplyTransportAsync(picked.Name, block.Transport).ConfigureAwait(false);
                await block.ApplyTransportProxyAsync(_store, picked.Name, CancellationToken.None).ConfigureAwait(false);
                await (block with { Dns = null }).ApplyDnsAsync(_store, picked.Name, CancellationToken.None).ConfigureAwait(false);
            }

            if (picked.Created && !string.Equals(picked.Name, block.Name, StringComparison.Ordinal))
            {
                renames.Add($"«{block.Name}» → «{picked.Name}»");
            }

            importedConfigs[block.Name] = picked.Name;
        }

        foreach (var block in bundle.RoutingLists)
        {
            // The list held under the block's id takes it; a copy beside it would carry a second id for the same
            // list, so "new" replaces it as well.
            if (BundleLists.Held(block, existingLists) is { } existing)
            {
                if (policy != "skip")
                {
                    var merge = policy == "merge";
                    var merged = merge
                        ? existing.Rules.Select(GeoConfigurator.FormatWithRole).Concat(block.Rules).Distinct(StringComparer.Ordinal).ToList()
                        : block.Rules.ToList();
                    await _geo.ApplyToRoutingListAsync(existing.Id, merge ? existing.Name : BundleLists.NameOf(block), merged).ConfigureAwait(false);
                    await ApplyRoutingSettingsAsync(existing.Id, block.Settings).ConfigureAwait(false);
                }

                importedLists.Add((block, existing.Id));
                continue;
            }

            // A list no row holds lands under its own name and id; a bundle of an earlier build gives no id.
            var newId = await _geo.ApplyToRoutingListAsync(0, BundleLists.NameOf(block), block.Rules, block.Id ?? string.Empty).ConfigureAwait(false);
            importedLists.Add((block, newId));
            await ApplyRoutingSettingsAsync(newId, block.Settings).ConfigureAwait(false);
        }

        if (bundle.Profiles is { Count: > 0 } legacy)
        {
            _log.Info("agent", $"the bundle carries {legacy.Count} profile(s) from an older build; their pairings are dropped");
        }

        RestoreBundleSelection(bundle, importedConfigs, importedLists);
        await ConfigRouting.SelectListAsync(_store, _selectedTarget, _selectedRoutingList).ConfigureAwait(false);
        Save();
        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        await RefreshTransportProxiesAsync().ConfigureAwait(false);
        PushSnapshot();
        _log.Info("agent", $"imported bundle: {bundle.Configs.Count} configs, {bundle.RoutingLists.Count} routing lists");

        if (renames.Count == 0)
        {
            return new IpcAck(true, IpcMessage.Key(
                "Agent_BundleImported",
                bundle.Configs.Count,
                bundle.RoutingLists.Count));
        }

        if (renames.Count <= 5)
        {
            return new IpcAck(true, IpcMessage.Key(
                "Agent_BundleImportedRenamed",
                bundle.Configs.Count,
                bundle.RoutingLists.Count,
                string.Join(", ", renames)));
        }

        return new IpcAck(true, IpcMessage.Key(
            "Agent_BundleImportedRenamedMany",
            bundle.Configs.Count,
            bundle.RoutingLists.Count));
    }

    // Ставит выбор из бандла, пока своего нет: чужой выбор при восстановлении не трогается.
    private void RestoreBundleSelection(
        PortableBundle.Bundle bundle,
        IReadOnlyDictionary<string, string> configs,
        IReadOnlyList<(PortableBundle.RoutingBlock Block, long Id)> lists)
    {
        if (string.IsNullOrEmpty(_selectedTarget)
            && bundle.ActiveConfig is { Length: > 0 } config
            && configs.TryGetValue(config, out var name))
        {
            SelectTarget(name);
            _log.Info("agent", $"the bundle's server is selected again: {name}");
        }

        // The list in use is found by its id; a bundle of an earlier build names it only.
        var active = bundle.ActiveRoutingListId is { Length: > 0 } uid
            ? lists.FirstOrDefault(one => string.Equals(one.Block.Id, uid, StringComparison.Ordinal))
            : lists.FirstOrDefault(one => bundle.ActiveRoutingList is { Length: > 0 } named && string.Equals(one.Block.Name, named, StringComparison.Ordinal));
        if (_selectedRoutingList is null && active.Block is not null)
        {
            _selectedRoutingList = active.Id;
            _log.Info("agent", $"the bundle's routing list is applied again: {active.Block.Name}");
        }
    }

    // Подбирает свободное имя импортируемому блоку; пустое заменяет запасным.
    private static string FreeName(string desired, HashSet<string> taken, string fallback)
        => UniqueName.ResolveParen(string.IsNullOrWhiteSpace(desired) ? fallback : desired, taken);

    private static BundleSelection? ParseSelection(string json)
    {
        try
        {
            return JsonSerializer.Deserialize<BundleSelection>(
                json,
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            return null;
        }
    }

    // Stores the bundle's transport for a config.
    private async Task ApplyTransportAsync(string config, PortableBundle.TransportBlock? transport)
    {
        if (transport is null)
        {
            return;
        }

        await _store.SetConfigTransportAsync(
            new ConfigTransport(config, transport.UseWebSocket, transport.Mtu, transport.UseIpv6, transport.MtuMode, transport.UseRouter, transport.AllowInbound, transport.InboundNetwork, transport.UseRouting, transport.Host, transport.Port, transport.AllowSignal, transport.HoldTraffic) { ServicesPort = transport.ServicesPort, Ipv6Mode = transport.Ipv6Mode }).ConfigureAwait(false);
    }

    private async Task ApplyRoutingSettingsAsync(long listId, PortableBundle.RoutingSettingsBlock? settings)
    {
        if (settings is null)
        {
            return;
        }

        await _store.SetRoutingSettingsAsync(
            new RoutingSettings(listId, settings.Exclusions, settings.AllUdp, "split")).ConfigureAwait(false);
    }

    // Stores a config's websocket switch and front, tunnel MTU and IPv6 opt-in; all reach the tunnel builder on the
    // next connect.
    private async Task<IpcAck> SetWebSocketAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !_configs.ContainsKey(args[0]))
        {
            return Fail();
        }

        // Empty leaves the config in charge: a zero here means nothing was chosen.
        var mtuText = args.Count > 2 ? args[2].Trim() : string.Empty;
        if ((mtuText.Length == 0 ? 0 : ParseRange(mtuText, MtuModes.MinMtu, MtuModes.MaxMtu)) is not { } mtu)
        {
            return new IpcAck(false, Loc.Instance.Get("Transport_InvalidMtu"));
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var previous = await _store.GetConfigTransportAsync(args[0]).ConfigureAwait(false);
        var ipv6Mode = args.Count > 3 ? Ipv6Modes.Read(args[3]) : Ipv6Modes.Of(previous);
        if (ipv6Mode is null)
        {
            return new IpcAck(false, "invalid IPv6 mode (auto/on/off)");
        }
        var ipv6Available = Ipv6Plan.Available(_configs.GetValueOrDefault(args[0]));
        var useIpv6 = ipv6Mode == Ipv6Mode.On || ipv6Mode == Ipv6Mode.Auto && ipv6Available;

        // A size sent without a mode stands for a choice of its own.
        var mode = args.Count > 4
            ? MtuModes.Parse(args[4], previous?.MtuMode ?? MtuMode.Auto)
            : mtu > 0 ? MtuMode.Custom : previous?.MtuMode ?? MtuMode.Auto;
        var useRouter = args.Count > 5 ? IsOn(args[5]) : previous?.UseRouter ?? true;
        var allowInbound = args.Count > 6 ? IsOn(args[6]) : previous?.AllowInbound ?? false;
        var inboundNetwork = args.Count > 7 ? IsOn(args[7]) : previous?.InboundNetwork ?? false;
        var useRouting = args.Count > 8 ? IsOn(args[8]) : previous?.UseRouting ?? true;
        if (await ServerListsOnly.RoutingOffRefusalAsync(_store, args[0], _configs.GetValueOrDefault(args[0]), useRouting || !(previous?.UseRouting ?? true), CancellationToken.None).ConfigureAwait(false) is { } kept)
        {
            return kept;
        }

        var port = args.Count > 9 ? ConfigTransport.PortSent(args[9]) : previous?.WebSocketPort ?? 0;
        if (port < 0)
        {
            return new IpcAck(false, Loc.Instance.Get("Transport_InvalidPort"));
        }

        var host = args.Count > 10 ? args[10].Trim() : previous?.WebSocketHost ?? string.Empty;
        if (!WsEndpoint.Dials(host))
        {
            return new IpcAck(false, Loc.Instance.Get("Transport_InvalidHost"));
        }

        var baseTransport = previous ?? new ConfigTransport(args[0], false);
        var webSocketEnabled = IsOn(args[1]);
        var requested = baseTransport.WithTransportSettings(
            webSocketEnabled, mtu, useIpv6, ipv6Mode.Value, mode, useRouter, allowInbound, inboundNetwork, useRouting, host, port);
        var profileText = _configs.GetValueOrDefault(args[0]);
        var updated = await ProfileTransportEdits.MergeAsync(
            _store, previous, requested, args.Count, profileText, CancellationToken.None).ConfigureAwait(false);
        if (updated is null)
        {
            return ProfileTransportEdits.Refused();
        }

        var proxies = TransportProxyCatalog.For(_store);
        await proxies.EnsureSelectionAsync(args[0]).ConfigureAwait(false);
        var proxyChanges = await TransportProxyChanges.CaptureAsync(_store,
            _active && _boundTarget == args[0] ? [args[0]] : []).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(updated).ConfigureAwait(false);
        await proxies.LegacySettingsAsync(args[0], previous, updated, args.Count > 11 && args[11] == "legacy").ConfigureAwait(false);
        if (_active && string.Equals(_boundTarget, args[0], StringComparison.Ordinal)
            && (ConfigTransportChanges.RequiresRestart(previous, updated, ipv6Available: ipv6Available)
                || (await proxyChanges.ChangedAsync().ConfigureAwait(false)).Count > 0))
        {
            RequireRestart();
            _log.Info("agent", "the edited transport applies on the next connect");
        }

        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    // Stores whether a config takes the signal of its server to disconnect; the tunnel reads it on the next connect.
    private async Task<IpcAck> SetSignalAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !_configs.ContainsKey(args[0]))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var previous = await _store.GetConfigTransportAsync(args[0]).ConfigureAwait(false) ?? new ConfigTransport(args[0], false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var allowed = IsOn(args[1]);
        await _store.SetConfigTransportAsync(previous with { AllowSignal = allowed }).ConfigureAwait(false);
        if (_active && string.Equals(_boundTarget, args[0], StringComparison.Ordinal) && allowed != previous.AllowSignal)
        {
            RequireRestart();
            _log.Info("agent", "the signal switch applies on the next connect");
        }

        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    // Stores whether a config holds its traffic while its tunnel is repaired; the tunnel reads it on the next connect.
    private async Task<IpcAck> SetConfigVpnDnsAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !_configs.ContainsKey(args[0]) || VpnDns.Read(args[1]) is not { } mode)
        {
            return Fail();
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

        await EnsureInitAsync().ConfigureAwait(false);
        var previous = await _store.GetConfigDnsAsync(args[0]).ConfigureAwait(false);
        await VpnDns.SaveAsync(_store, args[0], null, mode, servers, CancellationToken.None).ConfigureAwait(false);
        var moved = mode != (previous?.VpnMode ?? VpnDnsMode.Default)
            || (servers is not null && !string.Equals(servers, previous?.VpnServers ?? string.Empty, StringComparison.Ordinal));
        if (moved && _active && string.Equals(_boundTarget, args[0], StringComparison.Ordinal))
        {
            RequireRestart();
            _log.Info("agent", "the name servers of the names through the tunnel apply on the next connect");
        }

        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
        return new IpcAck(true, IpcMessage.Key("Agent_VpnDnsSaved", VpnDns.Describe(mode, servers)));
    }

    private async Task<IpcAck> SetHoldTrafficAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !_configs.ContainsKey(args[0]))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var previous = await _store.GetConfigTransportAsync(args[0]).ConfigureAwait(false) ?? new ConfigTransport(args[0], false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var hold = IsOn(args[1]);
        var profileText = _configs.GetValueOrDefault(args[0]);
        var change = await ProfileTransportEdits.HoldAsync(
            _store, previous, hold, profileText, CancellationToken.None).ConfigureAwait(false);
        if (change is null)
        {
            return ProfileTransportEdits.Refused();
        }

        await _store.SetConfigTransportAsync(change, CancellationToken.None).ConfigureAwait(false);
        if (_active && string.Equals(_boundTarget, args[0], StringComparison.Ordinal) && hold != previous.HoldTraffic)
        {
            RequireRestart();
            _log.Info("agent", "the hold of the traffic applies on the next connect");
        }

        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    private static int? ParseRange(string value, int min, int max) =>
        int.TryParse(value.Trim(), NumberStyles.Integer, CultureInfo.InvariantCulture, out var parsed)
        && parsed >= min && parsed <= max
            ? parsed
            : null;

    private async Task<IpcAck> SaveProfileOptionsAsync(
        string operation,
        IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var name = args.Count > 0 ? args[0] : string.Empty;
        var transport = _transports.GetValueOrDefault(name);
        var dns = _dns.GetValueOrDefault(name);
        var result = operation == IpcContract.OpSetXrayTun
            ? await ProfileChoiceCommands.SetXrayTunAsync(_store, args, ReadProfileTextAsync).ConfigureAwait(false)
            : await ProfileChoiceCommands.SetAsync(_store, args, ReadProfileTextAsync).ConfigureAwait(false);
        if (!result.Ok)
        {
            return result;
        }

        await RefreshTransportsAsync().ConfigureAwait(false);
        if (_active && _boundTarget == name &&
            (transport != _transports.GetValueOrDefault(name) || dns != _dns.GetValueOrDefault(name)))
        {
            RequireRestart();
        }

        PushSnapshot();
        return result;
    }

    private Task<string?> ReadProfileTextAsync(string name, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var text = _configs.GetValueOrDefault(name);
        return Task.FromResult(text);
    }

    private async Task RefreshTransportsAsync()
    {
        var transports = new Dictionary<string, ConfigTransport>(StringComparer.Ordinal);
        var dns = new Dictionary<string, ConfigDns>(StringComparer.Ordinal);
        foreach (var name in _configs.Keys.ToList())
        {
            if (await _store.GetConfigTransportAsync(name).ConfigureAwait(false) is { } transport)
            {
                transports[name] = transport;
            }

            if (await _store.GetConfigDnsAsync(name).ConfigureAwait(false) is { } held)
            {
                dns[name] = held;
            }
        }

        _transports = transports;
        _dns = dns;
        await RefreshOffersAsync().ConfigureAwait(false);
        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
    }

    // The servers of the configurations that hand out the releases.
    private IReadOnlyList<UpdateServer> UpdateServers()
    {
        var offered = _offered;
        return UpdateSources.Servers(OrderedNames().Select(name =>
            (name, offered.GetValueOrDefault(name, ServerOffer.None), _configs.GetValueOrDefault(name))));
    }

    // Reads another source or channel at once, so the window shows what it offers.
    private void RecheckUpdate()
    {
        PushSnapshot();
        _updater.Recheck();
    }

    // Reads what the servers of the configurations offer, as last kept.
    private async Task RefreshOffersAsync()
    {
        await _offerRefreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var offered = new Dictionary<string, ServerOffer>(StringComparer.Ordinal);
            foreach (var (name, text) in _configNames.Snapshot())
            {
                offered[name] = await _offers.OfferAsync(name, text, CancellationToken.None).ConfigureAwait(false);
            }

            _offered = offered;
        }
        finally
        {
            _offerRefreshGate.Release();
        }

        await RefreshTransportProxiesAsync().ConfigureAwait(false);
    }

    private async Task RefreshTransportProxiesAsync()
    {
        _transportProxies = await TransportProxyCatalog.For(_store).ListAsync().ConfigureAwait(false);
        var proxyState = await _store.GetTransportProxyStateAsync().ConfigureAwait(false);
        _transportSelections = proxyState.Selections.ToDictionary(one => one.Config,
            one => (one, TransportProxyCatalog.ReadFailoverPlan(proxyState, one, _configs.GetValueOrDefault(one.Config))), StringComparer.Ordinal);
    }

    // Every configuration with its text, for their servers to be asked what they offer.
    private IReadOnlyList<(string Config, string? Text)> OfferTargets() =>
        [.. _configNames.Snapshot().Select(entry => (entry.Key, (string?)entry.Value))];

    private async Task<IpcAck> ResetHelloCacheAsync(IReadOnlyList<string> args)
    {
        if (args.Count != 1 || !_configs.TryGetValue(args[0], out var text))
        {
            return new IpcAck(false, "unknown-config");
        }

        var connected = await _offers.OfferAsync(args[0], text, CancellationToken.None).ConfigureAwait(false);
        await ServerOfferStore.ResetAsync(_store, args[0], CancellationToken.None).ConfigureAwait(false);
        await RefreshOffersAsync().ConfigureAwait(false);
        PushSnapshot();
        _offers.WarmFresh(args[0], text, OfferChangedAsync, CancellationToken.None, connected);
        return Ok();
    }

    // Refreshes the proxy catalog from server offers.
    private async Task<IpcAck> RefreshProxyCatalogAsync(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return AskServers(new IpcAck(true, string.Empty));
        }

        if (args.Count != 1)
        {
            return new IpcAck(false, "bad-proxy-command");
        }

        try
        {
            var proxies = await _offers.RefreshProxiesAsync(args[0], OfferTargets(), OfferChangedAsync, CancellationToken.None).ConfigureAwait(false);
            await RefreshTransportProxiesAsync().ConfigureAwait(false);
            PushSnapshot();
            return new IpcAck(proxies.Failures.Count == 0, JsonSerializer.Serialize(
                proxies.Failures.Count == 0 ? (object)proxies.Items : proxies, IpcJson.Options));
        }
        catch (TransportProxyFault ex)
        {
            return new IpcAck(false, ex.Code);
        }
    }

    // Asks the servers again behind a configuration that was stored.
    private IpcAck AskServers(IpcAck ack)
    {
        if (ack.Ok)
        {
            _offers.Warm(OfferTargets(), OfferChangedAsync);
        }

        return ack;
    }

    // Asks the servers of the configurations a subscription or a bundle brought.
    private async Task<IpcAck> AskNewServersAsync(IpcAck ack)
    {
        await _offers.WarmUnaskedAsync(OfferTargets(), OfferChangedAsync, CancellationToken.None).ConfigureAwait(false);

        return ack;
    }

    // Refreshes the publications and the running transport.
    private Task OfferChangedAsync(string config)
    {
        _ = CheckConfigurationUpdatesAsync(config);
        return OfferSettingsChangedAsync(config);
    }

    private async Task OfferSettingsChangedAsync(string config)
    {
        var previous = _offered.GetValueOrDefault(config) ?? ServerOffer.None;
        var before = EffectiveTransport(config);
        await RefreshOffersAsync().ConfigureAwait(false);
        if (_active && string.Equals(_boundTarget, config, StringComparison.Ordinal))
        {
            var current = _offered.GetValueOrDefault(config) ?? ServerOffer.None;
            var after = EffectiveTransport(config) ?? ProfileDefaults.BuiltIn.Transport(config);
            if (ConfigTransportChanges.RequiresRestart(before, after)
                || after.AllowInbound && !previous.SettlesInbound(current))
            {
                RequireRestart();
            }
        }

        await RefreshRunningTransportAsync().ConfigureAwait(false);
        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
        var pickedList = await ConfigRouting.SelectedListAsync(_store, config).ConfigureAwait(false);
        _routingChoices.Remember(config, pickedList);
        if (string.Equals(config, _selectedTarget, StringComparison.Ordinal))
        {
            _selectedRoutingList = pickedList;
        }
        Save();
        await TakeStorePickAsync().ConfigureAwait(false);
        FindAppsLater();
        if (await KeepServerListsAsync(config).ConfigureAwait(false) && _active && string.Equals(_boundTarget, config, StringComparison.Ordinal))
        {
            RequireRestart();
            _log.Info("agent", "the routing list the server allows applies on the next connect");
        }

        await RefreshRoutingSummariesAsync().ConfigureAwait(false);
        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        PushSnapshot();
    }

    private async Task FollowSignalAsync(string config)
    {
        if (!_dialWanted || !_active || !string.Equals(config, _boundTarget, StringComparison.Ordinal)
            || VpnBridge.ReadRequest() is not { SessionId.Length: > 0 } request
            || !string.Equals(config, request.Name, StringComparison.Ordinal))
        {
            return;
        }

        var local = _transports.GetValueOrDefault(config);
        var offer = await _offers.OfferAsync(config, request.Config, CancellationToken.None).ConfigureAwait(false);
        var applied = ClientProfileSettings.Resolve(config, request.Config, local, null, offer);
        var allowSignal = applied.Transport?.AllowSignal != false;
        var signal = TunnelSignal.Of(offer, request.Config, request.Ipv6, allowSignal);
        if (signal is null || signal.Port == request.SignalPort && signal.AllowDisconnect == request.AllowSignalDisconnect
            && signal.Sources.SequenceEqual(request.SignalFrom ?? [], StringComparer.Ordinal))
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _signalRebuilding, request.SessionId, null) is not null)
        {
            return;
        }

        try
        {
            if (_dialWanted && VpnBridge.ReadRequest()?.SessionId == request.SessionId
                && !(await SetConnectionAsync("connect", config).ConfigureAwait(false)).Ok)
            {
                RequireRestart();
            }
        }
        finally
        {
            Interlocked.Exchange(ref _signalRebuilding, null);
        }
    }

    private async Task RefreshRunningTransportAsync(bool linkedOnly = false)
    {
        await _transportRefreshGate.WaitAsync().ConfigureAwait(false);
        try
        {
            var request = VpnBridge.ReadRequest();
            if (_disposed || !_active || request is null || !string.Equals(request.Name, _boundTarget, StringComparison.Ordinal))
            {
                return;
            }

            if (_configs.GetValueOrDefault(request.Name) == request.Config)
            {
                var version = Volatile.Read(ref _connectionVersion);
                var linked = await LinkedVpn.ExportAsync(_store, request.Name, request.Config, CancellationToken.None).ConfigureAwait(false);
                if (linkedOnly && linked is null)
                {
                    return;
                }

                var updated = VpnBridge.UpdateLinkedPlan(request, linked);
                if (updated?.Linked is not null)
                {
                    PublishConfirmedNode(updated, version);
                }
            }

            if (linkedOnly)
            {
                return;
            }

            if (request.ProxyCandidates is not null)
            {
                var candidates = await ProxyCandidatesAsync(request.Name, CancellationToken.None).ConfigureAwait(false);
                if (candidates is not null)
                {
                    VpnBridge.UpdateProxyCandidates(request.SessionId, request.Name, candidates);
                }
                else
                {
                    RequireRestart();
                }

                return;
            }

            var refresh = await TransportProxyRefresh.CreateAsync(_store, request.SessionId, request.Name,
                request.Config, request.TransportProxy).ConfigureAwait(false);
            if (refresh is null && request.TransportProxy is null
                && TransportProxyRefresh.LegacyFront(request.WsHost, request.WsPort, request.WsOffered) is { } front)
            {
                var offer = await _offers.OfferAsync(request.Name, request.Config, CancellationToken.None).ConfigureAwait(false);
                refresh = TransportProxyRefresh.CreateLegacy(request.SessionId, request.Name, request.Config,
                    request.TransportProxy, front, offer);
            }

            if (refresh is not null && VpnBridge.WriteTransportRefresh(refresh))
            {
                VpnBridge.RequestTransportRefresh(Application.Context);
            }
        }
        finally
        {
            _transportRefreshGate.Release();
        }
    }

    private async Task RefreshRunningTransportLaterAsync(bool linkedOnly = false)
    {
        try
        {
            await RefreshRunningTransportAsync(linkedOnly).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "the running transport definition was not refreshed", ex);
        }
    }

    // Takes the selected configuration's stored routing list.
    private async Task<bool> TakeStorePickAsync()
    {
        if (await ConfigRouting.SelectedListAsync(_store, _selectedTarget).ConfigureAwait(false) is not { } picked)
        {
            return false;
        }

        if (_selectedRoutingList is not null || !(await _store.ListRoutingListsAsync().ConfigureAwait(false)).Any(list => list.Id == picked))
        {
            return false;
        }

        _selectedRoutingList = picked;
        _routingChoices.Remember(_selectedTarget, picked);
        Save();
        MarkRoutingChanged(picked);

        return true;
    }

    // The files of the geo sources a server handed out are fetched in the background, then the lists take them.
    private async Task FetchOfferedAsync(IReadOnlyList<GeoSource> sources)
    {
        try
        {
            await RefreshGeoSourcesAsync().ConfigureAwait(false);
            foreach (var source in sources)
            {
                await UpdateOneSourceAsync(source).ConfigureAwait(false);
            }

            await AfterSourcesChangedAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("geo", "the sources the server handed out were not fetched", ex);
        }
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

    // The websocket front the tunnel of a configuration is carried to, while it is asked for.
    private async Task<IReadOnlyList<ResolvedTransportProxy>?> ProxyCandidatesAsync(string name, CancellationToken ct)
    {
        var catalog = TransportProxyCatalog.For(_store);
        var references = await catalog.FailoverAsync(name, ct).ConfigureAwait(false);
        if (references is null)
        {
            return null;
        }

        var candidates = new List<ResolvedTransportProxy>(references.Count);
        foreach (var reference in references)
        {
            try
            {
                candidates.Add(await catalog.ResolveCandidateAsync(name, reference, ct).ConfigureAwait(false));
            }
            catch (TransportProxyFault ex)
            {
                _log.Error("agent", $"{name}: proxy {reference.Source}/{reference.Id} was rejected ({ex.Code})", ex);
            }
        }

        return candidates;
    }

    private async Task<(ResolvedTransportProxy? Proxy, string Fault)> SelectedProxyAsync(string name)
    {
        try
        {
            return (await TransportProxyCatalog.For(_store).ResolveAsync(name).ConfigureAwait(false), "");
        }
        catch (Exception ex) when (ex is TransportProxyFault or InvalidDataException or JsonException)
        {
            _log.Error("agent", "the selected transport proxy could not be resolved", ex);
            return (null, ex is TransportProxyFault fault ? fault.Code : "proxy-catalog-invalid");
        }
    }

    private async Task<TransportProxyProbeResult> ProbeTransportAsync(CatalogTransportProxy record, CancellationToken ct)
    {
        if (!record.Legacy && record.Proxy.Transport == "quic")
        {
            var addresses = await PastTunnel.AddressesAsync(record.Proxy.Host, ct).ConfigureAwait(false);
            var result = new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-no-address");
            foreach (var address in addresses.DistinctBy(address => address.AddressFamily))
            {
                result = await NativeProxyProbe.CheckAsync(ProxyRuntimeProfile.Probe(record.Proxy, address),
                    PastTunnel.BypassProxyDescriptor, ct).ConfigureAwait(false);
                if (result.Fault is not ("proxy-no-answer" or "proxy-unavailable"))
                {
                    return result;
                }
            }

            return result;
        }

        return await TransportProxyProbes.CheckAsync(record, ct, bypass: PastTunnel.BypassProxy, connect: PastTunnel.ConnectProxyAsync,
            legacyConfig: record.Legacy ? _configs.GetValueOrDefault(record.LegacyPublisher) : null,
            resolveAddresses: PastTunnel.AddressesAsync).ConfigureAwait(false);
    }

    private Task<TransportProxyProbeResult> ProbeTransportTargetAsync(ResolvedTransportProxy selected, CancellationToken ct) =>
        selected.Record.Proxy.Transport == "quic" ? ProbeTransportAsync(selected.Record, ct)
            : TransportProxyProbes.CheckAsync(selected.Record, ct, bypass: PastTunnel.BypassProxy, connect: PastTunnel.ConnectProxyAsync,
                legacyConfig: selected.Record.Legacy ? _configs.GetValueOrDefault(selected.Record.LegacyPublisher) : null,
                target: new ProxyDestination(selected.TargetHost, selected.TargetPort), resolveAddresses: PastTunnel.AddressesAsync);

    // What the server of the selected configuration offers; it is asked again behind the answer.
    private async Task<IpcAck> ServerOfferAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var config = _selectedTarget ?? string.Empty;
        var text = _configs.GetValueOrDefault(config);
        _offers.Warm([(config, text)], OfferChangedAsync);

        return new IpcAck(true, OfferReply.Render(config, await _offers.OfferAsync(config, text, CancellationToken.None).ConfigureAwait(false)));
    }

    // Where the send leg uploads to, and whether that is the server of the selected configuration.
    private async Task<(string Url, bool Own)> UploadAsync(string path, string chosen, CancellationToken ct)
    {
        if (chosen.Length > 0 || _selectedTarget is not { Length: > 0 } config)
        {
            return (chosen, false);
        }

        return ServerOffers.Upload(chosen, await _offers.SpeedAsync(config, _configs.GetValueOrDefault(config), ct).ConfigureAwait(false), path);
    }

    // Reads the configurations from this agent's own JSON once, whichever comes first: the window or a command.
    private void EnsureLoaded()
    {
        lock (_loadGate)
        {
            if (_loaded)
            {
                return;
            }

            _loaded = true;
            Load();
            _updater.RememberTestChannel();
            if (_updater.Settle())
            {
                Save();
            }
        }
    }

    private IReadOnlyDictionary<string, ConfigurationUpdate?> _configurationUpdates = new Dictionary<string, ConfigurationUpdate?>();

    private async Task RefreshSubscriptionMembersAsync()
    {
        var members = new Dictionary<string, SubscriptionMember>(StringComparer.Ordinal);
        foreach (var member in await _store.ListSubscriptionMembersAsync(null).ConfigureAwait(false))
        {
            members[member.ConfigName] = member;
        }

        var updates = new Dictionary<string, ConfigurationUpdate?>(StringComparer.Ordinal);
        foreach (var name in members.Keys)
        {
            updates[name] = await ConfigurationUpdates.ReadAsync(_store, name, CancellationToken.None).ConfigureAwait(false);
        }
        _configurationUpdates = updates;
        var previousMembers = Interlocked.Exchange(ref _members, members);
        var subscriptions = await _store.ListSubscriptionsAsync().ConfigureAwait(false);
        _subscriptionStamp = SubscriptionStamp.Compute(subscriptions, members.Values);
        _stale = subscriptions.Where(item => item.Stale)
            .ToDictionary(item => item.Name, item => item.Offered, StringComparer.Ordinal);

        var dates = subscriptions.Select(item => (item.Name, item.IntervalHours, item.CheckedAt, item.Offered)).ToArray();
        var previous = Interlocked.Exchange(ref _subscriptionDates, dates);
        var changed = !previous.SequenceEqual(dates);
        if (changed)
        {
            _subscriptionSchedule.Notify();
        }

        if (changed || previousMembers.Count != members.Count
            || members.Any(item => previousMembers.GetValueOrDefault(item.Key) != item.Value))
        {
            _linkedSubscriptions.SignalChange();
        }
    }

    // Stores the selected configuration's routing list.
    private async Task<IpcAck> AssignRoutingAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var listArg = args.Count > 0 ? args[0] : "none";
        var picked = string.Equals(listArg, "none", StringComparison.OrdinalIgnoreCase)
            || !long.TryParse(listArg, NumberStyles.Integer, CultureInfo.InvariantCulture, out var listId)
                ? null
                : (long?)listId;
        if (picked is { } id && await _store.GetRoutingListStampAsync(id).ConfigureAwait(false) is null)
        {
            return Fail();
        }

        var target = _selectedTarget;
        var text = target is null ? null : _configs.GetValueOrDefault(target);
        var refusal = await ServerListsOnly.AssignmentRefusalAsync(
            _store, target, text, picked, CancellationToken.None).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var names = await Task.Run(async () => (
            From: await ListNameAsync(_selectedRoutingList).ConfigureAwait(false),
            To: await ListNameAsync(picked).ConfigureAwait(false))).ConfigureAwait(false);

        // The list in force picked again changes nothing the tunnel carries, and raising it again would only open a
        // gap where its traffic goes past it; a pending edit still asks for the fresh tunnel it needs.
        var same = picked == _selectedRoutingList && !_restartRequired;
        Journal(SwitchLog.RoutingList(names.From, names.To));
        _selectedRoutingList = picked;
        _routingChoices.Remember(_selectedTarget, picked);
        await ConfigRouting.SelectListAsync(_store, _selectedTarget, picked).ConfigureAwait(false);
        Save();
        PushSnapshot();
        if (_active && !same && string.Equals(_selectedTarget, _boundTarget, StringComparison.Ordinal))
        {
            _ = SetConnectionAsync("connect");
        }

        return Ok();
    }

    // The plan the session routes by stays on disk while the list, its settings and the session around it hold:
    // unfolding a large list costs seconds, and a switch back to a list already seen would pay them again.
    private async Task<(string Mode, string[] Packages, string[] Bypass, bool Rebuilt)> RaiseSessionPlanAsync(bool useRouter, bool isXray)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var stamp = AppFinds.ExpandStamp(await ReadListStampAsync().ConfigureAwait(false), _appFinds);
        var settings = await ReadListSettingsAsync().ConfigureAwait(false);
        var filters = isXray && useRouter && stamp is not null ? TrafficFilter.ReadBlocked(stamp.Rules) : [];
        var matchAppsInXray = PerAppSupported && filters.Count > 0;
        var split = matchAppsInXray
            ? (Mode: "off", Packages: Array.Empty<string>(), Bypass: Array.Empty<string>())
            : AppSplit(stamp, settings, useRouter);
        var mark = RoutingPlanStamp.Of(stamp, settings, InboundRanges(), useRouter, PerAppSupported, _routeTtl, _splitLimit);
        if (isXray)
        {
            mark = "xray:" + mark;
        }

        if (VpnBridge.PlanExists() && string.Equals(VpnBridge.ReadPlanStamp(), mark, StringComparison.Ordinal))
        {
            _planAttributed ??= VpnBridge.ReadPlan().TunnelApps.Count > 0;
            return (split.Mode, split.Packages, split.Bypass, false);
        }

        VpnBridge.WritePlanStamp(string.Empty);
        var plan = await BuildPlanAsync(useRouter, filters, matchAppsInXray).ConfigureAwait(false);
        _planAttributed = plan.TunnelApps.Count > 0;
        if (VpnBridge.WritePlan(plan))
        {
            VpnBridge.WritePlanStamp(mark);
        }

        return (split.Mode, split.Packages, split.Bypass, true);
    }

    // Применяет настройки сервера к параметрам подключения.
    private ConfigTransport? EffectiveTransport(string name)
    {
        var local = _transports.GetValueOrDefault(name);
        var text = _configs.GetValueOrDefault(name);
        var offer = _offered.GetValueOrDefault(name);
        return ClientProfileSettings.Resolve(name, text, local, null, offer).Transport;
    }

    private long? RoutedList
    {
        get
        {
            var target = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
            if (target is { Length: > 0 })
            {
                var transport = EffectiveTransport(target);
                if (!ConfigRouting.Allowed(transport))
                {
                    return null;
                }
            }

            return _routingChoices.For(target);
        }
    }

    // Поколение и правила выбранного списка, без развёрнутых корзин.
    private async Task<RoutingListStamp?> ReadListStampAsync() =>
        RoutedList is { } listId ? await _store.GetRoutingListStampAsync(listId).ConfigureAwait(false) : null;

    // Настройки движения выбранного списка.
    private async Task<RoutingSettings?> ReadListSettingsAsync() =>
        RoutedList is { } listId ? await _store.GetRoutingSettingsAsync(listId).ConfigureAwait(false) : null;

    // Соединение приписывается своему владельцу начиная с Android 10.
    private static bool PerAppSupported => Build.VERSION.SdkInt >= BuildVersionCodes.Q;

    // Приложения, которым отдан туннель, и те, что идут мимо него.
    private static (string Mode, string[] Packages, string[] Bypass) AppSplit(RoutingListStamp? list, RoutingSettings? settings, bool useRouter)
    {
        if (list is null || !useRouter)
        {
            return ("off", [], []);
        }

        var bypass = AppPackages(RuleApps(list.Rules, RouteRole.Direct));
        if (settings is { UseGlobalProxy: true })
        {
            return ("off", [], bypass);
        }

        var packages = AppPackages(RuleApps(list.Rules, RouteRole.Proxy));
        return packages.Length > 0 ? ("include", packages, bypass) : ("off", [], bypass);
    }

    // Значения правил приложений одной корзины.
    private static IReadOnlyList<string> RuleApps(IReadOnlyList<GeoRule> rules, RouteRole role) =>
        [.. rules.Where(rule => rule.Kind == GeoRuleKind.App && rule.Role == role).Select(rule => rule.Value)];

    // The rules the session routes by. Addresses stay ranges and names stay names: a name resolved to a fresh
    // address keeps its verdict, which a set of host routes fixed at connect never could.
    private async Task<GeoRoutingPlan> BuildPlanAsync(
        bool useRouter,
        IReadOnlyList<TrafficFilter> filters,
        bool matchAppsInXray)
    {
        if (RoutedList is not { } listId)
        {
            return GeoRoutingPlan.Full with { UseRouter = useRouter };
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var stored = await _store.GetRoutingListAsync(listId).ConfigureAwait(false);
        if (stored is null)
        {
            return GeoRoutingPlan.Full;
        }

        var list = AppFinds.Expand(stored, _appFinds);

        var settings = await _store.GetRoutingSettingsAsync(listId).ConfigureAwait(false);
        // Inbound access rides the tunnel bucket: the tun then carries those ranges and the router sends the answers back.
        var proxyRoutes = new List<string>(list.Routes);
        foreach (var inbound in InboundRanges())
        {
            if (!proxyRoutes.Contains(inbound))
            {
                proxyRoutes.Add(inbound);
            }
        }

        var excludedRoutes = new List<string>();
        var excludedDomains = new List<GeoDomain>();
        SplitExclusions(settings?.Exclusions, excludedRoutes, excludedDomains);
        var directRoutes = new List<string>(list.DirectRoutes);
        directRoutes.AddRange(excludedRoutes);
        var directDomains = new List<GeoDomain>(list.DirectDomains);
        directDomains.AddRange(excludedDomains);

        // The share of the route table: every rule weighed apart, in the order of the list, the exclusions of the
        // settings last. A rule heavier than half the threshold and the ones past it are decided on the fly.
        var unfolded = await _geo.UnfoldEachAsync(list.Rules).ConfigureAwait(false);
        var weights = unfolded.Select(rule => rule.Weight).ToList();
        weights.Add(SplitBudget.Weight(excludedRoutes.Count, excludedDomains.Count));
        var share = SplitBudget.Share(weights, _splitLimit);
        var heldRoutes = new List<string>(InboundRanges());
        var heldDomains = new List<GeoDomain>();
        for (var i = 0; i < unfolded.Count; i++)
        {
            if (share.Held[i])
            {
                heldRoutes.AddRange(unfolded[i].Routes);
                heldDomains.AddRange(unfolded[i].Domains);
            }
        }

        if (share.Held[^1])
        {
            heldRoutes.AddRange(excludedRoutes);
            heldDomains.AddRange(excludedDomains);
        }

        // An application the list names rides the tunnel wherever no rule decided for the destination: behind the
        // relay the owner of every connection is named, so the rules keep deciding for everyone and the
        // applications only add to them. The relay stands where the list carries or blocks anything of its own, a
        // part of it is decided on the fly or every datagram is carried; a list of applications alone restricts the
        // tunnel itself to them, which is what the whole tunnel below stands for, and no other application is shown
        // a vpn.
        var apps = AppPackages(list.Apps);
        var perApp = settings is not { UseGlobalProxy: true } && useRouter && apps.Length > 0;
        var own = proxyRoutes.Count + list.Domains.Count + list.BlockRoutes.Count + list.BlockDomains.Count > 0;
        var attributed = PerAppSupported && (own || matchAppsInXray || share.AnyLive || settings is { AllUdp: true, UseGlobalProxy: false });
        if (perApp && own && !PerAppSupported)
        {
            _log.Warn("geo", $"routing '{list.Name}': this Android names no owner of a connection, so the rules of the "
                + "list ride with its applications alone");
        }
        var directApps = matchAppsInXray ? AppPackages(list.DirectApps) : [];
        var plan = new GeoRoutingPlan(
            proxyRoutes,
            directRoutes,
            list.BlockRoutes,
            list.Domains,
            directDomains,
            list.BlockDomains,
            settings is { UseGlobalProxy: true } || (perApp && !attributed),
            settings is { AllUdp: true, UseGlobalProxy: false },
            _routeTtl)
        {
            TunnelApps = perApp && attributed ? apps : [],
            DirectApps = directApps,
            BlockedTraffic = filters,
            UseRouter = useRouter,
            SplitLimit = _splitLimit,
            Live = share.AnyLive,
            HeldRoutes = share.AnyLive ? heldRoutes : [],
            HeldDomains = share.AnyLive ? heldDomains : [],
            HeldWeight = share.HeldWeight,
            LiveWeight = share.LiveWeight,
        };

        // A list that decides nothing would leave every destination off the tunnel; the whole tunnel is the safer read.
        if (!plan.HasRules && !perApp && filters.Count == 0)
        {
            _log.Warn("geo", $"routing '{list.Name}': the list decides nothing, running the full tunnel instead");
            return GeoRoutingPlan.Full;
        }

        _log.Info("geo", $"routing '{list.Name}': {plan.ProxyRoutes.Count}/{plan.DirectRoutes.Count}/{plan.BlockRoutes.Count} ranges, "
            + $"{plan.ProxyDomains.Count}/{plan.DirectDomains.Count}/{plan.BlockDomains.Count} names, "
            + ModeName(perApp ? apps.Length : 0, attributed, plan.FullTunnel)
            + (plan.AllUdp ? ", all udp tunneled" : string.Empty)
            + (share.AnyLive ? $", {share.LiveWeight} of {share.HeldWeight + share.LiveWeight} entries decided on the fly" : string.Empty));
        return plan;
    }

    // Ranges the tunnel may reach this device from; empty unless the target answers what arrives from it.
    private IReadOnlyList<string> InboundRanges()
    {
        var name = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
        if (name is not { Length: > 0 }
            || EffectiveTransport(name) is not { AllowInbound: true } transport
            || !_configs.TryGetValue(name, out var text))
        {
            return [];
        }

        return TunnelInbound.Of(text, transport, _offered.GetValueOrDefault(name));
    }

    // How the session reads in the log: rules deciding each destination with the named applications added to them,
    // the tunnel restricted to those applications, everything tunneled, or the rules alone.
    private static string ModeName(int apps, bool attributed, bool fullTunnel)
    {
        if (apps > 0)
        {
            return attributed
                ? $"split, {apps} application(s) tunneled on top of the rules"
                : "per-app tunnel";
        }

        return fullTunnel ? "full tunnel" : "split";
    }

    // Splits the free-text exclusions into what the router classifies: an address becomes a direct range, anything
    // else a direct name.
    private static void SplitExclusions(string? text, List<string> routes, List<GeoDomain> domains)
    {
        if (string.IsNullOrWhiteSpace(text))
        {
            return;
        }

        var separators = new[] { ',', ';', '\n', '\r', ' ', '\t' };
        foreach (var token in text.Split(separators, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var slash = token.IndexOf('/');
            var head = slash < 0 ? token : token[..slash];
            if (System.Net.IPAddress.TryParse(head, out _))
            {
                routes.Add(token);
            }
            else
            {
                domains.Add(new GeoDomain(GeoDomainKind.Domain, token, Named: true));
            }
        }
    }

    private static (long? ListId, bool UseRouting) ParseRouting(string raw)
    {
        var bar = raw.IndexOf('|');
        var idPart = bar < 0 ? raw : raw[..bar];
        var useRouting = bar >= 0 && bar + 1 < raw.Length && raw[(bar + 1)..] == "1";
        return long.TryParse(idPart, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? (id, useRouting) : (null, false);
    }

    private static int SubscriptionInterval(string? value)
    {
        return int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            ? Math.Clamp(hours, SettingKeys.SubscriptionIntervalMinHours, SettingKeys.SubscriptionIntervalMaxHours)
            : DefaultSubscriptionIntervalHours;
    }

    private static int GeoInterval(string? value) =>
        int.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var hours)
            ? Math.Clamp(hours, MinGeoIntervalHours, MaxGeoIntervalHours)
            : 24;

    private static bool IsOn(string value) =>
        string.Equals(value, "on", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "1", StringComparison.Ordinal)
        || string.Equals(value, "true", StringComparison.OrdinalIgnoreCase)
        || string.Equals(value, "yes", StringComparison.OrdinalIgnoreCase);

    private void Load()
    {
        try
        {
            if (!System.IO.File.Exists(_storePath))
            {
                return;
            }

            using var document = JsonDocument.Parse(System.IO.File.ReadAllText(_storePath));
            LoadMap(document.RootElement, "Configs", _configs);
            _order = [.. _configs.Keys];
            if (document.RootElement.TryGetProperty("SelectedRouting", out var selectedList)
                && selectedList.ValueKind == JsonValueKind.Number
                && selectedList.TryGetInt64(out var listId))
            {
                _selectedRoutingList = listId;
            }

            if (document.RootElement.TryGetProperty("LogLevel", out var level) && level.ValueKind == JsonValueKind.String)
            {
                _logLevel = KnownLogLevel(level.GetString() ?? "info");
            }

            if (document.RootElement.TryGetProperty("RouteLog", out var route))
            {
                _routeLog = route.ValueKind == JsonValueKind.True;
            }

            if (document.RootElement.TryGetProperty("DirectTcp", out var directTcp)
                && directTcp.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _directTcp = directTcp.ValueKind == JsonValueKind.True;
            }

            if (document.RootElement.TryGetProperty("ExcludeRoutes", out var excludeRoutes)
                && excludeRoutes.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _excludeRoutes = excludeRoutes.ValueKind == JsonValueKind.True;
            }

            if (document.RootElement.TryGetProperty("LocalInTunnel", out var localInTunnel)
                && localInTunnel.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _localInTunnel = localInTunnel.ValueKind == JsonValueKind.True;
            }

            if (document.RootElement.TryGetProperty("TunnelNotice", out var tunnelNotice)
                && tunnelNotice.ValueKind == JsonValueKind.String)
            {
                _tunnelNotice = TunnelNoticeModes.Known(tunnelNotice.GetString());
            }

            if (document.RootElement.TryGetProperty("UpdateChannel", out var channel) && channel.ValueKind == JsonValueKind.String)
            {
                _updater.PickedChannel = UpdateChannels.Of(channel.GetString(), string.Empty);
            }

            if (document.RootElement.TryGetProperty("TestUpdateUrl", out var testUrl) && testUrl.ValueKind == JsonValueKind.String)
            {
                _updater.TestUpdateUrl = TestUpdateFeed.BaseUrl(testUrl.GetString()) ?? TestUpdateFeed.DefaultBaseUrl;
            }

            if (document.RootElement.TryGetProperty("UpdateSource", out var source) && source.ValueKind == JsonValueKind.String)
            {
                _updater.Choice = UpdateSources.Choice(source.GetString()) ?? string.Empty;
            }

            if (document.RootElement.TryGetProperty("UpdateOrigin", out var origin) && origin.ValueKind == JsonValueKind.String)
            {
                _updater.Origin = UpdateOrigin.Read(origin.GetString()) ?? UpdateOrigin.Baked;
            }

            if (document.RootElement.TryGetProperty("UpdateHanded", out var handed) && handed.ValueKind == JsonValueKind.String)
            {
                _updater.Handed = UpdateOrigin.Read(handed.GetString());
            }

            if (document.RootElement.TryGetProperty("RouteTtl", out var ttl)
                && ttl.ValueKind == JsonValueKind.Number
                && SettingKeys.TryParseRouteTtl(ttl.GetRawText(), out var seconds))
            {
                _routeTtl = seconds;
            }

            if (document.RootElement.TryGetProperty("SplitLimit", out var storedSplit)
                && storedSplit.ValueKind == JsonValueKind.Number
                && SettingKeys.TryParseSplitRouteLimit(storedSplit.GetRawText(), out var storedLimit))
            {
                _splitLimit = storedLimit;
            }

            if (document.RootElement.TryGetProperty("GeoAutoCheck", out var geoAuto)
                && geoAuto.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _geoAutoCheck = geoAuto.ValueKind == JsonValueKind.True;
            }

            if (document.RootElement.TryGetProperty("GeoCheckInterval", out var geoInterval)
                && geoInterval.ValueKind == JsonValueKind.Number)
            {
                _geoCheckIntervalHours = GeoInterval(geoInterval.GetRawText());
            }

            if (document.RootElement.TryGetProperty("DialWanted", out var dial)
                && (dial.ValueKind == JsonValueKind.True || dial.ValueKind == JsonValueKind.False))
            {
                _dialWanted = dial.GetBoolean();
            }

            if (document.RootElement.TryGetProperty("SubscriptionAutoRefresh", out var subAuto)
                && subAuto.ValueKind is JsonValueKind.True or JsonValueKind.False)
            {
                _subscriptionAutoRefresh = subAuto.ValueKind == JsonValueKind.True;
            }

            if (document.RootElement.TryGetProperty("SubscriptionInterval", out var subInterval)
                && subInterval.ValueKind == JsonValueKind.Number)
            {
                _subscriptionIntervalHours = SubscriptionInterval(subInterval.GetRawText());
            }

            if (document.RootElement.TryGetProperty("GeoCheckedAt", out var geoChecked)
                && geoChecked.ValueKind == JsonValueKind.String
                && DateTimeOffset.TryParse(geoChecked.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var checkedAt))
            {
                _geoCheckedAt = checkedAt;
            }

            if (document.RootElement.TryGetProperty("Proxy", out var proxy) && proxy.ValueKind == JsonValueKind.Object)
            {
                _proxyOptions = ReadProxy(proxy);
                // The tunnel runs in its own process and listens by its own copy; a restored library brings it back.
                VpnBridge.WriteProxy(_proxyOptions);
            }

            var target = document.RootElement.TryGetProperty("Selected", out var selected) && selected.ValueKind == JsonValueKind.String
                ? selected.GetString()
                : null;
            target = CarryProfile(document.RootElement, target);

            // A selection outliving the config it names would refuse every connect with nothing to point at.
            if (target is { Length: > 0 } && _configs.ContainsKey(target))
            {
                _selectedTarget = target;
            }

            _routingChoices = document.RootElement.TryGetProperty("ConfigRouting", out var choices)
                && choices.ValueKind == JsonValueKind.Object
                    ? JsonSerializer.Deserialize<ConfigRoutingMemory>(choices.GetRawText()) ?? new ConfigRoutingMemory { Default = _selectedRoutingList }
                    : new ConfigRoutingMemory { Default = _selectedRoutingList };
            _routingChoices.Seed(_configs.Keys);
            _selectedRoutingList = _routingChoices.For(_selectedTarget);
        }
        catch (Exception)
        {
        }
    }

    // One-time move off named profiles: the selected profile (else any) hands its config to the selection and its
    // routing list to the global one; the rest of the pairings are lost. Save() drops both maps, so this runs once.
    private string? CarryProfile(JsonElement root, string? target)
    {
        if (!root.TryGetProperty("Profiles", out var profiles) || profiles.ValueKind != JsonValueKind.Object)
        {
            return target;
        }

        var carried = default(string);
        foreach (var entry in profiles.EnumerateObject())
        {
            if (carried is null || string.Equals(entry.Name, target, StringComparison.Ordinal))
            {
                carried = entry.Name;
            }
        }

        if (carried is null)
        {
            return target;
        }

        if (root.TryGetProperty("Routing", out var routing)
            && routing.ValueKind == JsonValueKind.Object
            && routing.TryGetProperty(carried, out var raw)
            && raw.ValueKind == JsonValueKind.String)
        {
            var (listId, useRouting) = ParseRouting(raw.GetString() ?? string.Empty);
            if (useRouting && listId is not null)
            {
                _selectedRoutingList = listId;
            }
        }

        var bound = profiles.GetProperty(carried);
        return bound.ValueKind == JsonValueKind.String && bound.GetString() is { Length: > 0 } config ? config : target;
    }

    private static void LoadMap(JsonElement root, string name, Dictionary<string, string> into)
    {
        if (!root.TryGetProperty(name, out var map) || map.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        foreach (var entry in map.EnumerateObject())
        {
            if (entry.Value.ValueKind == JsonValueKind.String)
            {
                into[entry.Name] = entry.Value.GetString() ?? string.Empty;
            }
        }
    }

    private void Save() => TrySave();

    private bool TrySave()
    {
        lock (_saveGate)
        {
            try
            {
                var saved = _configNames.Snapshot(configs =>
                {
                    _routingChoices.Remember(_selectedTarget, _selectedRoutingList);
                    _routingChoices.Seed(configs.Keys);
                    var names = _order.Where(configs.ContainsKey).ToList();
                    names.AddRange(configs.Keys.Where(name => !names.Contains(name)));
                    return new
                    {
                        Configs = configs,
                        Names = names,
                        Selected = _selectedTarget,
                        Routing = _selectedRoutingList,
                        Choices = new ConfigRoutingMemory
                        {
                            Default = _routingChoices.Default,
                            Choices = new Dictionary<string, long?>(_routingChoices.Choices, StringComparer.Ordinal),
                        },
                    };
                });
                var builder = new System.Text.StringBuilder();
                builder.Append("{\"Configs\":");
                AppendMap(builder, saved.Names, saved.Configs);
                builder.Append(",\"LogLevel\":").Append(JsonSerializer.Serialize(_logLevel));
                builder.Append(",\"RouteLog\":").Append(_routeLog ? "true" : "false");
                builder.Append(",\"DirectTcp\":").Append(_directTcp ? "true" : "false");
                builder.Append(",\"ExcludeRoutes\":").Append(_excludeRoutes ? "true" : "false");
                builder.Append(",\"LocalInTunnel\":").Append(_localInTunnel ? "true" : "false");
                builder.Append(",\"TunnelNotice\":").Append(JsonSerializer.Serialize(_tunnelNotice));
                builder.Append(",\"RouteTtl\":").Append(_routeTtl);
                builder.Append(",\"SplitLimit\":").Append(_splitLimit);
                builder.Append(",\"UpdateChannel\":").Append(JsonSerializer.Serialize(_updater.PickedChannel));
                builder.Append(",\"TestUpdateUrl\":").Append(JsonSerializer.Serialize(_updater.TestUpdateUrl));
                builder.Append(",\"UpdateSource\":").Append(JsonSerializer.Serialize(_updater.Choice));
                builder.Append(",\"UpdateOrigin\":").Append(JsonSerializer.Serialize(_updater.Origin.Write()));
                builder.Append(",\"UpdateHanded\":").Append(JsonSerializer.Serialize(_updater.Handed?.Write() ?? string.Empty));
                builder.Append(",\"GeoAutoCheck\":").Append(_geoAutoCheck ? "true" : "false");
                builder.Append(",\"GeoCheckInterval\":").Append(_geoCheckIntervalHours);
                builder.Append(",\"GeoCheckedAt\":").Append(JsonSerializer.Serialize(_geoCheckedAt.ToString("O", CultureInfo.InvariantCulture)));
                builder.Append(",\"SubscriptionAutoRefresh\":").Append(_subscriptionAutoRefresh ? "true" : "false");
                builder.Append(",\"SubscriptionInterval\":").Append(_subscriptionIntervalHours);
                builder.Append(",\"Proxy\":").Append(JsonSerializer.Serialize(_proxyOptions));
                builder.Append(",\"DialWanted\":").Append(_dialWanted ? "true" : "false");
                builder.Append(",\"Selected\":").Append(JsonSerializer.Serialize(saved.Selected));
                builder.Append(",\"SelectedRouting\":").Append(saved.Routing?.ToString(CultureInfo.InvariantCulture) ?? "null");
                builder.Append(",\"ConfigRouting\":").Append(JsonSerializer.Serialize(saved.Choices));
                builder.Append('}');
                var next = _storePath + ".tmp";
                System.IO.File.WriteAllText(next, builder.ToString());
                System.IO.File.Move(next, _storePath, overwrite: true);
                return true;
            }
            catch (Exception ex)
            {
                _log.Error("agent", "saving the Android state failed", ex);
                return false;
            }
        }
    }

    private static void AppendMap(System.Text.StringBuilder builder, List<string> names, Dictionary<string, string> map)
    {
        builder.Append('{');
        var first = true;
        foreach (var name in names)
        {
            if (!first)
            {
                builder.Append(',');
            }

            first = false;
            builder.Append(JsonSerializer.Serialize(name)).Append(':').Append(JsonSerializer.Serialize(map[name]));
        }

        builder.Append('}');
    }

    // Renames a config in place, carrying its text, its stored settings, the selection and the live latch with it.
    // Imports a config from a file the caller names; the text path is import-config's.
    private async Task<IpcAck> AddConfigAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0].Length == 0 || args[1].Length == 0)
        {
            return Fail();
        }

        try
        {
            var text = await System.IO.File.ReadAllTextAsync(args[1]).ConfigureAwait(false);
            return await DispatchAsync(new IpcCommand(IpcContract.OpImportConfig, [args[0], text])).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("agent", $"the configuration file '{args[1]}' could not be read", ex);
            return new IpcAck(false, ex.Message);
        }
    }

    // Duplicates a config into an independent copy: its text, its transport and its geo settings.
    private async Task<IpcAck> CopyConfigAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || args[0].Length == 0 || args[1].Trim().Length == 0)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var source = args[0];
        var destination = args[1].Trim();
        using var claimed = TryClaimConfigNames([source, destination], out var busy);
        if (claimed is null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", busy ?? destination));
        }

        if (claimed.Read(source) is not { } text)
        {
            return Fail();
        }

        if (!claimed.Write(destination, text, true))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", destination));
        }

        _routingChoices.Remember(destination, _routingChoices.For(source));
        Save();
        await ConfigRouting.SelectListAsync(_store, destination, _routingChoices.For(source)).ConfigureAwait(false);
        if (await _store.GetConfigTransportAsync(source).ConfigureAwait(false) is { } transport)
        {
            await _store.SetConfigTransportAsync(transport with { Name = destination }).ConfigureAwait(false);
        }

        if (await _store.GetTunnelGeoAsync(source).ConfigureAwait(false) is { } geo)
        {
            await _store.SaveTunnelGeoAsync(geo with { Name = destination }).ConfigureAwait(false);
        }

        await TransportProxyPortability.ApplyAsync(_store, destination,
            await TransportProxyPortability.ExportAsync(_store, source).ConfigureAwait(false)).ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
        return new IpcAck(true, IpcMessage.Key("Agent_ConfigCopied", destination));
    }

    // Stores a config's own geo rules; the session takes them at the next connect.
    private async Task<IpcAck> SetGeoAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2 || !_configs.ContainsKey(args[0]))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        try
        {
            await EnsureGeoFilesAsync().ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Warn("geo", $"the rules are expanded against the geo files at hand: {ex}");
        }

        var (rules, routes, domains, skipped) = await _geo.ApplyAsync(args[0], IsOn(args[1]), [.. args.Skip(2)]).ConfigureAwait(false);
        PushSnapshot();
        var summary = $"saved: {rules} rules, {routes} routes, {domains} domains";
        return new IpcAck(true, skipped > 0
            ? $"{summary}, {skipped} tokens ignored (applies on reconnect)"
            : $"{summary} (applies on reconnect)");
    }

    // The private networks and hosts the stored configurations reach, each behind the name of the one reaching it
    // and a tab.
    private List<string> ConfigSubnets()
    {
        var lines = new List<string>();
        foreach (var name in OrderedNames())
        {
            foreach (var network in PrivateNetworks.Reachable(_configs[name]))
            {
                lines.Add($"{name}\t{network}");
            }
        }

        return lines;
    }

    // Asks every source whether its remote file changed, without downloading it.
    private async Task<IpcAck> CheckSourcesAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        if (_geoSources.Count == 0)
        {
            return new IpcAck(true, IpcMessage.Key("Agent_NoSourcesToCheck"));
        }

        var available = 0;
        foreach (var source in _geoSources.ToList())
        {
            if (await CheckOneSourceAsync(source).ConfigureAwait(false) == GeoUpdateChecker.Status.Available)
            {
                available++;
            }
        }

        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        PushSnapshot();
        return new IpcAck(true, available == 0
            ? IpcMessage.Key("Agent_CheckedNoUpdates", _geoSources.Count)
            : IpcMessage.Key("Agent_CheckedUpdatesAvailable", _geoSources.Count, available));
    }

    private async Task<IpcAck> CheckSourceAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || args[0].Length == 0)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var source = _geoSources.FirstOrDefault(entry => string.Equals(entry.Name, args[0], StringComparison.Ordinal));
        if (source is null)
        {
            return Fail();
        }

        var status = await CheckOneSourceAsync(source).ConfigureAwait(false);
        await RefreshGeoSourcesAsync().ConfigureAwait(false);
        PushSnapshot();
        return new IpcAck(true, status switch
        {
            GeoUpdateChecker.Status.Available => IpcMessage.Key("Agent_SourceUpdateAvailable", source.Name),
            GeoUpdateChecker.Status.UpToDate => IpcMessage.Key("Agent_SourceUpToDate", source.Name),
            _ => IpcMessage.Key("Agent_SourceCheckFailed", source.Name),
        });
    }

    // Checks one source under its own ceiling; an unreachable host must not hold the command.
    private async Task<GeoUpdateChecker.Status> CheckOneSourceAsync(GeoSource source)
    {
        try
        {
            using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(10));
            var status = await _geoChecker.CheckAsync(source, budget.Token).ConfigureAwait(false);
            if (status != GeoUpdateChecker.Status.Unknown)
            {
                await _store.SetGeoUpdateAvailableAsync(source.Name, status == GeoUpdateChecker.Status.Available).ConfigureAwait(false);
            }

            return status;
        }
        catch (System.OperationCanceledException)
        {
            return GeoUpdateChecker.Status.Unknown;
        }
        catch (Exception ex)
        {
            _log.Failure("geo", $"'{source.Name}' could not be checked for a newer file; the copy at hand stays in use", NetworkFailure.Address(source.Url), ex);
            return GeoUpdateChecker.Status.Unknown;
        }
    }

    // Программы устройства, которые может назвать правило по приложению.
    private static IpcAck ListProcesses()
    {
        var rows = AppCensus.List(Application.Context)
            .Select(app => string.Join('\t', "app", app.Label, app.Package, $"app:pkg={app.Package}"));
        return new IpcAck(true, string.Join('\n', rows));
    }

    // The ladder, as far as a phone can measure it: the socket cannot be excused from the tunnel outside the
    // service that owns it, so the leg under the tunnel is skipped rather than measured through the tunnel.
    private async Task<IpcAck> CheckChannelAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var config = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
        if (string.IsNullOrEmpty(config))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NoConfigSelected"));
        }

        // Configs live in this agent's own JSON; the store the desktop agents read them from is empty here.
        var text = _configs.GetValueOrDefault(config, string.Empty);
        var running = VpnBridge.IsRunning(Application.Context);
        var transport = EffectiveTransport(config);
        var configuredMtu = XrayClientProfile.IsConfig(text)
            ? XrayTunSettings.Resolve(transport).Mtu
            : text.Length == 0 ? 0 : MtuPlan.ResolveForLink(transport, text);
        var cachedOffer = _offered.GetValueOrDefault(config);
        var carrier = await ServerProbe.EndpointAsync(_store, config, text, transport, ct, cachedOffer).ConfigureAwait(false);
        var speed = await _offers.SpeedAsync(config, text, ct).ConfigureAwait(false);
        var options = new ChannelProbeOptions(
            config,
            running,
            LocalGateway.Find(),
            await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
            LinkLossProbe.PeerTargets(WgConfigEditor.GetAddresses(text)),
            LinkLossProbe.BeyondTargets(WgConfigEditor.GetDns(text)),
            true,
            false,
            running && _handshakeUnix > 0 ? (int)Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - _handshakeUnix) : -1,
            running ? _link.HandshakesPerMinute : -1,
            SourceHost: args.Count > 0 && args[0].Length > 0 ? args[0] : BusiestHost(),
            ConfiguredMtu: configuredMtu,
            CarrierPort: carrier.Port,
            TunnelSpeedUrl: ServerOffers.Download(speed, true),
            DirectSpeedUrl: ServerOffers.Download(speed, false),
            Churning: running && _link.Churning,
            RekeySeconds: running ? _link.RekeySeconds : -1,
            ChurnPerMinute: ChurnPerMinute(config));

        var report = await ChannelProbe.RunAsync(options, ct).ConfigureAwait(false);
        Record(report.Render(), report.Culprit.Length > 0, report.Advice);
        return new IpcAck(true, report.ToPayload());
    }

    // The destination the user is actually watching: the relay lives in the tunnel process and leaves what it
    // ranks by traffic where the head can read it.
    private static string? BusiestHost()
    {
        var busiest = VpnBridge.ReadSessions(SessionWindowSeconds).Busiest;
        if (busiest is null)
        {
            return null;
        }

        return busiest.Name.Length > 0 ? busiest.Name : busiest.Host;
    }

    // What the relay holds, as it left it: the tunnel runs in another process, so this is read whole rather
    // than asked for, and a snapshot older than the window answers about a session that is already gone.
    // Every destination the agent can put a name to: what it resolved for this config before, which outlives a
    // disconnect, and what the tunnel carries right now.
    private async Task<IpcAck> KnownHostsAsync(CancellationToken ct)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var hosts = new List<string>(await _log.Store.ListProbeTargetsAsync(KnownHostList.HistoryRows, ct).ConfigureAwait(false));
        if (_selectedTarget is { Length: > 0 } config)
        {
            foreach (var resolution in await _store.ListDomainResolutionsAsync(config, ct).ConfigureAwait(false))
            {
                hosts.Add(resolution.Domain);
            }
        }

        foreach (var held in VpnBridge.ReadSessions(SessionWindowSeconds).Sessions)
        {
            hosts.Add(held.Name.Length > 0 ? held.Name : held.Host);
        }

        return new IpcAck(true, KnownHostList.Payload(hosts));
    }

    private async Task<IpcAck> GetSessionsAsync()
    {
        var report = VpnBridge.ReadSessions(SessionWindowSeconds);
        if (report.Mode.Length == 0)
        {
            return new IpcAck(true, report.ToPayload());
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var list = RoutedList is { } listId
            && await _store.GetRoutingListStampAsync(listId).ConfigureAwait(false) is { } assigned
                ? assigned.Name
                : string.Empty;
        return new IpcAck(true, (report with { List = list }).ToPayload());
    }

    // Серверы для карточек каталога. Под поднятым туннелем меряет тоннельный процесс: сокет от туннеля
    // освобождает только он, здесь замер ушёл бы в сам туннель.
    private async Task<IpcAck> ProbeServersAsync(CancellationToken ct)
    {
        var running = VpnBridge.IsRunning(Application.Context);
        var target = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
        var servers = new List<SweepServer>();
        foreach (var name in OrderedNames())
        {
            var text = _configs.GetValueOrDefault(name, string.Empty);
            var transport = EffectiveTransport(name);
            var cachedOffer = _offered.GetValueOrDefault(name);
            var carrier = await ServerProbe.EndpointAsync(_store, name, text, transport, ct, cachedOffer).ConfigureAwait(false);
            servers.Add(new SweepServer(
                name,
                await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
                carrier.Port,
                running && string.Equals(name, target, StringComparison.Ordinal)));
        }

        // Телефон несёт весь tun: поднятый туннель забирает дефолт у любого замера отсюда.
        return new IpcAck(true, running
            ? await HandOverCardsAsync(servers, ct).ConfigureAwait(false)
            : await CardProbe.RunAsync(servers, carriesDefault: false, bypass: null, ct).ConfigureAwait(false));
    }

    // Отдаёт замер туннелю и ждёт измеренного; молчащий туннель оставляет карточки без чисел, а не держит окно.
    private static async Task<string> HandOverCardsAsync(IReadOnlyList<SweepServer> servers, CancellationToken ct)
    {
        var request = new CardsRequest(servers, true);
        var timeout = TimeSpan.FromMilliseconds(ProbeWaitMs);
        var payload = await VpnBridge.SendCommandAsync(Application.Context, VpnBridge.ActionCards, request, timeout, ct)
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(payload) ? CardProbe.Path(bypassed: false, carriesDefault: true) : payload;
    }

    // Every saved server measured by the legs that cost only echoes. A socket cannot be excused from the tunnel
    // outside the service that owns it, so a sweep run while the tunnel is up says so in its verdict.
    private async Task<IpcAck> CheckServersAsync(CancellationToken ct)
    {
        var running = VpnBridge.IsRunning(Application.Context);
        var target = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
        var servers = new List<SweepServer>();
        foreach (var name in OrderedNames())
        {
            var text = _configs.GetValueOrDefault(name, string.Empty);
            var transport = EffectiveTransport(name);
            var cachedOffer = _offered.GetValueOrDefault(name);
            var carrier = await ServerProbe.EndpointAsync(_store, name, text, transport, ct, cachedOffer).ConfigureAwait(false);
            servers.Add(new SweepServer(
                name,
                await ResolveAsync(carrier.Host, ct).ConfigureAwait(false),
                carrier.Port,
                running && string.Equals(name, target, StringComparison.Ordinal)));
        }

        // The phone carries the whole tun, so a tunnel that runs is the default route for every probe here.
        var report = await ServerSweep
            .RunAsync(servers, new SweepOptions(LocalGateway.Find(), running, running), ct)
            .ConfigureAwait(false);

        Record(report.Render(), report.VerdictKey != CheckVerdicts.SweepBest);
        return new IpcAck(true, report.ToPayload());
    }

    // Why one destination goes where it goes, under the rules in force.
    private async Task<IpcAck> CheckTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "check-target requires a domain, an address, an app token or a geo rule");
        }

        var (inspector, _) = await RulesAsync(ct).ConfigureAwait(false);
        var report = await inspector
            .InspectAsync(await AppFinds.TargetAsync(_store, args[0], ct).ConfigureAwait(false), _selectedTarget ?? string.Empty, new TargetProbes(), ct)
            .ConfigureAwait(false);

        Record(report.Render(), report.VerdictKey != TargetVerdicts.Proxy);
        return new IpcAck(true, report.ToPayload());
    }

    // The rules in force: the inspector that answers under them, and whether they put everything in the tunnel.
    // A named application is added to the rules where the relay can name the owner of a connection, and below
    // that the tunnel is built as an allow list of them instead - the answer follows the mode in force.
    private async Task<(TargetInspector Inspector, bool Whole)> RulesAsync(CancellationToken ct)
    {
        var routed = RoutedList;
        var list = routed is { } listId && await _store.GetRoutingListAsync(listId, ct).ConfigureAwait(false) is { } stored
            ? AppFinds.Expand(stored, _appFinds)
            : null;
        var settings = routed is { } id
            ? await _store.GetRoutingSettingsAsync(id, ct).ConfigureAwait(false)
            : null;
        var full = settings?.UseGlobalProxy ?? false;
        // Without a list the tun carries everything, so nothing is left outside it to be put back in.
        return (new TargetInspector(list, !full, AppMode(list, settings,
            RouterEnabled(ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active)))), routed is null || full);
    }

    // Measures one destination over the path asked for. The tun fixes its routes at establish, so the tunnel
    // path holds only where the rules take the target there anyway, and a socket is excused from it only inside
    // the process that owns it - that run is handed to the tunnel instead.
    private async Task<IpcAck> ProbeTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "probe-target requires a domain or an address");
        }

        var target = args[0];
        var path = args.Count > 1 && args[1].Length > 0 ? args[1] : ProbePaths.Auto;
        var running = VpnBridge.IsRunning(Application.Context);
        if (!running && path != ProbePaths.Bypass)
        {
            return ProbeAck(TargetProbe.Refused(target, path, ProbeVerdicts.NotConnected));
        }

        var (inspector, whole) = await RulesAsync(ct).ConfigureAwait(false);
        var forced = running && path == ProbePaths.Tunnel && !whole;
        var routed = path == ProbePaths.Auto || forced
            ? await RoutedPathAsync(inspector, target, ct).ConfigureAwait(false)
            : (Taken: string.Empty, ViaTunnel: false);

        // The target the rules keep outside the tun cannot be put back into it: the run says so itself, so the
        // path stays on offer and the refusal lands in the journal beside the runs that measured.
        if (forced && !routed.ViaTunnel)
        {
            return ProbeAck(TargetProbe.Refused(target, path, ProbeVerdicts.PathUnavailable));
        }

        var taken = path == ProbePaths.Auto ? routed.Taken : path;
        var (upload, own) = await UploadAsync(path, args.Count > 2 ? args[2] : string.Empty, ct).ConfigureAwait(false);
        if (running && path == ProbePaths.Bypass)
        {
            return ProbeAck(await HandOverAsync(target, path, taken, upload, own, ct).ConfigureAwait(false));
        }

        var options = new TargetProbeOptions(target, path, taken, upload, OwnUpload: own);
        return ProbeAck(await TargetProbe.RunAsync(options, ct).ConfigureAwait(false));
    }

    // Where the rules in force send a destination, said the way the desktops say it, and whether that is the
    // tunnel.
    private async Task<(string Taken, bool ViaTunnel)> RoutedPathAsync(TargetInspector inspector, string target, CancellationToken ct)
    {
        var report = await inspector
            .InspectAsync(target, _selectedTarget ?? string.Empty, new TargetProbes(), ct)
            .ConfigureAwait(false);
        return report.VerdictKey switch
        {
            TargetVerdicts.Proxy or TargetVerdicts.ProxyAppsOnly => ("tunnel by rule", true),
            TargetVerdicts.UnlistedFull => ("tunnel by default", true),
            TargetVerdicts.Direct => ("bypass by rule", false),
            TargetVerdicts.UnlistedSplit or TargetVerdicts.AppOutside or TargetVerdicts.AppUnlisted => ("bypass by default", false),
            TargetVerdicts.Blocked => ("blocked by rule", false),
            _ => (string.Empty, false),
        };
    }

    // Hands the run to the tunnel and waits for what it measured; a tunnel that never answers leaves the path
    // unmeasured rather than the caller waiting on it.
    private static async Task<ProbeReport> HandOverAsync(string target, string path, string taken, string upload, bool own, CancellationToken ct)
    {
        var request = new ProbeRequest(target, path, taken, upload, own);
        var timeout = TimeSpan.FromMilliseconds(ProbeWaitMs);
        var payload = await VpnBridge.SendCommandAsync(Application.Context, VpnBridge.ActionProbe, request, timeout, ct)
            .ConfigureAwait(false);
        return string.IsNullOrEmpty(payload)
            ? TargetProbe.Refused(target, path, ProbeVerdicts.PathUnavailable)
            : ProbeReport.Parse(payload, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
    }

    // Stores a probe in its own journal, which no capture floor reaches, and puts its closing line in the agent log.
    private IpcAck ProbeAck(ProbeReport report)
    {
        var rendered = report.Render().TrimEnd();
        _log.Store.AppendProbe(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), rendered);
        var rows = rendered.Split('\n');
        _log.Info("probe", rows[0].Trim());
        _log.Info("probe", rows[^1].Trim());
        return new IpcAck(true, report.ToPayload());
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
        catch (Exception ex) when (ex is System.Net.Sockets.SocketException or ArgumentException or System.OperationCanceledException)
        {
            return null;
        }
    }

    private async Task<IpcAck> CollectDiagnosticsAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        try
        {
            await _log.Store.FlushAsync().ConfigureAwait(false);
            var bundle = new DiagnosticsBundle(_store, _log.Store);
            var held = VpnBridge.ReadSessions(SessionWindowSeconds);
            var texts = new Dictionary<string, string>(_configs, StringComparer.Ordinal);
            var names = OrderedNames();
            var library = new BundleLibrary(names, name => texts.GetValueOrDefault(name), _selectedRoutingList);
            var sessions = new Dictionary<string, BundleSession>(StringComparer.Ordinal);
            if (_active && _boundTarget is { Length: > 0 } bound)
            {
                var connected = _boundStatus == ConnectionStatus.Connected;
                var transport = VpnBridge.ReadRunningTransport(bound);
                sessions[bound] = BundleSession.Capture(connected, transport, held.Mode);
            }

            var notifications = _tunnelNotice == TunnelNoticeModes.Brief ? BundleNotifications.Brief : BundleNotifications.Full;
            var connections = new BundleConnections(
                _selectedTarget, sessions, MultiServer: false, SurviveReboot: null,
                Reconnect: true, RetrySeconds: ConnectRetry.CeilingSeconds, OtherVpn: null,
                Notifications: notifications, ResolveMtu: MtuPlan.ResolveForLearnedLink, ReadDns: WgConfigEditor.GetDns,
                RouterAvailable: true, InboundAvailable: false);
            var sources = new BundleSources(
                Cache: _ => Task.FromResult(held.Sessions.Count == 0 ? "the tunnel holds nothing right now" : held.Render()),
                Recent: _ => Task.FromResult(RecentLog.Merge(_log.Recent.Snapshot(), RecentLog.Parse(VpnBridge.ReadRecent()))),
                Library: library,
                Connections: connections);
            var directory = DiagnosticsDirectory();
            var header = DiagnosticsHeader(held);
            var path = await bundle.WriteAsync(directory, header, AndroidAgentLog.Render, sources).ConfigureAwait(false);
            _log.Info("agent", $"diagnostics archive written to {path}; keys and credentials in it are masked");
            return new IpcAck(true, path);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "the diagnostics archive could not be built; nothing was written", ex);
            return new IpcAck(false, IpcMessage.Key("Agent_DiagnosticsFailed", ex.Message));
        }
    }

    // Writes where support can pull the archive without root; the private directory is the fallback.
    private static string DiagnosticsDirectory()
    {
        var external = Application.Context.GetExternalFilesDir(null)?.AbsolutePath;
        var root = string.IsNullOrEmpty(external) ? Application.Context.FilesDir?.AbsolutePath ?? "." : external;
        return System.IO.Path.Combine(root, "diagnostics");
    }

    // Opens the diagnostics summary with the build, the device, the agent's own state and what the session of the
    // tunnel went through.
    private string DiagnosticsHeader(SessionReport held)
    {
        var sb = new System.Text.StringBuilder();
        sb.AppendLine("AmneziaGeo diagnostics");
        sb.AppendLine($"app version:     {AppVersion}");
        sb.AppendLine($"android:         {Build.VERSION.Release} (api {(int)Build.VERSION.SdkInt})");
        sb.AppendLine($"device:          {Build.Manufacturer} {Build.Model}");
        sb.AppendLine($"abi:             {string.Join(", ", Build.SupportedAbis ?? [])}");
        sb.AppendLine();
        sb.AppendLine("[settings]");
        sb.AppendLine($"log level:       {_logLevel}");
        sb.AppendLine($"routing log:     {(_routeLog ? "on" : "off")}");
        sb.AppendLine($"route ttl:       {_routeTtl}s");
        sb.AppendLine();
        sb.AppendLine("[state]");
        sb.AppendLine($"selected target: {_selectedTarget ?? "-"}");
        sb.AppendLine($"bound target:    {_boundTarget ?? "-"}");
        sb.AppendLine($"status:          {_boundStatus}");
        sb.AppendLine($"connect failed:  {_connectFailed}");
        sb.AppendLine();
        var marks = VpnBridge.IsRunning(Application.Context) ? SessionMarks.Parse(VpnBridge.ReadMarks()) : new SessionMarks();
        foreach (var line in marks.Lines(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), held))
        {
            sb.AppendLine(line);
        }

        sb.AppendLine();
        return sb.ToString();
    }

    private IpcAck ReorderConfigs(IReadOnlyList<string> args)
    {
        if (args.Count == 0)
        {
            return Fail();
        }

        foreach (var name in args)
        {
            if (!_configs.ContainsKey(name))
            {
                return new IpcAck(false, Loc.Instance.Get("Agent_ConfigUnknown", name));
            }
        }

        _order = [.. args];
        Save();
        PushSnapshot();
        return Ok();
    }

    private ConfigNameClaims.Lease? TryClaimConfigNames(string[] names, out string? busy)
    {
        EnsureLoaded();
        return _configNames.TryAcquire(names, out busy);
    }

    private ConfigNameClaims.Lease ClaimConfigNamesOrThrow(params string[] names)
    {
        return TryClaimConfigNames(names, out var busy)
            ?? throw new InvalidOperationException(Loc.Instance.Get("Agent_NameTaken", busy ?? names[0]));
    }

    private bool PendingConnectForRename(string oldName, string newName)
    {
        if (!_active || !_dialWanted || _boundTarget is not { } bound
            || (bound != oldName && bound != newName))
        {
            return false;
        }

        var wanted = VpnBridge.ReadRequest();
        if (wanted is null || wanted.Name != bound || wanted.SessionId.Length == 0)
        {
            return false;
        }

        return VpnBridge.ReadRunningSession(bound)?.SessionId != wanted.SessionId;
    }

    private Task<IpcAck> RenameConfigAsync(IReadOnlyList<string> args) => RenameConfigCoreAsync(args);

    private async Task<IpcAck> RenameConfigCoreAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        var oldName = args[0];
        var newName = args[1];
        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return Ok();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        using var claimed = TryClaimConfigNames([oldName, newName], out var busy);
        if (claimed is null)
        {
            return new IpcAck(false, Loc.Instance.Get("Agent_NameTaken", busy ?? newName));
        }

        if (claimed.Read(oldName) is null)
        {
            return new IpcAck(false, Loc.Instance.Get("Agent_ConfigUnknown", oldName));
        }

        if (claimed.Read(newName) is not null)
        {
            return new IpcAck(false, Loc.Instance.Get("Agent_NameTaken", newName));
        }

        if (PendingConnectForRename(oldName, newName))
        {
            return Fail();
        }

        var running = _active && string.Equals(_boundTarget, oldName, StringComparison.Ordinal);
        var accepted = running ? VpnBridge.ReadRunningSession(oldName) : null;
        if (running && accepted is null)
        {
            _log.Warn("agent", "the running configuration has no accepted session for rename");
            return Fail();
        }

        if (accepted is not null && !await RenameAcceptedSessionAsync(accepted.SessionId, oldName, newName).ConfigureAwait(false))
        {
            await RestoreAcceptedNameAsync(accepted.SessionId, oldName).ConfigureAwait(false);
            return Fail();
        }

        var carryAttempted = false;
        var moved = false;
        try
        {
            carryAttempted = true;
            await ConfigRename.CarryAsync(_store, oldName, newName).ConfigureAwait(false);
            RenameLocalConfig(claimed, oldName, newName, true);
            moved = true;
            if (!TrySave())
            {
                throw new IOException("The renamed configuration was not saved.");
            }

            await RefreshTransportsAsync().ConfigureAwait(false);
            PushSnapshot();
            return Ok();
        }
        catch (Exception ex)
        {
            _log.Error("agent", "renaming the configuration failed", ex);
            var restored = accepted is null || await RestoreAcceptedNameAsync(accepted.SessionId, oldName).ConfigureAwait(false);
            if (moved)
            {
                RenameLocalConfig(claimed, newName, oldName, restored);
            }

            if (carryAttempted)
            {
                try
                {
                    await ConfigRename.CarryAsync(_store, newName, oldName).ConfigureAwait(false);
                }
                catch (Exception rollbackError)
                {
                    _log.Error("agent", "restoring the configuration state after rename failed", rollbackError);
                }
            }

            TrySave();
            PushSnapshot();
            return Fail();
        }
    }

    private void RenameLocalConfig(ConfigNameClaims.Lease claimed, string oldName, string newName, bool moveBound)
    {
        if (!claimed.Move(oldName, newName, () =>
        {
            var place = _order.IndexOf(oldName);
            if (place >= 0)
            {
                _order[place] = newName;
            }

            RetargetSelection(oldName, newName, moveBound);
        }))
        {
            throw new InvalidOperationException("The configuration rename claim is no longer valid.");
        }
    }

    private async Task<bool> RenameAcceptedSessionAsync(string sessionId, string oldName, string newName)
    {
        var rename = new VpnSessionRename(Guid.NewGuid().ToString("N"), sessionId, oldName, newName);
        if (!VpnBridge.WriteSessionRename(rename))
        {
            return false;
        }

        try
        {
            var window = TimeSpan.FromSeconds(3);
            var context = Application.Context;
            var ack = await VpnBridge.WaitForSessionRenameAckAsync(context, rename, window, _geoChecks.Token).ConfigureAwait(false);
            if (ack is not null)
            {
                return ack.Applied;
            }

            _log.Warn("agent", "the running session did not acknowledge its rename");
            return false;
        }
        finally
        {
            VpnBridge.ClearSessionRename(rename);
        }
    }

    private async Task<bool> RestoreAcceptedNameAsync(string sessionId, string oldName)
    {
        var current = VpnBridge.ReadRunningSessionById(sessionId);
        if (current is not null
            && await RenameAcceptedSessionAsync(sessionId, current.Name, oldName).ConfigureAwait(false))
        {
            return true;
        }

        _log.Warn("agent", "the accepted session name was not restored after rename failure");
        if (_active && VpnBridge.ReadRunningSessionById(sessionId) is { } remaining)
        {
            _boundTarget = remaining.Name;
            RestoreRestartRequirement();
            PushSnapshot();
        }

        return false;
    }

    // Binds the next connect to a config; an empty name leaves none selected.
    private async Task<IpcAck> SelectConfigAsync(IReadOnlyList<string> args)
    {
        var name = args.Count > 0 && args[0].Length > 0 ? args[0] : null;
        if (name is not null && !_configs.ContainsKey(name))
        {
            return Fail();
        }

        // Nothing selected leaves nothing to run: the tunnel bound to the old target goes down with it.
        if (name is null && _active)
        {
            await SetConnectionAsync("disconnect").ConfigureAwait(false);
        }

        RememberSelection(name);
        WarmSelectedOffer();
        return Ok();
    }

    internal async Task<IpcAck> ConnectNamedAsync(string name)
    {
        await PreloadAsync().ConfigureAwait(false);
        if (string.IsNullOrEmpty(name) || !_configs.ContainsKey(name))
        {
            return Fail();
        }

        RememberSelection(name);
        return await SetConnectionAsync("connect", name).ConfigureAwait(false);
    }

    private void RememberSelection(string? name)
    {
        var line = SwitchLog.Config(_selectedTarget, name);
        Journal(line);
        SelectTarget(name);
        Save();
        PushSnapshot();
    }

    private void WarmSelectedOffer()
    {
        if (_selectedTarget is { Length: > 0 } selected && _configs.TryGetValue(selected, out var text))
        {
            _offers.Warm([(selected, text)], OfferChangedAsync);
        }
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
    private async Task<string?> ListNameAsync(long? listId)
    {
        if (listId is not long id)
        {
            return null;
        }

        await EnsureInitAsync().ConfigureAwait(false);
        return (await _store.GetRoutingListStampAsync(id).ConfigureAwait(false))?.Name;
    }

    // Refuses while the config is the running target; otherwise drops it with its stored settings and clears a selection pointing at it.
    private async Task<IpcAck> AddSubscriptionAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var outcome = await Subscriptions().AddAsync(args, CancellationToken.None).ConfigureAwait(false);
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
            && await Subscriptions().MembersAsync(outcome.Name, CancellationToken.None).ConfigureAwait(false) is [var first, ..])
        {
            SelectTarget(first);
        }

        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        Save();
        PushSnapshot();
        return outcome.Ack;
    }

    private async Task<IpcAck> ListSubscriptionsAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var subscriptions = Subscriptions();
        return await subscriptions.ListAsync(args, _geoChecks.Token).ConfigureAwait(false);
    }

    private async Task<IpcAck> ApplyConfigurationUpdateAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var outcome = await Subscriptions().ApplyAsync(args, CancellationToken.None).ConfigureAwait(false);
        FlagRewritten(outcome);
        DropRunningIfGone();
        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        Save();
        PushSnapshot();
        return outcome.Ack;
    }

    private async Task CheckConfigurationUpdatesAsync(string config)
    {
        try
        {
            var outcome = await Subscriptions().CheckForConfigAsync(config, CancellationToken.None, _subscriptionAutoRefresh).ConfigureAwait(false);
            FlagRewritten(outcome);
            DropRunningIfGone();
            await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
            _linkedSubscriptions.SignalChange();
            Save();
            PushSnapshot();
        }
        catch (Exception ex)
        {
            _log.Error("sub", "configuration updates could not be checked", ex);
        }
    }

    private async Task<IpcAck> RefreshSubscriptionAsync(IpcCommand command)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var service = Subscriptions();
        var retry = command.Op == IpcContract.OpRetrySubscriptionProfile;
        if (!retry)
        {
            var every = OfferTargets();
            var targets = await service.HelloTargetsAsync(command.Args, every, CancellationToken.None).ConfigureAwait(false);
            await _offers.AskEachAsync(targets, OfferChangedAsync, CancellationToken.None).ConfigureAwait(false);
        }

        var outcome = retry
            ? await service.RetryProfileAsync(command.Args, CancellationToken.None).ConfigureAwait(false)
            : await service.RefreshAsync(command.Args, CancellationToken.None).ConfigureAwait(false);
        DropRunningIfGone();
        FlagRewritten(outcome);
        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        Save();
        PushSnapshot();
        return retry ? outcome.Ack : await AskNewServersAsync(outcome.Ack).ConfigureAwait(false);
    }

    private async Task<IpcAck> RemoveSubscriptionAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var ack = await Subscriptions().RemoveAsync(args, _active && _boundTarget is { Length: > 0 } ? [_boundTarget] : [], CancellationToken.None).ConfigureAwait(false);
        if (ack.Ok)
        {
            await RefreshTransportsAsync().ConfigureAwait(false);
            Save();
            PushSnapshot();
        }

        return ack;
    }

    private async Task<IpcAck> ConfigSubscriptionAsync(IReadOnlyList<string> args)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        return await Subscriptions().ConfigUrlAsync(args, CancellationToken.None).ConfigureAwait(false);
    }

    // Checks configurations while the activity is visible.
    private void WatchSubscriptions(bool shown)
    {
        if (!shown)
        {
            _subscriptionChecks?.Cancel();
            _subscriptionChecks?.Dispose();
            _subscriptionChecks = null;
        }
        else if (!_disposed && _subscriptionChecks is null)
        {
            _subscriptionChecks = CancellationTokenSource.CreateLinkedTokenSource(_geoChecks.Token);
            var ct = _subscriptionChecks.Token;
            _ = Task.Run(() => MonitorSubscriptionsAsync(ct), ct);
        }
    }

    private async Task MonitorSubscriptionsAsync(CancellationToken ct)
    {
        try
        {
            await _subscriptionMonitorGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                var init = EnsureInitAsync();
                await init.WaitAsync(ct).ConfigureAwait(false);
                var scheduled = RefreshSubscriptionsAsync(ct);
                var changes = _linkedSubscriptions.RunScheduledAsync(WatchLinkedChangesAsync,
                    ex => _log.Error("sub", "subscription notifications could not be checked", ex), ct,
                    reconcileWhenIdle: false);
                await Task.WhenAll(scheduled, changes).ConfigureAwait(false);
            }
            finally
            {
                _subscriptionMonitorGate.Release();
            }
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error("sub", "automatic subscription checks stopped", ex);
        }
    }

    private void OnSubscriptionUpdateNeeded(string name) => _linkedSubscriptions.SignalChange();

    private Task<DateTimeOffset?> WatchLinkedChangesAsync(CancellationToken changed, CancellationToken ct)
    {
        var subscriptions = Subscriptions();
        return subscriptions.WatchLinkedChangesAsync(_ => Task.FromResult(_subscriptionAutoRefresh),
            SubscriptionRefreshedAsync, ct, changed, _offers);
    }

    private async Task SubscriptionRefreshedAsync(SubscriptionOutcome outcome)
    {
        if (!outcome.Ack.Ok)
        {
            _log.Warn("sub", $"subscription {outcome.Name} could not be refreshed");
        }

        FlagRewritten(outcome, automatic: true);
        if (outcome.Rewritten.Count > 0)
        {
            await RefreshOffersAsync().ConfigureAwait(false);
        }

        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
    }

    private async Task RefreshSubscriptionsAsync(CancellationToken ct)
    {
        var initial = true;
        var subscriptions = Subscriptions();
        while (!ct.IsCancellationRequested)
        {
            _subscriptionSchedule.Consume();
            if (!_subscriptionAutoRefresh)
            {
                initial = true;
                await _subscriptionSchedule.WaitAsync(null, ct).ConfigureAwait(false);
                continue;
            }

            var next = default(DateTimeOffset?);
            try
            {
                if (initial)
                {
                    var targets = OfferTargets();
                    await subscriptions.AutoRefreshAsync(_subscriptionIntervalHours, true, _offers, targets,
                        OfferSettingsChangedAsync, SubscriptionRefreshedAsync, ct).ConfigureAwait(false);
                    initial = false;
                }

                next = await subscriptions.RefreshDueAsync(_subscriptionIntervalHours, _offers,
                    OfferSettingsChangedAsync, SubscriptionRefreshedAsync, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                _log.Error("sub", "automatic configuration refresh failed", ex);
                next = DateTimeOffset.UtcNow.AddMinutes(15);
            }

            await _subscriptionSchedule.WaitAsync(next, ct).ConfigureAwait(false);
        }
    }

    // A rewritten text applies on a fresh interface; flag a reconnect when the running target is affected.
    // Переписанный подпиской текст встаёт сразу: туннель поднимается заново на нём же. Упавший от смены
    // адреса поднимается так же - подписка чинит именно его.
    private void FlagRewritten(SubscriptionOutcome outcome, bool automatic = false)
    {
        if (!_dialWanted)
        {
            return;
        }

        var dialled = _active ? _boundTarget : _selectedTarget;

        if (!outcome.Reconnect.Any(name => string.Equals(name, dialled, StringComparison.Ordinal)))
        {
            if (_active && outcome.Ack.Ok)
            {
                _ = RefreshRunningTransportLaterAsync();
            }

            return;
        }

        // Выбор успели увести на другую конфигурацию - переподключение остаётся за пользователем.
        if (!automatic && !string.Equals(dialled, _selectedTarget, StringComparison.Ordinal))
        {
            RequireRestart();
            return;
        }

        _log.Info("sub", "the subscription rewrote the configuration it dials; dialling it again");
        _ = RestartTunnelAsync(dialled);
    }

    // Подписка снесла работающую конфигурацию - держать туннель не на чем.
    private void DropRunningIfGone()
    {
        if (_active && _boundTarget is { Length: > 0 } bound && !_configs.ContainsKey(bound))
        {
            _log.Info("sub", "the subscription dropped the running configuration; disconnecting");
            _ = SetConnectionAsync("disconnect");
        }
    }

    // Движок читает конфигурацию на старте: новый текст встаёт только на поднятом заново туннеле.
    private async Task RestartTunnelAsync(string? target)
    {
        var stopped = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        SnapshotReceived += Observe;
        try
        {
            var disconnectVersion = Volatile.Read(ref _connectionVersion) + 1;
            var ack = await SetConnectionAsync("disconnect", keepSelection: true).ConfigureAwait(false);
            if (!ack.Ok)
            {
                return;
            }

            if (Latest is { } current)
            {
                Observe(current);
            }

            await stopped.Task.WaitAsync(RestartWait, _geoChecks.Token).ConfigureAwait(false);
            if (!_active && !_dialWanted && Volatile.Read(ref _connectionVersion) == disconnectVersion)
            {
                await SetConnectionAsync("connect", target).ConfigureAwait(false);
            }
        }
        catch (TimeoutException ex)
        {
            _log.Warn("sub", "the tunnel did not stop for a configuration refresh", ex);
        }
        catch (System.OperationCanceledException ex) when (_geoChecks.IsCancellationRequested)
        {
            _log.Warn("sub", "restarting the tunnel for a configuration refresh was cancelled", ex);
        }
        finally
        {
            SnapshotReceived -= Observe;
        }

        void Observe(StatusSnapshot snapshot)
        {
            if (!snapshot.Active && snapshot.BoundStatus == ConnectionStatus.Disconnected)
            {
                stopped.TrySetResult();
            }
        }
    }

    private SubscriptionService Subscriptions()
    {
        var library = new MapLibrary(this);
        return new SubscriptionService(_geoHttp, _store, library)
        {
            XrayImportEnabled = AndroidXrayEngine.Available,
            Offers = _offers,
        };
    }

    private async Task WithdrawProfilesAsync(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<string> names,
        IReadOnlyList<(string Name, int? Priority)> backups,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var taking = names.ToArray();
        var running = _boundTarget;
        var replace = running is not null && names.Contains(running) && (_active || _dialWanted);
        if (replace)
        {
            _connectionPreparation.Cancel();
        }

        using var claimed = ClaimConfigNamesOrThrow(taking);
        var stored = VpnBridge.ReadRequest();
        var session = stored?.Name == running ? stored?.SessionId ?? string.Empty : string.Empty;
        foreach (var name in names)
        {
            DropLocalConfig(claimed, name, keepRouting: true);
        }

        var saved = TrySave();
        if (replace)
        {
            await ReplaceWithdrawnAsync(source, running!, session, backups).ConfigureAwait(false);
        }

        if (!saved && !TrySave())
        {
            throw new IOException("configuration-withdrawal-write-failed");
        }
    }

    private async Task ReplaceWithdrawnAsync(
        (Guid Issuer, Guid Subscription) source,
        string name,
        string session,
        IReadOnlyList<(string Name, int? Priority)> backups)
    {
        var pending = new AwaitingBackup(source);
        Interlocked.Exchange(ref _awaitingBackup, pending);
        var context = Application.Context;
        var reply = "stopped";
        if (VpnBridge.IsRunning(context))
        {
            var request = new[] { name, session };
            reply = await VpnBridge.SendCommandAsync(context, VpnBridge.ActionStop, request, RestartWait, CancellationToken.None)
                .ConfigureAwait(false);
            if (reply is null && VpnBridge.IsRunning(context))
            {
                throw new IOException("configuration-withdrawal-not-confirmed");
            }
        }

        var current = Volatile.Read(ref _awaitingBackup);
        if (reply == "changed" || _boundTarget is { Length: > 0 } bound && bound != name
            || !ReferenceEquals(current, pending))
        {
            Interlocked.CompareExchange(ref _awaitingBackup, null, pending);
            return;
        }

        var held = reply == "held";
        _active = held;
        _boundTarget = null;
        _boundStatus = held ? ConnectionStatus.Connecting : ConnectionStatus.Disconnected;
        _dialWanted = held;
        _restartRequired = false;
        _raiseOwed = false;
        _watch.Dropped();
        Save();
        PushSnapshot();

        await ResumeProfileAsync(source, backups, CancellationToken.None, immediate: true).ConfigureAwait(false);
        if (!held)
        {
            Interlocked.CompareExchange(ref _awaitingBackup, null, pending);
        }
    }

    private async Task ResumeProfileAsync(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<(string Name, int? Priority)> backups,
        CancellationToken ct,
        bool immediate = false)
    {
        var pending = Volatile.Read(ref _awaitingBackup);
        if (pending is null || pending.Source != source || _boundTarget is not null)
        {
            return;
        }

        if (!immediate && (!_active || !_dialWanted || _boundStatus != ConnectionStatus.Connecting
            || !VpnBridge.IsRunning(Application.Context) || VpnBridge.ReadStage() is not { Stage: VpnStage.Connecting, Detail.Length: 0 }))
        {
            Interlocked.CompareExchange(ref _awaitingBackup, null, pending);
            return;
        }

        foreach (var backup in backups.Where(item => item.Priority.HasValue).OrderBy(item => item.Priority))
        {
            ct.ThrowIfCancellationRequested();
            var text = _configNames.Read(backup.Name);
            if (text is null || !AndroidXrayEngine.Available && XrayClientProfile.IsConfig(text))
            {
                continue;
            }

            await RefreshTransportsAsync().ConfigureAwait(false);
            var held = Interlocked.CompareExchange(ref _awaitingBackup, null, pending);
            if (!ReferenceEquals(held, pending))
            {
                return;
            }

            if (_selectedTarget is null)
            {
                SelectTarget(backup.Name);
            }

            await SetConnectionAsync("connect", backup.Name).ConfigureAwait(false);
            return;
        }
    }

    private sealed class MapLibrary : ISubscriptionLibrary, IPersonalRuntime, IPersonalRecovery
    {
        private readonly AndroidAgentConnection agent;

        /// <summary>
        /// ctor
        /// </summary>
        public MapLibrary(AndroidAgentConnection owner)
        {
            agent = owner;
        }

        public bool IsRunning(string name) =>
            (agent._active || agent._dialWanted) && agent._boundTarget == name;

        public Task WithdrawAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<string> names,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            return agent.WithdrawProfilesAsync(source, names, backups, ct);
        }

        public Task ResumeAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            return agent.ResumeProfileAsync(source, backups, ct);
        }

        public Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct)
        {
            agent.EnsureLoaded();
            return Task.FromResult<IReadOnlyCollection<string>>(agent._configNames.Names());
        }

        public Task<string?> TextAsync(string name, CancellationToken ct)
        {
            var text = agent._configNames.Read(name);
            return Task.FromResult(text);
        }

        public Task AddAsync(string name, string confText, CancellationToken ct)
        {
            using var claimed = agent.ClaimConfigNamesOrThrow(name);
            if (!claimed.Write(name, confText, true))
            {
                throw new InvalidOperationException(Loc.Instance.Get("Agent_NameTaken", name));
            }

            if (!agent.TrySave())
            {
                claimed.Drop(name, () => { });
                throw new IOException("configuration-add-write-failed");
            }

            return Task.CompletedTask;
        }

        public Task EditAsync(string name, string confText, CancellationToken ct)
        {
            ct.ThrowIfCancellationRequested();
            using var claimed = agent.ClaimConfigNamesOrThrow(name);
            var previous = claimed.Read(name);
            if (previous is null || !claimed.Write(name, confText))
            {
                throw new InvalidOperationException(Loc.Instance.Get("Agent_NameTaken", name));
            }

            if (!agent.TrySave())
            {
                claimed.Write(name, previous);
                throw new IOException("configuration-update-write-failed");
            }

            return Task.CompletedTask;
        }

        public Task DropAsync(string name, CancellationToken ct)
        {
            using var claimed = agent.ClaimConfigNamesOrThrow(name);
            agent.DropLocalConfig(claimed, name);
            if (!agent.TrySave())
            {
                throw new IOException("configuration-drop-write-failed");
            }

            return Task.CompletedTask;
        }

        public async Task RemoveAsync(string name, CancellationToken ct)
        {
            using var claimed = agent.ClaimConfigNamesOrThrow(name);
            agent.DropLocalConfig(claimed, name);
            await agent._store.RemoveConfigTransportAsync(name, ct).ConfigureAwait(false);
            await ConfigForget.CarryAsync(agent._store, name, ct).ConfigureAwait(false);
        }
    }

    private async Task<IpcAck> RemoveConfigAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1)
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        using var claimed = TryClaimConfigNames([args[0]], out var busy);
        if (claimed is null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", busy ?? args[0]));
        }

        if (_active && string.Equals(args[0], _boundTarget, StringComparison.Ordinal))
        {
            return new IpcAck(false, $"config {args[0]} is running; disconnect first");
        }

        DropLocalConfig(claimed, args[0]);

        Save();
        await _store.RemoveConfigTransportAsync(args[0]).ConfigureAwait(false);
        await ConfigForget.CarryAsync(_store, args[0]).ConfigureAwait(false);
        await RefreshSubscriptionMembersAsync().ConfigureAwait(false);
        await RefreshTransportsAsync().ConfigureAwait(false);
        PushSnapshot();
        return Ok();
    }

    private void DropLocalConfig(
        ConfigNameClaims.Lease claimed,
        string name,
        bool keepRouting = false)
    {
        if (!claimed.Drop(name, () =>
        {
            if (string.Equals(name, _selectedTarget, StringComparison.Ordinal))
            {
                SelectTarget(null);
            }

            if (!keepRouting)
            {
                _routingChoices.Choices.Remove(name);
            }
        }))
        {
            throw new InvalidOperationException("The configuration removal claim is no longer valid.");
        }

        var choices = VpnNodeSelections.For(_store);
        choices.Clear(name);
        if (VpnBridge.ReadRequest() is { } stored && string.Equals(name, stored.Name, StringComparison.Ordinal))
        {
            VpnBridge.ClearRequest();
        }
    }

    private void RetargetSelection(string oldName, string newName, bool moveBound = true)
    {
        var choices = VpnNodeSelections.For(_store);
        choices.Rename(oldName, newName);
        _routingChoices.Rename(oldName, newName);
        if (string.Equals(_selectedTarget, oldName, StringComparison.Ordinal))
        {
            _selectedTarget = newName;
        }

        if (moveBound && string.Equals(_boundTarget, oldName, StringComparison.Ordinal))
        {
            _boundTarget = newName;
        }
    }

    private void SelectTarget(string? name)
    {
        _routingChoices.Remember(_selectedTarget, _selectedRoutingList);
        _selectedTarget = name;
        _selectedRoutingList = _routingChoices.For(name);
    }

    // Whether the applications the selected list names ride the tunnel by connection, under the relay: the plan in
    // force says so.
    private bool AttributedNow() => RoutedList is not null && _planAttributed == true;

    // The app set from the selected routing list's app:pkg rules, as the allow list the tunnel falls back to where
    // a connection cannot be traced to its owner, and the set its Direct bucket names, which the tunnel leaves
    // alone whatever the mode; ("off", [], []) when none.
    private async Task<(string Mode, string[] Packages, string[] Bypass)> ResolveAppSplitFromRoutingAsync(bool useRouter)
    {
        if (RoutedList is not { } listId || !useRouter)
        {
            return ("off", [], []);
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var settings = await _store.GetRoutingSettingsAsync(listId).ConfigureAwait(false);
        return AppSplit(AppFinds.ExpandStamp(await _store.GetRoutingListStampAsync(listId).ConfigureAwait(false), _appFinds), settings, useRouter);
    }

    // What the app rules of a list do here: they add to the rules where the relay stands, and hold the tunnel to
    // themselves where it does not.
    private AppScope AppMode(RoutingList? list, RoutingSettings? settings, bool useRouter)
    {
        if (!useRouter || settings is { UseGlobalProxy: true } || AppPackages(list?.Apps).Length == 0)
        {
            return AppScope.None;
        }

        return list is not null && _planAttributed == true ? AppScope.Additive : AppScope.Exclusive;
    }

    // Возвращает режим обработки соединений конфигурации.
    private bool RouterEnabled(string? target = null) =>
        (target ?? _selectedTarget) is not { Length: > 0 } name || EffectiveTransport(name)?.UseRouter != false;

    // The packages a routing list names, without the marker they are stored under.
    private static string[] AppPackages(IReadOnlyList<string>? apps)
    {
        const string prefix = "pkg=";
        if (apps is not { Count: > 0 })
        {
            return [];
        }

        return [.. apps
            .Where(a => a.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            .Select(a => a[prefix.Length..].Trim())
            .Where(p => p.Length > 0)
            .Distinct(StringComparer.Ordinal)];
    }

    // Reads a window of one log table for the in-app viewer, newest first.
    private async Task<IpcAck> ReadLogAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !IsKnownLogTable(args[0]))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var table = args[0];
        var limit = args.Count > 1 && int.TryParse(args[1], out var l) ? Math.Clamp(l, 1, 2000) : 400;
        var beforeId = args.Count > 2 && long.TryParse(args[2], out var b) && b > 0 ? (long?)b : null;
        var minLevelId = SqliteLogStore.IsLeveled(table) && args.Count > 3 ? AndroidAgentLog.MinId(args[3]) : null;
        var search = args.Count > 4 && args[4].Length > 0 ? args[4] : null;

        var window = await AndroidLogFollow.ReadWindowAsync(
            _log, table, beforeId, limit, minLevelId, search, null, CancellationToken.None).ConfigureAwait(false);
        var json = JsonSerializer.Serialize(window, IpcJson.Options);
        return new IpcAck(true, json);
    }

    public async Task<ILogFollowSession> OpenLogFollowAsync(CancellationToken ct)
    {
        await EnsureInitAsync().WaitAsync(ct).ConfigureAwait(false);
        return new AndroidLogFollow(_log);
    }

    // Clears one log table.
    private async Task<IpcAck> ClearLogAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !IsKnownLogTable(args[0]))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        await _log.ClearAsync(args[0]).ConfigureAwait(false);
        return Ok();
    }

    // Renders a whole log table to text for the UI to save.
    private async Task<IpcAck> ExportLogAsync(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || !IsKnownLogTable(args[0]))
        {
            return Fail();
        }

        await EnsureInitAsync().ConfigureAwait(false);
        var text = await _log.RenderAllAsync(args[0]).ConfigureAwait(false);
        return new IpcAck(true, text);
    }

    // Sets a named agent setting; handles the log capture level and the routing-log switch.
    private IpcAck SetSetting(IReadOnlyList<string> args)
    {
        if (args.Count < 2)
        {
            return Fail();
        }

        switch (args[0])
        {
#if DEBUG_COMMANDS
            case "startup-memory-trim" when args[1] is "on" or "off":
                VpnBridge.SetStartupMemoryTrim(args[1] == "on");
                return Ok();
#endif
            case "log-level":
                _logLevel = KnownLogLevel(args[1]);
                _log.SetCaptureLevel(_logLevel);
                Save();
                PushSnapshot();
                return Ok();
            case "route-log":
                _routeLog = IsOn(args[1]);
                _log.SetRouteLog(_routeLog);
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.DirectTcp:
                _directTcp = IsOn(args[1]);
                RequireRestart();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.ExcludeRoutes:
                _excludeRoutes = IsOn(args[1]);
                RequireRestart();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.LocalInTunnel:
                _localInTunnel = IsOn(args[1]);
                RequireRestart();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.RouteTtl:
                if (!SettingKeys.TryParseRouteTtl(args[1], out var ttl))
                {
                    return Fail();
                }

                _routeTtl = ttl;
                VpnBridge.WriteRouteTtl(ttl);
                if (VpnBridge.IsRunning(Application.Context))
                {
                    VpnBridge.RequestRouteTtl(Application.Context);
                }

                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.SplitRouteLimit:
                if (!SettingKeys.TryParseSplitRouteLimit(args[1], out var splitThreshold))
                {
                    return Fail();
                }

                _splitLimit = splitThreshold;
                RequireRestart();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.TunnelNotice:
                if (!TunnelNoticeModes.IsKnown(args[1]))
                {
                    return Fail();
                }

                _tunnelNotice = args[1];
                _downNotice = string.Empty;
                Save();
                _ = RetellRunningAsync();
                PushSnapshot();
                return Ok();
            case "allow-prerelease":
            case SettingKeys.UpdateChannel:
                var channel = args[0] == SettingKeys.UpdateChannel
                    ? UpdateChannels.Of(args[1], string.Empty)
                    : UpdateChannels.Of(IsOn(args[1]));
                if (channel.Length == 0)
                {
                    return Fail();
                }

                _updater.PickedChannel = channel;
                _updater.RememberTestChannel();
                Save();
                RecheckUpdate();
                return Ok();
            case SettingKeys.TestUpdateUrl:
                if (TestUpdateFeed.BaseUrl(args[1]) is not { } testUrl)
                {
                    return Fail();
                }

                _updater.TestUpdateUrl = testUrl;
                Save();
                RecheckUpdate();
                return Ok();
            case SettingKeys.UpdateSource:
                if (UpdateSources.Choice(args[1]) is not { } choice)
                {
                    return Fail();
                }

                _updater.Choice = choice;
                Save();
                RecheckUpdate();
                return Ok();
            case "geo-auto-check":
                _geoAutoCheck = IsOn(args[1]);
                _geoSchedule.Notify();
                Save();
                PushSnapshot();
                return Ok();
            case "geo-check-interval-hours":
                _geoCheckIntervalHours = GeoInterval(args[1]);
                _geoSchedule.Notify();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.SubscriptionAutoRefresh:
                _subscriptionAutoRefresh = IsOn(args[1]);
                _subscriptionSchedule.Notify();
                _linkedSubscriptions.SignalChange();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.SubscriptionRefreshInterval:
                _subscriptionIntervalHours = SubscriptionInterval(args[1]);
                _subscriptionSchedule.Notify();
                Save();
                PushSnapshot();
                return Ok();
            case SettingKeys.ProxyEnabled:
            case SettingKeys.ProxyAnonymous:
            case SettingKeys.ProxySocksPort:
            case SettingKeys.ProxyHttpPort:
            case SettingKeys.ProxyCredentials:
                if (!TryProxySetting(args[0], args[1], out var options))
                {
                    return Fail();
                }

                _proxyOptions = options;
                Save();
                PublishProxy();
                PushSnapshot();
                return Ok();
            case PeriodicReconnectKey:
            case ReconnectIntervalKey:
                return new IpcAck(false, IpcMessage.Key("Android_ReconnectFixed", args[0], ConnectRetry.CeilingSeconds));
            default:
                return Ok();
        }
    }

    // The single user/password pair became a list; a pair stored by an earlier version becomes its first account.
    private static LocalProxyOptions ReadProxy(JsonElement stored)
    {
        var options = JsonSerializer.Deserialize<LocalProxyOptions>(stored.GetRawText()) ?? new LocalProxyOptions();
        if (options.Credentials.Length > 0
            || !stored.TryGetProperty("User", out var user)
            || user.GetString() is not { Length: > 0 } name)
        {
            return options;
        }

        var password = stored.TryGetProperty("Password", out var secret) ? secret.GetString() ?? string.Empty : string.Empty;
        return options with { Credentials = $"{name}:{password}" };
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

    // The tunnel process owns the listener: it takes the settings now if it runs, and at its next start if not.
    private void PublishProxy()
    {
        VpnBridge.WriteProxy(_proxyOptions);
        VpnBridge.RequestProxy(Application.Context);
    }

    // Records a UI diagnostic line in the agent log.
    private IpcAck LogClient(IReadOnlyList<string> args)
    {
        if (args.Count > 0 && args[0].Length > 0)
        {
            _log.Warn("ui", args[0]);
        }

        return Ok();
    }

    // Renders the configuration the tunnel runs on, or would run on at the next connect.
    private async Task<IpcAck> GetRuntimeConfigAsync()
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var configName = ConfigRoutingMemory.ConnectionTarget(_selectedTarget, _boundTarget, _active);
        var report = new System.Text.StringBuilder();
        report.Append("config       : ").Append(configName ?? "(none)").Append('\n');
        report.Append("status       : ").Append(_boundStatus).Append('\n');
        report.Append("active       : ").Append(_active ? "yes" : "no").Append('\n');
        if (configName is not null && _configs.TryGetValue(configName, out var configText))
        {
            var endpoint = ProfileImport.Address(configText);
            var address = endpoint.Length == 0 ? "(none)" : endpoint;
            report.Append("endpoint     : ").Append(address).Append('\n');
            if (XrayClientProfile.IsConfig(configText))
            {
                var transport = EffectiveTransport(configName);
                var settings = XrayTunSettings.Resolve(transport);
                var ipv6 = settings.Ipv6 ? "on" : "off";
                report.Append("carrier      : Xray TUN\n");
                report.Append("mtu          : ").Append(settings.Mtu).Append('\n');
                report.Append("ipv6         : ").Append(ipv6).Append('\n');
            }
        }

        var useRouter = RouterEnabled(configName);
        var (appMode, appPkgs, bypassPkgs) = await ResolveAppSplitFromRoutingAsync(useRouter).ConfigureAwait(false);
        report.Append("app rules    : ").Append(AppRulesLine(appMode, appPkgs.Length, AttributedNow())).Append('\n');
        report.Append("apps off tun : ").Append(bypassPkgs.Length == 0 ? "none" : string.Join(", ", bypassPkgs)).Append('\n');
        AppendRoutingReport(report);
        report.Append("log level    : ").Append(_logLevel).Append('\n');
        report.Append("direct tcp   : ").Append(_directTcp ? "on" : "off").Append('\n');
        report.Append("exclude routes: ").Append(_excludeRoutes ? "on" : "off").Append('\n');
        report.Append("local in tun : ").Append(_localInTunnel ? "on" : "off").Append('\n');
        report.Append("tunnel notice: ").Append(_tunnelNotice).Append('\n');
        report.Append("route log    : ").Append(_routeLog ? "on" : "off").Append('\n');
        return new IpcAck(true, report.ToString());
    }

    // The applications the list keeps off the tunnel, appended to the connect line.
    private static string BypassLine(int apps) => apps == 0 ? string.Empty : $", {apps} application(s) off the tunnel";

    // What the applications a list names get in the session the next connect builds.
    private static string AppRulesLine(string mode, int apps, bool attributed)
    {
        if (mode == "off" || apps == 0)
        {
            return "off";
        }

        return attributed
            ? $"{apps} application(s) tunneled on top of the rules"
            : $"{apps} application(s) alone ride the tunnel, the rest pass every rule by";
    }

    // Appends the selected routing list and its rule counts to the runtime report.
    private void AppendRoutingReport(System.Text.StringBuilder report)
    {
        if (RoutedList is not { } listId)
        {
            report.Append("routing list : (off)\n");
            return;
        }

        var summary = _routingSummaries?.FirstOrDefault(r => r.Id == listId);
        report.Append("routing list : ").Append(summary?.Name ?? listId.ToString(CultureInfo.InvariantCulture)).Append('\n');
        report.Append("  routes         : ").Append(summary?.RouteCount ?? 0).Append('\n');
        report.Append("  domains        : ").Append(summary?.DomainCount ?? 0).Append('\n');
    }

    private static bool IsKnownLogTable(string name) => name is SqliteLogStore.AgentTable or SqliteLogStore.DnsTable
        or SqliteLogStore.RoutesTable or SqliteLogStore.ChecksTable or SqliteLogStore.ProbeTable;

    private static string KnownLogLevel(string token)
    {
        return token switch
        {
            "none" or "trace" or "debug" or "info" or "warning" or "error" => token,
            _ => "info",
        };
    }

    private static IpcAck Ok() => new(true, string.Empty);

    private static IpcAck Fail() => new(false, string.Empty);
}
