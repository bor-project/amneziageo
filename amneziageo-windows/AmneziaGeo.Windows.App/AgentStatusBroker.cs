using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Status snapshots broker for UI clients.
/// </summary>
internal partial class AgentStatusBroker(
    GeoFileUpdater geoFileUpdater,
    GeoUpdateChecker geoUpdateChecker,
    AgentControl control,
    SettingsStore settingsStore,
    UpdateChecker updateChecker,
    UpdateState updateState,
    RouteManager routes,
    LogLevelController logLevel,
    LogLevelWatcher logSettings,
    DiagnosticsCollector diagnostics,
    SqliteLogStore logStore,
    ScopedStoreFactory storeFactory,
    IGeoFileStore geoFiles,
    ServiceManager serviceManager,
    UserStoreRegistry registry,
    ActiveTunnelScope activeScope,
    RuntimeInspector inspector,
    CheckService checks,
    LocalProxyService proxy,
    WindowsHotspotService hotspot,
    GeoHttp geoHttp,
    TunnelDutyRoster roster,
    ILogger<AgentStatusBroker> logger)
{
    internal event Action? SubscriptionUpdateNeeded;

    private readonly List<PipeConnection> _clients = [];
    private readonly Lock _gate = new();
    private long _snapshotRevision;
    private readonly Dictionary<string, LogChangeFeed> _logFeeds = new(StringComparer.Ordinal);

    internal bool HasFullSubscribers
    {
        get
        {
            lock (_gate)
            {
                return _clients.Exists(client => !client.TrayOnly);
            }
        }
    }

    // Per-connection user scope: command handlers read the store/configRepo/geo of the connecting user.
    private readonly AsyncLocal<BrokerScope?> _connectionScope = new();
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, BrokerScope> _scopes = new(StringComparer.OrdinalIgnoreCase);
    private BrokerScope? _defaultScope;

    protected BrokerScope CurrentScope => _connectionScope.Value ?? (_defaultScope ??= ScopeFor(AppDataRoot.Base()));

    // The tunnel this broker drives.
    protected AgentControl Control => control;

    // Resolve the acting user's data surfaces from the current connection scope.
    private IStateStore store => CurrentScope.Store;

    // One search of the programs of the machine at a time.
    private readonly SemaphoreSlim _finding = new(1, 1);
    private ConfigRepository configRepo => CurrentScope.ConfigRepo;
    private GeoConfigurator geo => CurrentScope.Geo;

    private BrokerScope ScopeFor(string userRoot, string? sid = null)
    {
        var key = Path.TrimEndingDirectorySeparator(Path.GetFullPath(userRoot));
        var scope = _scopes.GetOrAdd(key, root =>
        {
            var scopeStore = storeFactory.For(root);
            var scopeGeo = new GeoConfigurator(scopeStore, geoFiles);
            var made = default(BrokerScope);
            var offers = new ServerOffers(
                scopeStore,
                OfferNote,
                geo: scopeGeo,
                fetch: sources => EnqueueGeoRefresh(sources, forceResolve: false),
                rerouted: () => MarkRestartRequired(),
                take: (ids, ct) => TakeVersionsAsync(made!, ids, ct),
                carried: IsRunningMember,
                insidePath: (config, address, _) => Task.FromResult(IsRunningMember(config) && TunnelHello.Reaches(routes, config, address)),
                askConfined: (config, point, ct) => IsRunningMember(config) ? TunnelHello.AskAsync(routes, config, point, ct)
                    : Task.FromResult(new HelloReply(null, false)));
            made = new BrokerScope(root, scopeStore, new ConfigRepository(scopeStore, serviceManager), scopeGeo, offers);
            offers.VpnCatalogUpdated += OnVpnCatalogUpdated;
            offers.SubscriptionUpdateNeeded += _ => SubscriptionUpdateNeeded?.Invoke();
            offers.RoutesChanged += name =>
            {
                if (activeScope.IsOwnedBy(made.UserRoot, made.Sid) && IsConnectedMember(name))
                {
                    MarkRestartRequired(name);
                }
            };
            return made;
        });
        if (sid is not null)
        {
            scope.Sid = sid;
        }

        return scope;
    }

    // The connecting client's user scope, or the default scope when the identity cannot be resolved.
    private BrokerScope ResolveScope(NamedPipeServerStream stream)
    {
        var resolved = UserContext.ResolveClient(stream);
        if (resolved is null)
        {
            logger.LogWarning("could not tell which user the app window belongs to, so the configurations under {Root} are served; a different user may see the wrong library", AppDataRoot.Base());
        }

        return ScopeFor(resolved?.Root ?? AppDataRoot.Base(), resolved?.Sid);
    }

    // Tracks progress and completion for each active source.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (GeoDownload Download, bool Finished)> _updating = new(StringComparer.Ordinal);
    private readonly SemaphoreSlim _geoDownloadGate = new(1, 1);

    // Per-source "update available" flag; surfaced on SourceEntry.

    // Per-source last failure message; surfaced on SourceEntry.
    private readonly System.Collections.Concurrent.ConcurrentDictionary<string, string> _lastError = new(StringComparer.Ordinal);

    // Serializes the update download-phase / cancel transitions, which arrive from concurrent pipe handlers.
    private readonly object _updateStateGate = new();

    // What kept the last check of a server from a release, and when it began.
    private UpdateFault _updateFault = UpdateFault.None;

    private readonly UpdateCheckQueue _updateChecks = new();
    private readonly UpdateCheckSchedule _updateSchedule = new(TimeProvider.System);
    private readonly SemaphoreSlim _updateWake = new(0, 1);
    private BrokerScope? _updateScope;
    private long _updateSelectionRevision;
    private long _updateOfferRevision;

    // How long an install is held when its setup cannot be followed.
    private static readonly TimeSpan _installHold = TimeSpan.FromMinutes(10);

    // At most one geo-refresh session at a time; concurrent triggers queue (sources unioned, force OR-ed).
    private readonly object _geoSessionGate = new();
    private bool _geoRunning;
    private bool _geoQueued;
    private bool _geoQueuedForce;
    private readonly HashSet<string> _geoQueuedNames = new(StringComparer.Ordinal);

    // Bumped when a geo refresh session actually changed the local bases; surfaced so the tray can announce it.
    private int _geoUpdatedTick;

    /// <summary>
    /// Config reflected on the connection card.
    /// </summary>
    public string? BoundTarget => control.HoldingWithdrawal ? null
        : control.Running ? (control.RunningTarget ?? control.Target) : control.Target;

    /// <summary>
    /// Handles a connected client: sends the current snapshot, then reads until the client disconnects.
    /// </summary>
    public async Task HandleClientAsync(
        NamedPipeServerStream stream,
        bool trayOnly,
        CancellationToken ct)
    {
        var connection = new PipeConnection(stream) { TrayOnly = trayOnly };
        var scope = ResolveScope(stream);
        connection.Scope = scope;
        _connectionScope.Value = scope;
        lock (_gate)
        {
            _clients.Add(connection);
        }

        logger.LogInformation("status client connected for {Root}", scope.UserRoot);
        try
        {
            var revision = Interlocked.Increment(ref _snapshotRevision);
            var json = await BuildJsonAsync(scope, trayOnly, ct).ConfigureAwait(false);
            await connection.SendSnapshotAsync(json, revision, ct).ConfigureAwait(false);
            if (!trayOnly && control.Running)
            {
                control.SignalStatus();
            }

            using (var reader = new StreamReader(stream, new UTF8Encoding(false), false, 1024, leaveOpen: true))
            {
                while (!ct.IsCancellationRequested)
                {
                    var line = await reader.ReadLineAsync(ct);
                    if (line is null)
                    {
                        break;
                    }

                    if (line.Length == 0)
                    {
                        continue;
                    }

                    await HandleLineAsync(connection, line, ct);
                }
            }
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
        {
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "the connection to the app window broke unexpectedly; it is closed and the window reconnects by itself, the tunnel is unaffected");
        }
        finally
        {
            lock (_gate)
            {
                _clients.Remove(connection);
                StopLogFeedIfIdle(connection.LogTable);
            }

            if (connection.UiAttached)
            {
                hotspot.DetachUi();
            }

            if (connection.LinkWatch is { } watch)
            {
                await watch.DisposeAsync().ConfigureAwait(false);
            }

            connection.Dispose();
            logger.LogInformation("status client disconnected");
        }
    }

    /// <summary>
    /// Pushes a fresh snapshot to all clients when it differs from the last one sent.
    /// </summary>
    public async Task BroadcastIfChangedAsync(
        CancellationToken ct,
        bool includeTray = true)
    {
        List<PipeConnection> clients;
        lock (_gate)
        {
            if (_clients.Count == 0)
            {
                return;
            }

            clients = includeTray ? [.. _clients] : _clients.FindAll(client => !client.TrayOnly);
        }

        var revision = Interlocked.Increment(ref _snapshotRevision);
        foreach (var group in clients.GroupBy(client => (client.Scope, client.TrayOnly)))
        {
            var (scope, trayOnly) = group.Key;
            if (scope is null)
            {
                continue;
            }

            var json = await BuildJsonAsync(scope, trayOnly, ct).ConfigureAwait(false);
            foreach (var target in group)
            {
                try
                {
                    await target.SendSnapshotAsync(json, revision, ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (ex is IOException or OperationCanceledException or ObjectDisposedException)
                {
                    logger.LogDebug(ex, "Status client disconnected during a snapshot");
                }
            }
        }
    }

    private async Task HandleLineAsync(PipeConnection connection, string line, CancellationToken ct)
    {
        var envelope = JsonSerializer.Deserialize<IpcEnvelope>(line, IpcJson.Options);
        if (envelope is not { Type: IpcContract.CommandType, Command: not null })
        {
            return;
        }

        if (envelope.Command.Op == IpcContract.OpAttachUi)
        {
            // UI presence is informational only: a live tunnel outlives the loss of every window (a tray crash,
            // Task Manager end-task, or an upgrade gap) and comes down only on an explicit user disconnect / exit
            // or an agent-service stop. A VPN must not fail open when its front-end dies.
            if (!connection.UiAttached)
            {
                connection.UiAttached = true;
                hotspot.AttachUi();
                proxy.RequestRefresh();
            }

            logger.LogInformation("UI session attached");

            // The window shows what the servers offer; they are asked now so the next snapshot carries it.
            await WarmOffersAsync(ct);
            var attachAck = JsonSerializer.Serialize(new IpcEnvelope(IpcContract.AckType, Ack: new IpcAck(true, "attached")), IpcJson.Options);
            await connection.SendAsync(attachAck, ct);
            return;
        }

        if (envelope.Command.Op == IpcContract.OpWatchLink)
        {
            var watchAck = SetLinkWatch(connection, envelope.Command.Args, ct);
            var reply = new IpcEnvelope(IpcContract.AckType, Ack: watchAck);
            var watchLine = JsonSerializer.Serialize(reply, IpcJson.Options);
            await connection.SendAsync(watchLine, ct).ConfigureAwait(false);
            return;
        }

        if (envelope.Command.Op == IpcContract.OpWatchLog)
        {
            var watchAck = SetLogWatch(connection, envelope.Command.Args, ct);
            var reply = new IpcEnvelope(IpcContract.AckType, Ack: watchAck);
            var watchLine = JsonSerializer.Serialize(reply, IpcJson.Options);
            await connection.SendAsync(watchLine, ct).ConfigureAwait(false);
            return;
        }

        var ack = await ExecuteCommandAsync(envelope.Command, ct);
        var ackLine = JsonSerializer.Serialize(new IpcEnvelope(IpcContract.AckType, Ack: ack), IpcJson.Options);
        await connection.SendAsync(ackLine, ct);
        if (ack.Ok && envelope.Command.Op is not (IpcContract.OpLogClient or IpcContract.OpLinkNow or IpcContract.OpReadLog))
        {
            await BroadcastIfChangedAsync(ct);
        }
    }

    private IpcAck SetLogWatch(
        PipeConnection connection,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (connection.TrayOnly || args.Count > 1 || (args.Count == 1 && !IsKnownTable(args[0])))
        {
            return new IpcAck(false, "invalid log watch");
        }

        var table = args.Count == 1 ? args[0] : null;
        lock (_gate)
        {
            var previous = connection.LogTable;
            if (table is not null && GetLogFeed(table, ct) is null)
            {
                return new IpcAck(false, "log watch unavailable");
            }

            connection.LogTable = table;
            StopLogFeedIfIdle(previous);
            return new IpcAck(true, string.Empty);
        }
    }

    private LogChangeFeed? GetLogFeed(string table, CancellationToken ct)
    {
        if (!_logFeeds.TryGetValue(table, out var feed))
        {
            var name = LogChangeFeed.SignalName(table);
            feed = LogChangeFeed.Open(name, () => LogViewers(table), logger, ct);
            if (feed is not null)
            {
                _logFeeds.Add(table, feed);
            }
        }

        return feed;
    }

    private PipeConnection[] LogViewers(string table)
    {
        lock (_gate)
        {
            return _clients.Where(client => client.LogTable == table).ToArray();
        }
    }

    private void StopLogFeedIfIdle(string? table)
    {
        if (table is not null && _logFeeds.TryGetValue(table, out var feed)
            && feed.Followers == 0 && !_clients.Exists(client => client.LogTable == table))
        {
            _logFeeds.Remove(table);
            feed.Dispose();
        }
    }

    private IpcAck SetLinkWatch(
        PipeConnection connection,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        if (connection.TrayOnly || args.Count == 0 || connection.Scope is not { } scope)
        {
            return new IpcAck(false, "invalid link watch");
        }

        var id = args[0];
        var owned = activeScope.IsOwnedBy(scope.UserRoot, scope.Sid);
        if (args.Count == 1 || !owned)
        {
            connection.LinkWatch?.Clear(id);
            return new IpcAck(true, string.Empty);
        }

        connection.LinkWatch ??= new LinkPipeWatch(
            connection.SendAsync,
            _ => activeScope.IsOwnedBy(scope.UserRoot, scope.Sid),
            ex => logger.LogDebug(ex, "Link watcher disconnected"),
            ct);
        var names = args.Skip(1).Distinct(StringComparer.Ordinal);
        connection.LinkWatch.Replace(id, names, checks.LinkProbe);
        return new IpcAck(true, string.Empty);
    }

    private static Task<IpcAck> CheckQuicSupportAsync(CancellationToken ct) =>
        Task.Run(() =>
        {
            var supported = QuicProxyRuntime.IsAvailable;
            return new IpcAck(true, supported ? "true" : "false");
        }, ct);

    private async Task<IpcAck> ExecuteCommandAsync(IpcCommand command, CancellationToken ct)
    {
        try
        {
            if (await TransportProxyCommands.TryExecuteAsync(store, command, ct,
                probe: (record, token) => WindowsProxyTransport.ProbeAsync(record, store, token), running: RunningMembers(), changed: config =>
                {
                    if (IsRunningMember(config))
                    {
                        MarkRestartRequired(config);
                    }
                }, actual: command.Op is IpcContract.OpSaveTransportProxy or IpcContract.OpRemoveTransportProxy
                    || command.Op == IpcContract.OpProxyFailover && command.Args.Count is 2 or 3
                    ? await RunningTransportProxiesAsync(ct).ConfigureAwait(false) : null).ConfigureAwait(false) is { } proxyAck)
            {
                return proxyAck;
            }

            return command.Op switch
            {
                IpcContract.OpAddConfig => await AskServersAsync(await AddConfigAsync(command.Args, ct), ct),
                IpcContract.OpServerOffer when command.Args.Count > 0 =>
                    await CurrentScope.Offers.RoutesAsync(command.Args, OfferChangedAsync,
                        request => RefreshSubscriptionAsync(request, ct), ct).ConfigureAwait(false),
                IpcContract.OpServerOffer => await ServerOfferAsync(ct),
                IpcContract.OpCheckQuicSupport when command.Args.Count == 0 => await CheckQuicSupportAsync(ct).ConfigureAwait(false),
                IpcContract.OpAskServers => await RefreshProxyCatalogAsync(command.Args, ct).ConfigureAwait(false),
                IpcContract.OpSetGeo => await SetGeoAsync(command.Args, ct),
                IpcContract.OpSetWebSocket => await SetWebSocketAsync(command.Args, ct),
                IpcContract.OpSetProfileChoices => await ProfileChoiceCommands.SetAsync(store, command.Args, ct).ConfigureAwait(false),
                IpcContract.OpSetXrayTun => await ProfileChoiceCommands.SetXrayTunAsync(store, command.Args, ct).ConfigureAwait(false),
                IpcContract.OpSetServicesPort => await ConfigServicePortCommands.SetAsync(store, command.Args,
                    command.Args.Count > 0 && await configRepo.ExistsAsync(command.Args[0], ct).ConfigureAwait(false), ct).ConfigureAwait(false),
                IpcContract.OpSetSignal => await SetSignalAsync(command.Args, ct),
                IpcContract.OpSetHoldTraffic => await SetHoldTrafficAsync(command.Args, ct),
                IpcContract.OpSetConfigDns => await SetConfigDnsAsync(command.Args, ct),
                IpcContract.OpSetConfigVpnDns => await SetConfigVpnDnsAsync(command.Args, ct),
                IpcContract.OpSetConfigExclusions => await SetConfigExclusionsAsync(command.Args, ct),
                IpcContract.OpListLocalSubnets => ListLocalSubnets(),
                IpcContract.OpListTunnelSubnets => await ListTunnelSubnetsAsync(ct),
                IpcContract.OpListGeo => await ListGeoAsync(ct),
                IpcContract.OpGetGeoEntries => await GetGeoEntriesAsync(command.Args, ct),
                IpcContract.OpListProcesses => ListProcesses(),
                IpcContract.OpSaveRoutingList => await SaveEditableListAsync(command.Args, null, ct).ConfigureAwait(false),
                IpcContract.OpRemoveRoutingList => await OfferedLists.ReadOnlyRefusalAsync(store, command.Args, ct) ?? await RemoveRoutingListAsync(command.Args, ct),
                IpcContract.OpUpdateRoutingList => Searched(await UpdateRoutingListAsync(command.Args, ct)),
                IpcContract.OpReorderRoutingLists => await ReorderRoutingListsAsync(command.Args, ct),
                IpcContract.OpGetRoutingList => await GetRoutingListAsync(command.Args, ct),
                IpcContract.OpCountRoutes => await CountRoutesAsync(command.Args, ct),
                IpcContract.OpSetRoutingSettings => await OfferedLists.ReadOnlyRefusalAsync(store, command.Args, ct) ?? await SetRoutingSettingsAsync(command.Args, ct),
                IpcContract.OpGetRoutingSettings => await GetRoutingSettingsAsync(command.Args, ct),
                IpcContract.OpAssignRouting => await AssignRoutingAsync(command.Args, ct),
                IpcContract.OpSetConnection => await SetConnectionAsync(command.Args, ct),
                IpcContract.OpSetSetting => await SetSettingAsync(command.Args, ct),
                IpcContract.OpSelectConfig => await SelectConfigAsync(command.Args, ct),
                IpcContract.OpAddSubscription => await AskNewServersAsync(await AddSubscriptionAsync(command.Args, ct), ct),
                IpcContract.OpListSubscriptions => await Subscriptions().ListAsync(command.Args, ct).ConfigureAwait(false),
                IpcContract.OpApplyConfigUpdate => await ApplyConfigurationUpdateAsync(command.Args, ct),
                IpcContract.OpSelectVpnNode or IpcContract.OpPrioritizeVpnNode =>
                    await ApplyVpnNodeAsync(command, ct).ConfigureAwait(false),
                IpcContract.OpListVpnNodes or IpcContract.OpRenameVpnNode or IpcContract.OpMoveVpnNode =>
                    await VpnPriorityCommands.ExecuteAsync(store, command, ct).ConfigureAwait(false),
                IpcContract.OpResetHelloCache => await ResetHelloCacheAsync(command.Args, ct).ConfigureAwait(false),
                IpcContract.OpRefreshSubscription or IpcContract.OpRetrySubscriptionProfile =>
                    await RefreshSubscriptionAsync(command, ct).ConfigureAwait(false),
                IpcContract.OpRemoveSubscription => await RemoveSubscriptionAsync(command.Args, ct),
                IpcContract.OpConfigSubscription => await ConfigSubscriptionAsync(command.Args, ct),
                IpcContract.OpAddSource => await AddSourceAsync(command.Args, ct),
                IpcContract.OpRemoveSource => await RemoveSourceAsync(command.Args, ct),
                IpcContract.OpEditSource => await EditSourceAsync(command.Args, ct),
                IpcContract.OpUpdateSources => await UpdateSourcesAsync(ct),
                IpcContract.OpRestoreGeoDefaults => await RestoreGeoDefaultsAsync(ct).ConfigureAwait(false),
                IpcContract.OpUpdateSource => await UpdateSourceAsync(command.Args, ct),
                IpcContract.OpCheckSources => await CheckSourcesAsync(ct),
                IpcContract.OpRefreshSources => await RefreshSourcesAsync(ct),
                IpcContract.OpCheckSource => await CheckSourceAsync(command.Args, ct),
                IpcContract.OpGetConfig => await GetConfigAsync(command.Args, ct),
                IpcContract.OpImportConfig => await AskServersAsync(await ImportConfigAsync(command.Args, ct), ct),
                IpcContract.OpEditConfig => await AskServersAsync(await EditConfigAsync(command.Args, ct), ct),
                IpcContract.OpRemoveConfig => await RemoveConfigAsync(command.Args, ct),
                IpcContract.OpRenameConfig => await RenameConfigAsync(command.Args, ct),
                IpcContract.OpReorderConfigs => await ReorderConfigsAsync(command.Args, ct),
                IpcContract.OpCopyConfig => await CopyConfigAsync(command.Args, ct),
                IpcContract.OpExportBundle => await ExportBundleAsync(command.Args, ct),
                IpcContract.OpImportBundle => await AskNewServersAsync(await ImportBundleAsync(command.Args, ct), ct),
                IpcContract.OpCheckUpdate => await CheckUpdateAsync(command.Args, ct),
                IpcContract.OpReportUpdateDownload => await ReportUpdateDownloadAsync(command.Args, ct),
                IpcContract.OpCancelUpdateDownload => await CancelUpdateDownloadAsync(ct),
                // The window owns the setup here: it pumps the bytes and runs the installer itself.
                IpcContract.OpDownloadUpdate or IpcContract.OpApplyUpdate => new IpcAck(false, IpcMessage.Key("Agent_UpdateRunByWindow")),
                IpcContract.OpDownloadGeo => await DownloadGeoAsync(ct),
                IpcContract.OpCollectDiagnostics => await CollectDiagnosticsAsync(ct),
                IpcContract.OpReadLog => await ReadLogAsync(command.Args, ct),
                IpcContract.OpClearLog => await ClearLogAsync(command.Args, ct),
                IpcContract.OpExportLog => await ExportLogAsync(command.Args, ct),
                IpcContract.OpGetRuntimeConfig => await GetRuntimeConfigAsync(ct),
                IpcContract.OpGetSessions => await GetSessionsAsync(ct),
                IpcContract.OpKnownHosts => await KnownHostsAsync(ct),
                IpcContract.OpCheckChannel => await CheckChannelAsync(command.Args, ct),
                IpcContract.OpCheckServers => await checks.ServersAsync(store, ct),
                IpcContract.OpProbeServers => await checks.ProbeServersAsync(store, ct),
                IpcContract.OpLinkNow => LookAtLink(),
                IpcContract.OpCheckTarget => await CheckTargetAsync(command.Args, ct),
                IpcContract.OpProbeTarget => await ProbeTargetAsync(command.Args, ct),
                IpcContract.OpLogClient => LogClient(command.Args),
                IpcContract.OpRepairNetwork => await RepairNetworkAsync(ct).ConfigureAwait(false),
                _ => await UnknownAsync(command, ct),
            };
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the request '{Op}' from the app could not be carried out; nothing was changed", command.Op);
            return new IpcAck(false, ex.Message);
        }
    }

    /// <summary>
    /// A request this agent has no handler for. The mode answers its own here.
    /// </summary>
    protected virtual Task<IpcAck> UnknownAsync(IpcCommand command, CancellationToken ct)
    {
        return Task.FromResult(new IpcAck(false, $"unknown command: {command.Op}"));
    }

    private async Task<IpcAck> RepairNetworkAsync(CancellationToken ct)
    {
        await RoutingCacheRepair.RequestAsync(store, ct).ConfigureAwait(false);
        var scope = CurrentScope;
        var active = RunningMembers();
        if (active.Count > 0 && !activeScope.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_TunnelOwnedByOther"));
        }

        if (active.Count > 0)
        {
            ReconnectForNetworkRepair(active);
        }
        else if (InstallerMaintenance.TransientTunnels().Count == 0)
        {
            InstallerMaintenance.RestoreDnsRedirect();
        }

        return new IpcAck(true, IpcMessage.Key("General_RoutingRepairRequested"));
    }

    /// <summary>
    /// Reconnects active configurations.
    /// </summary>
    protected virtual void ReconnectForNetworkRepair(IReadOnlyCollection<string> active)
    {
        Control.Invalidate();
    }

    // Records a line from the tray or the app window in the agent log.
    private IpcAck LogClient(IReadOnlyList<string> args)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "log-client requires a message");
        }

        if (ClientLogRow.TryRead(args, out var row))
        {
            WriteClientRow(row);
            return new IpcAck(true, "logged");
        }

        logger.LogWarning("reported by the app window: {Detail}", args[0]);
        return new IpcAck(true, "logged");
    }

    // Puts a client row into the agent log under its own source and time when the log takes its level.
    private void WriteClientRow(ClientLogRow row)
    {
        if (!logLevel.Captures(row.LevelId))
        {
            return;
        }

        logStore.AppendAgent(Math.Min(row.UnixMs, DateTimeOffset.UtcNow.ToUnixTimeMilliseconds()), row.LevelId, row.Source, row.Message);
    }

    private async Task<IpcAck> AddConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "add-config requires a name and a file path");
        }

        var text = await File.ReadAllTextAsync(args[1], ct).ConfigureAwait(false);
        var input = new[] { args[0], text };
        return await ImportConfigAsync(input, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> GetConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "get-config requires a name");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        var current = await configRepo.ReadTextAsync(args[0], ct).ConfigureAwait(false);
        return await ProfileLinkImport.ReadAsync(store, args, current, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> ImportConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "import-config requires a name and config text");
        }

        if (XrayLinkCodec.IsImportBlocked(args[1], XrayProcess.Available))
        {
            return ProfileImport.XrayImportRefusal();
        }

        return await ProfileLinkImport.SaveAsync(store, args, true, InsertConfigAsync, RefreshOrigin, ct).ConfigureAwait(false);
    }

    private void RefreshOrigin(string name, string text)
    {
        var scope = CurrentScope;
        scope.Offers.WarmFresh(name, text, config => ScopedOfferChangedAsync(scope, config), CancellationToken.None);
    }

    private async Task<IpcAck> InsertConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        // Import creates; replacing the text of an existing configuration is edit-config.
        if (await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_ConfigNameTaken", args[0]));
        }

        var rejection = await CheckXrayJsonAsync(args[1], ct).ConfigureAwait(false);
        if (rejection is not null)
        {
            return rejection;
        }

        await configRepo.AddFromTextAsync(args[0], args[1], ct);
        await SelectImportedAsync(args[0], ct).ConfigureAwait(false);
        logger.LogInformation("imported config {Name}", args[0]);
        return new IpcAck(true, IpcMessage.Key("Agent_ConfigImported", args[0]));
    }

    private async Task<IpcAck?> CheckXrayJsonAsync(string text, CancellationToken ct)
    {
        if (!XrayJsonConfig.Recognizes(text))
        {
            return null;
        }

        if (!XrayProcess.Available)
        {
            return ProfileImport.XrayImportRefusal();
        }

        var profile = XrayJsonConfig.Read(text);
        var invalid = IpcMessage.Key("Config_XrayInvalid");
        if (profile is null)
        {
            return new IpcAck(false, invalid);
        }

        try
        {
            var input = new XrayTunInput("ageo-validation", "AmneziaGeo", 1500, ["198.18.0.1/32"]);
            var configuration = XrayConfigBuilder.BuildImported(input, profile);
            await XrayProcess.ValidateAsync(configuration, logger, ct).ConfigureAwait(false);
            return null;
        }
        catch (Exception ex) when (ex is ConnectFailureException or InvalidOperationException or ArgumentException)
        {
            logger.LogWarning(ex, "Xray rejected the imported JSON configuration");
            return new IpcAck(false, invalid);
        }
    }

    private async Task<IpcAck> AddSubscriptionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var outcome = await Subscriptions().AddAsync(args, ct);
        if (!outcome.Ack.Ok && outcome.Ack.SubscriptionSaved)
        {
            await BroadcastIfChangedAsync(ct).ConfigureAwait(false);
        }

        if (outcome.Ack.Ok)
        {
            logger.LogInformation("subscription {Name} brought in {Added} configs", outcome.Name, outcome.Added);
        }
        else if (outcome.Foreign)
        {
            logger.LogWarning("subscription {Name} refused: {Host} is not an AmneziaGeo panel", outcome.Name, SubscriptionCodec.AddressName(args[0]));
        }

        return outcome.Ack;
    }

    private async Task<IpcAck> RefreshSubscriptionAsync(IpcCommand command, CancellationToken ct)
    {
        var service = Subscriptions();
        var retry = command.Op == IpcContract.OpRetrySubscriptionProfile;
        if (!retry)
        {
            var scope = CurrentScope;
            var every = await OfferTargetsAsync(scope, ct).ConfigureAwait(false);
            var targets = await service.HelloTargetsAsync(command.Args, every, ct).ConfigureAwait(false);
            await scope.Offers.AskEachAsync(targets, OfferChangedAsync, ct).ConfigureAwait(false);
        }

        var outcome = retry
            ? await service.RetryProfileAsync(command.Args, ct).ConfigureAwait(false)
            : await service.RefreshAsync(command.Args, ct).ConfigureAwait(false);

        TakeRefreshed(outcome);

        if (outcome.Ack.Ok)
        {
            logger.LogInformation("subscriptions refreshed: {Added} added, {Updated} rewritten, {Gone} gone", outcome.Added, outcome.Updated, outcome.Gone);
        }
        else
        {
            // The subscriptions read before the failed one are already written; the window gets them now.
            await BroadcastIfChangedAsync(ct).ConfigureAwait(false);
        }

        return retry ? outcome.Ack : await AskNewServersAsync(outcome.Ack, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> RemoveSubscriptionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var ack = await Subscriptions().RemoveAsync(args, RunningMembers(), ct);
        if (ack.Ok)
        {
            logger.LogInformation("removed subscription {Name}", args[0]);
        }

        return ack;
    }

    private async Task<IpcAck> ConfigSubscriptionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        return await Subscriptions().ConfigUrlAsync(args, ct);
    }

    private IReadOnlyList<BrokerScope> SubscriptionScopes()
    {
        var root = AppDataRoot.Base();
        var roots = registry.OpenedRoots().Append(root).Append(activeScope.OwnerRoot);
        return [.. roots.Select(user => ScopeFor(user)).Distinct()];
    }

    /// <summary>
    /// Watches each user library for changes on linked subscription servers.
    /// </summary>
    public Task<DateTimeOffset?> WatchLinkedChangesAsync(CancellationToken changed, CancellationToken ct)
    {
        return storeFactory.WatchSubscriptionRoundAsync(WatchScopesAsync);

        async Task<DateTimeOffset?> WatchScopesAsync()
        {
            var pending = SubscriptionScopes().Select(scope => WatchScopeAsync(scope, changed, ct));
            var deadlines = await Task.WhenAll(pending).ConfigureAwait(false);
            return deadlines.Min();
        }
    }

    private async Task<DateTimeOffset?> WatchScopeAsync(
        BrokerScope scope,
        CancellationToken changed,
        CancellationToken ct)
    {
        var previous = _connectionScope.Value;
        try
        {
            _connectionScope.Value = scope;
            var settings = new SettingsStore(scope.Store);
            var subscriptions = Subscriptions();
            return await subscriptions.WatchLinkedChangesAsync(settings.SubscriptionAutoRefreshAsync,
                outcome => SubscriptionRefreshedAsync(scope, outcome, ct), ct, changed, scope.Offers).ConfigureAwait(false);
        }
        finally
        {
            _connectionScope.Value = previous;
        }
    }

    /// <summary>
    /// Refreshes configurations in the known user libraries.
    /// </summary>
    public async Task<DateTimeOffset?> AutoRefreshConfigurationsAsync(
        int fallbackHours,
        bool initial,
        CancellationToken ct)
    {
        var next = default(DateTimeOffset?);
        var previous = _connectionScope.Value;
        try
        {
            foreach (var scope in SubscriptionScopes())
            {
                _connectionScope.Value = scope;
                var service = Subscriptions();
                if (initial)
                {
                    var targets = await OfferTargetsAsync(scope, ct).ConfigureAwait(false);
                    await service.AutoRefreshAsync(fallbackHours, initial, scope.Offers, targets, OfferSettingsChangedAsync,
                        outcome => SubscriptionRefreshedAsync(scope, outcome, ct), ct).ConfigureAwait(false);
                    continue;
                }

                var deadline = await service.RefreshDueAsync(fallbackHours, scope.Offers, OfferSettingsChangedAsync,
                    outcome => SubscriptionRefreshedAsync(scope, outcome, ct), ct).ConfigureAwait(false);
                if (deadline is not null && (next is null || deadline < next))
                {
                    next = deadline;
                }
            }

            return next;
        }
        finally
        {
            _connectionScope.Value = previous;
        }
    }

    private Task SubscriptionRefreshedAsync(
        BrokerScope scope,
        SubscriptionOutcome outcome,
        CancellationToken ct)
    {
        if (activeScope.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            TakeRefreshed(outcome);
        }

        if (!outcome.Ack.Ok)
        {
            logger.LogWarning("subscription {Name} could not be refreshed", outcome.Name);
        }

        return BroadcastIfChangedAsync(ct);
    }

    // Подписки того пользователя, чьё соединение обслуживается.
    private async Task<IpcAck> ApplyConfigurationUpdateAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var outcome = await Subscriptions().ApplyAsync(args, ct).ConfigureAwait(false);
        TakeRefreshed(outcome);
        await BroadcastIfChangedAsync(ct).ConfigureAwait(false);
        return outcome.Ack;
    }

    private async Task CheckConfigurationUpdatesAsync(string config)
    {
        try
        {
            var scope = CurrentScope;
            var settings = await new SettingsStore(scope.Store).LoadAsync(CancellationToken.None).ConfigureAwait(false);
            var outcome = await Subscriptions(scope)
                .CheckForConfigAsync(config, CancellationToken.None, settings.SubscriptionAutoRefresh).ConfigureAwait(false);
            if (activeScope.IsOwnedBy(scope.UserRoot, scope.Sid))
            {
                TakeRefreshed(outcome);
            }

            await BroadcastIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "configuration updates could not be checked");
        }
    }

    private SubscriptionService Subscriptions()
    {
        var scope = CurrentScope;
        return Subscriptions(scope);
    }

    private SubscriptionService Subscriptions(BrokerScope scope)
    {
        var library = new ScopeLibrary(this, scope);
        return new SubscriptionService(geoHttp, scope.Store, library)
        {
            XrayImportEnabled = XrayProcess.Available,
            Offers = scope.Offers,
        };
    }

    // Библиотека конфигураций того пользователя, чьё соединение обслуживается.
    private sealed partial class ScopeLibrary : ISubscriptionLibrary
    {
        private readonly AgentStatusBroker owner;
        private readonly BrokerScope scope;

        /// <summary>
        /// ctor
        /// </summary>
        public ScopeLibrary(AgentStatusBroker broker, BrokerScope context)
        {
            owner = broker;
            scope = context;
        }

        public async Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct)
        {
            return await scope.ConfigRepo.ListAsync(ct);
        }

        public async Task<string?> TextAsync(string name, CancellationToken ct)
        {
            return await scope.ConfigRepo.ExistsAsync(name, ct) ? await scope.ConfigRepo.ReadTextAsync(name, ct) : null;
        }

        public Task AddAsync(string name, string confText, CancellationToken ct)
        {
            return scope.ConfigRepo.AddFromTextAsync(name, confText, ct);
        }

        public Task EditAsync(string name, string confText, CancellationToken ct)
        {
            return scope.ConfigRepo.EditFromTextAsync(name, confText, ct);
        }

        public async Task DropAsync(string name, CancellationToken ct)
        {
            await owner.ForgetConfigAsync(name, ct);
            await scope.ConfigRepo.DropAsync(name, ct);
            await scope.Store.RemoveTunnelStateAsync(name, ct);
            await owner.ClearBindingIfTargetAsync(name, ct);
        }

        public async Task RemoveAsync(string name, CancellationToken ct)
        {
            await owner.ForgetConfigAsync(name, ct);
            await scope.ConfigRepo.RemoveAsync(name, ct);
            await scope.Store.RemoveTunnelStateAsync(name, ct);
            await owner.ClearBindingIfTargetAsync(name, ct);
        }
    }

    private async Task<IpcAck> EditConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "edit-config requires a name and config text");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        var rejection = await CheckXrayJsonAsync(args[1], ct).ConfigureAwait(false);
        if (rejection is not null)
        {
            return rejection;
        }

        if (XrayLinkCodec.IsImportBlocked(args[1], XrayProcess.Available))
        {
            return ProfileImport.XrayImportRefusal();
        }

        return await ProfileLinkImport.SaveAsync(store, args, false, ReplaceConfigAsync, RefreshOrigin, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> ReplaceConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        await configRepo.EditFromTextAsync(args[0], args[1], ct).ConfigureAwait(false);

        // Config text applies on a fresh tunnel; flag a reconnect when the running target is affected.
        if (IsRunningMember(args[0]))
        {
            MarkRestartRequired(args[0]);
        }

        logger.LogInformation("edited config {Name}", args[0]);
        return new IpcAck(true, IpcMessage.Key("Agent_ConfigSaved", args[0]));
    }

    private async Task<IpcAck> RemoveConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "remove-config requires a name");
        }

        var name = args[0];
        if (!await configRepo.ExistsAsync(name, ct))
        {
            return new IpcAck(false, $"unknown config: {name}");
        }

        // Refuse while the config runs a tunnel.
        if (IsRunningMember(name))
        {
            return new IpcAck(false, $"config {name} is running; disconnect first");
        }

        await ForgetConfigAsync(name, ct);
        await configRepo.RemoveAsync(name, ct);
        var selections = VpnNodeSelections.For(store);
        selections.Clear(name);
        await store.RemoveTunnelStateAsync(name, ct);
        await ClearBindingIfTargetAsync(name, ct);

        logger.LogInformation("removed config {Name}", name);
        return new IpcAck(true, $"removed config {name}");
    }

    /// <summary>
    /// Takes a server about to be removed out of whatever else the machine still holds it in.
    /// </summary>
    protected virtual Task ForgetConfigAsync(string name, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Follows a rename wherever else the machine still holds the name.
    /// </summary>
    protected virtual Task RetargetConfigAsync(string oldName, string newName, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// Takes the addresses off the rules a list no longer sends into a tunnel.
    /// </summary>
    protected virtual Task KeepAddressesAsync(long listId, IReadOnlySet<string> tokens, CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    /// <summary>
    /// The rules a list sends into a tunnel, written as they are addressed.
    /// </summary>
    protected async Task<IReadOnlySet<string>> TunnelTokensAsync(long listId, CancellationToken ct)
    {
        var tokens = new HashSet<string>(StringComparer.Ordinal);
        var list = await store.GetRoutingListAsync(listId, ct).ConfigureAwait(false);
        if (list is null)
        {
            return tokens;
        }

        foreach (var rule in list.Rules.Where(rule => rule.Role == RouteRole.Proxy))
        {
            tokens.Add(GeoConfigurator.Format(rule));
        }

        return tokens;
    }

    // Clear target binding when the removed config was selected.
    private async Task ClearBindingIfTargetAsync(string name, CancellationToken ct)
    {
        if (string.Equals(name, control.Target, StringComparison.Ordinal))
        {
            control.ClearTarget();
            await store.SetSettingAsync(AgentControl.SelectedTargetKey, string.Empty, ct);
        }
    }

    private async Task<IpcAck> CopyConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2 || string.IsNullOrWhiteSpace(args[0]) || string.IsNullOrWhiteSpace(args[1]))
        {
            return new IpcAck(false, "copy-config requires the source and destination name");
        }

        var source = args[0];
        var destination = args[1].Trim();
        if (!await configRepo.ExistsAsync(source, ct))
        {
            return new IpcAck(false, $"unknown config: {source}");
        }

        if (await configRepo.ExistsAsync(destination, ct))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", destination));
        }

        await configRepo.CopyAsync(source, destination, ct);
        await TransportProxyPortability.ApplyAsync(store, destination,
            await TransportProxyPortability.ExportAsync(store, source, ct).ConfigureAwait(false), ct).ConfigureAwait(false);
        logger.LogInformation("copied config {Source} -> {Dest}", source, destination);
        return new IpcAck(true, IpcMessage.Key("Agent_ConfigCopied", destination));
    }

    private async Task<IpcAck> ReorderConfigsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return new IpcAck(false, "reorder-configs requires the ordered names");
        }

        foreach (var name in args)
        {
            if (!await configRepo.ExistsAsync(name, ct))
            {
                return new IpcAck(false, $"unknown config: {name}");
            }
        }

        await configRepo.ReorderAsync(args, ct);
        return new IpcAck(true, "reordered configs");
    }

    private async Task<IpcAck> RenameConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2 || string.IsNullOrWhiteSpace(args[0]) || string.IsNullOrWhiteSpace(args[1]))
        {
            return new IpcAck(false, "rename-config requires the current and new name");
        }

        var oldName = args[0];
        var newName = args[1].Trim();
        if (string.Equals(oldName, newName, StringComparison.Ordinal))
        {
            return new IpcAck(true, IpcMessage.Key("Agent_NameUnchanged"));
        }

        if (!await configRepo.ExistsAsync(oldName, ct))
        {
            return new IpcAck(false, $"unknown config: {oldName}");
        }

        if (await configRepo.ExistsAsync(newName, ct))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NameTaken", newName));
        }

        await configRepo.RenameAsync(oldName, newName, ct);

        var selections = VpnNodeSelections.For(store);
        selections.Rename(oldName, newName);
        control.RetargetName(oldName, newName);
        await RetargetConfigAsync(oldName, newName, ct);

        logger.LogInformation("renamed config {Old} -> {New}", oldName, newName);
        return new IpcAck(true, IpcMessage.Key("Agent_RenamedTo", newName));
    }

    // Export selection from OpExportBundle's arg0 JSON; all arrays optional. A routing list goes by its number or
    // by its name; RoutingRules maps that word to the rule tokens to KEEP; an absent list keeps all its rules.
    private sealed record SelectionRequest(
        string[]? Configs,
        string[]? RoutingLists,
        Dictionary<string, string[]>? RoutingRules);

    // Export a selective bundle: caller picks configs and routing lists by name.
    private async Task<IpcAck> ExportBundleAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "export-bundle requires a selection json");
        }

        SelectionRequest? selection;
        try
        {
            selection = JsonSerializer.Deserialize<SelectionRequest>(
                args[0],
                new JsonSerializerOptions { PropertyNameCaseInsensitive = true });
        }
        catch (JsonException)
        {
            selection = null;
        }

        if (selection is null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_ExportSelectionParseFailed"));
        }

        var configNames = new HashSet<string>(selection.Configs ?? [], StringComparer.Ordinal);
        var routingNames = new HashSet<string>(selection.RoutingLists ?? [], StringComparer.Ordinal);

        if (configNames.Count == 0 && routingNames.Count == 0)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NothingSelectedForExport"));
        }

        var configBlocks = new List<PortableBundle.ConfigBlock>();
        foreach (var name in configNames)
        {
            // Skip if the config vanished between selection and export.
            if (!await configRepo.ExistsAsync(name, ct))
            {
                continue;
            }

            var configText = await configRepo.ReadTextAsync(name, ct);

            PortableBundle.TransportBlock? transport = null;
            var tr = await store.GetConfigTransportAsync(name, ct);
            if (tr is not null)
            {
                transport = new PortableBundle.TransportBlock(tr.UseWebSocket, tr.WebSocketHost, tr.WebSocketPort, tr.Mtu, Ipv6Plan.Enabled(tr, configText), tr.MtuMode, tr.UseRouter, tr.AllowInbound, tr.InboundNetwork, tr.UseRouting, tr.AllowSignal, tr.HoldTraffic, tr.ServicesPort, tr.Ipv6Mode);
            }

            PortableBundle.GeoBlock? geoBlock = null;
            var ownGeo = await store.GetTunnelGeoAsync(name, ct);
            if (ownGeo is not null && (ownGeo.GeoSplit || ownGeo.Rules.Count > 0))
            {
                geoBlock = new PortableBundle.GeoBlock(ownGeo.GeoSplit, ownGeo.Rules.Select(GeoConfigurator.Format).ToList());
            }

            var dns = await store.GetConfigDnsAsync(name, ct);
            var exclusions = await store.GetConfigExclusionsAsync(name, ct);
            configBlocks.Add(await new PortableBundle.ConfigBlock(name, configText, transport, geoBlock, dns?.Servers, exclusions?.Exclusions).WithVpnDns(dns).WithTransportProxyAsync(store, name, ct).ConfigureAwait(false));
        }

        var routingBlocks = new List<PortableBundle.RoutingBlock>();
        if (routingNames.Count > 0)
        {
            var (picked, _) = BundleLists.Pick(await store.ListRoutingListsAsync(ct), routingNames);
            foreach (var (key, list) in picked)
            {
                // Role-tagged: a routing list's rules carry a bucket (proxy/direct/block/exclude). Formatting them
                // bare would re-import every rule as Proxy and drop the bucket. Also matches the tokens the export
                // tree shows (get-routing-list), so the keep-filter below compares like for like.
                var rules = list.Rules.Select(GeoConfigurator.FormatWithRole).ToList();

                // Drop rules the user unchecked in the export tree (machine-specific app rules, etc).
                // No entry for this list = keep everything.
                if (selection.RoutingRules is not null
                    && selection.RoutingRules.TryGetValue(key, out var kept))
                {
                    var keepSet = new HashSet<string>(kept, StringComparer.Ordinal);
                    rules = rules.Where(keepSet.Contains).ToList();
                }

                PortableBundle.RoutingSettingsBlock? settingsBlock = null;
                var settings = await store.GetRoutingSettingsAsync(list.Id, ct);
                if (settings is not null)
                {
                    settingsBlock = new PortableBundle.RoutingSettingsBlock(settings.Exclusions, settings.AllUdp, settings.Mode, settings.UseGlobalProxy);
                }

                routingBlocks.Add(new PortableBundle.RoutingBlock(list.Name, rules, settingsBlock, list.Uid));
            }
        }

        var bundle = new PortableBundle.Bundle(
            PortableBundle.FormatTag,
            PortableBundle.CurrentVersion,
            configBlocks,
            routingBlocks);

        logger.LogInformation(
            "exported bundle: {Configs} configs, {Routing} routing lists",
            configBlocks.Count,
            routingBlocks.Count);
        return new IpcAck(true, PortableBundle.Serialize(bundle));
    }

    // Import a selective bundle: recreates configs and routing lists under fresh names. All-or-nothing; no rollback of rows already written.
    private async Task<IpcAck> ImportBundleAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "import-bundle requires the bundle json");
        }

        // How to treat a name already present: new (add a numbered copy), replace, skip, or merge.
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

        // Configs collide by name, routing lists by their lasting id. Snapshots taken before import
        // drive collision detection.
        var existingConfigs = new HashSet<string>(await configRepo.ListAsync(ct), StringComparer.Ordinal);
        var existingLists = await store.ListRoutingListsAsync(ct);

        // A growing name space so the add-as-new path never reuses a name taken earlier in THIS import.
        var configNames = new HashSet<string>(existingConfigs, StringComparer.Ordinal);

        var configNameMap = new Dictionary<string, string>(StringComparer.Ordinal);
        var renames = new List<string>();
        var importedConfigs = 0;
        var importedLists = 0;

        foreach (var block in bundle.Configs)
        {
            var incoming = SanitizeFileName(block.Name);

            // Same-name config already here and a non-default policy: act in place, keeping its bindings.
            if (existingConfigs.Contains(incoming) && policy != "new")
            {
                if (policy == "skip")
                {
                    configNameMap[block.Name] = incoming;
                    continue;
                }

                // Replace and merge both take the file's text/transport; they differ only in the geo rules.
                await configRepo.EditFromTextAsync(incoming, block.ConfigText, ct);
                if (block.Transport is { } trE)
                {
                    await store.SetConfigTransportAsync(new ConfigTransport(incoming, trE.UseWebSocket, trE.Mtu, trE.UseIpv6, trE.MtuMode, trE.UseRouter, trE.AllowInbound, trE.InboundNetwork, trE.UseRouting, trE.Host, trE.Port, trE.AllowSignal, trE.HoldTraffic) { ServicesPort = trE.ServicesPort, Ipv6Mode = trE.Ipv6Mode }, ct);
                }

                await ApplyConfigDataAsync(incoming, block, ct);

                if (block.Geo is { } gE)
                {
                    var rules = gE.Rules;
                    if (policy == "merge")
                    {
                        var own = await store.GetTunnelGeoAsync(incoming, ct);
                        var keep = own?.Rules.Select(GeoConfigurator.Format) ?? Enumerable.Empty<string>();
                        rules = keep.Concat(gE.Rules).Distinct(StringComparer.Ordinal).ToList();
                    }

                    await geo.ApplyAsync(incoming, gE.Split, rules, ct);
                }

                configNameMap[block.Name] = incoming;
                importedConfigs++;
                continue;
            }

            var finalName = FreeName(incoming, configNames);
            configNames.Add(finalName);
            if (!string.Equals(finalName, block.Name, StringComparison.Ordinal))
            {
                renames.Add($"«{block.Name}» → «{finalName}»");
            }

            // Malformed config text throws here and aborts the import.
            await configRepo.AddFromTextAsync(finalName, block.ConfigText, ct);

            if (block.Transport is { } tr)
            {
                await store.SetConfigTransportAsync(new ConfigTransport(finalName, tr.UseWebSocket, tr.Mtu, tr.UseIpv6, tr.MtuMode, tr.UseRouter, tr.AllowInbound, tr.InboundNetwork, tr.UseRouting, tr.Host, tr.Port, tr.AllowSignal, tr.HoldTraffic) { ServicesPort = tr.ServicesPort, Ipv6Mode = tr.Ipv6Mode }, ct);
            }

            await ApplyConfigDataAsync(finalName, block, ct);

            if (block.Geo is { } g)
            {
                // Re-materialize rule tokens against local geo data.
                await geo.ApplyAsync(finalName, g.Split, g.Rules, ct);
            }

            configNameMap[block.Name] = finalName;
            importedConfigs++;
        }

        foreach (var block in bundle.RoutingLists)
        {
            // The list held under the block's id: act on that row (id kept, so the selection keeps pointing at it).
            // A copy beside it would carry a second id for the same list, so "new" replaces it as well.
            if (BundleLists.Held(block, existingLists) is { } existingList)
            {
                if (policy == "skip")
                {
                    continue;
                }

                // Role-tagged, so a merge keeps the existing rules in their own buckets. A pre-role bundle carries
                // bare tokens; those import as Proxy, as they did before roles existed.
                var merge = policy == "merge";
                var rules = merge
                    ? existingList.Rules.Select(GeoConfigurator.FormatWithRole).Concat(block.Rules).Distinct(StringComparer.Ordinal).ToList()
                    : block.Rules.ToList();
                await geo.ApplyToRoutingListAsync(existingList.Id, merge ? existingList.Name : BundleLists.NameOf(block), rules, ct);
                if (block.Settings is { } sE)
                {
                    await store.SetRoutingSettingsAsync(new RoutingSettings(existingList.Id, sE.Exclusions, sE.AllUdp, sE.Mode, sE.UseGlobalProxy), ct);
                }

                importedLists++;
                continue;
            }

            // A list no row holds lands under its own name and id; a bundle of an earlier build gives no id.
            var newId = await geo.ApplyToRoutingListAsync(0, BundleLists.NameOf(block), block.Rules, block.Id ?? string.Empty, ct);
            if (block.Settings is { } s)
            {
                await store.SetRoutingSettingsAsync(new RoutingSettings(newId, s.Exclusions, s.AllUdp, s.Mode, s.UseGlobalProxy), ct);
            }

            importedLists++;
        }

        if (bundle.Profiles is { Count: > 0 } legacy)
        {
            logger.LogInformation("the bundle carries {Count} profile(s) from an older build; their pairings are dropped, the configs and routing lists above came through", legacy.Count);
        }

        logger.LogInformation(
            "imported bundle: {Configs} configs, {Routing} routing lists",
            importedConfigs,
            importedLists);

        var shown = renames.Distinct(StringComparer.Ordinal).ToList();
        if (shown.Count == 0)
        {
            return new IpcAck(true, IpcMessage.Key(
                "Agent_BundleImported",
                importedConfigs,
                importedLists));
        }

        if (shown.Count <= 5)
        {
            return new IpcAck(true, IpcMessage.Key(
                "Agent_BundleImportedRenamed",
                importedConfigs,
                importedLists,
                string.Join(", ", shown)));
        }

        return new IpcAck(true, IpcMessage.Key(
            "Agent_BundleImportedRenamedMany",
            importedConfigs,
            importedLists));
    }

    // DNS and bypass entries a bundle carries for a config.
    private async Task ApplyConfigDataAsync(string name, PortableBundle.ConfigBlock block, CancellationToken ct)
    {
        await block.ApplyDnsAsync(store, name, ct);
        await block.ApplyTransportProxyAsync(store, name, ct).ConfigureAwait(false);

        if (block.Exclusions is { } exclusions)
        {
            if (exclusions.Trim().Length == 0)
            {
                await store.RemoveConfigExclusionsAsync(name, ct);
            }
            else
            {
                await store.SetConfigExclusionsAsync(new ConfigExclusions(name, exclusions), ct);
            }
        }
    }

    // Returns the desired name if free, otherwise appends " (2)", " (3)", … until one is not taken.
    private static string FreeName(string desired, HashSet<string> taken)
    {
        var baseName = desired.Trim();
        if (baseName.Length == 0)
        {
            baseName = "Профиль";
        }

        if (!taken.Contains(baseName))
        {
            return baseName;
        }

        for (var i = 2; i < 10000; i++)
        {
            var candidate = $"{baseName} ({i})";
            if (!taken.Contains(candidate))
            {
                return candidate;
            }
        }

        return $"{baseName} ({Guid.NewGuid():N})";
    }

    // Config names must be valid file names; replace invalid chars.
    private static string SanitizeFileName(string name)
    {
        var invalid = Path.GetInvalidFileNameChars();
        var chars = name.Select(c => Array.IndexOf(invalid, c) >= 0 ? '_' : c).ToArray();
        var clean = new string(chars).Trim();
        return clean.Length == 0 ? "config" : clean;
    }

    // Selects an imported config as the connection target, as picking it in the list does.
    private async Task SelectImportedAsync(string name, CancellationToken ct)
    {
        var previous = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct).ConfigureAwait(false);
        await store.SetSettingAsync(AgentControl.SelectedTargetKey, name, ct).ConfigureAwait(false);
        Journal(SwitchLog.Config(previous, name));
        if (!control.Running || activeScope.IsOwnedBy(CurrentScope.UserRoot, CurrentScope.Sid))
        {
            control.SetTarget(name);
        }

        logger.LogInformation("selected imported configuration '{Config}'; a running tunnel keeps its own until the next connect", name);
    }

    private async Task<IpcAck> SetGeoAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "set-geo requires a config name and on/off");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        var on = args[1].Equals("on", StringComparison.OrdinalIgnoreCase);
        var (rules, routes, domains, skipped) = await geo.ApplyAsync(args[0], on, args.Skip(2).ToList(), ct);
        AnnounceRules();
        logger.LogInformation("{Name}: {Rules} rule(s) saved, giving {Routes} address range(s) and {Domains} domain(s); only the named traffic goes through the tunnel: {On} - takes effect on reconnect", args[0], rules, routes, domains, on);
        var summary = $"saved: {rules} rules, {routes} routes, {domains} domains";
        return new IpcAck(true, skipped > 0 ? $"{summary}, {skipped} tokens ignored (applies on reconnect)" : $"{summary} (applies on reconnect)");
    }

    private async Task<IpcAck> SetWebSocketAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "set-websocket requires a config name and on/off");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        var on = args[1].Equals("on", StringComparison.OrdinalIgnoreCase);

        // Optional 3rd arg: tunnel MTU; empty leaves the config in charge.
        var mtu = 0;
        if (args.Count > 2 && args[2].Trim().Length > 0)
        {
            if (!int.TryParse(args[2].Trim(), System.Globalization.CultureInfo.InvariantCulture, out mtu) || mtu is < MtuModes.MinMtu or > MtuModes.MaxMtu)
            {
                return new IpcAck(false, $"invalid MTU ({MtuModes.MinMtu}-{MtuModes.MaxMtu})");
            }
        }

        var previous = await store.GetConfigTransportAsync(args[0], ct);

        // Optional 4th arg: route IPv6 for this config; absent keeps the stored value.
        var ipv6Mode = args.Count > 3 ? Ipv6Modes.Read(args[3]) : Ipv6Modes.Of(previous);
        if (ipv6Mode is null)
        {
            return new IpcAck(false, "invalid IPv6 mode (auto/on/off)");
        }
        var profileText = await store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        var ipv6Available = Ipv6Plan.Available(profileText);
        var useIpv6 = ipv6Mode == Ipv6Mode.On || ipv6Mode == Ipv6Mode.Auto && ipv6Available;

        // Optional 5th arg: how the MTU is picked; a size sent without it stands for a choice of its own.
        var mtuMode = args.Count > 4
            ? MtuModes.Parse(args[4], previous?.MtuMode ?? MtuMode.Auto)
            : mtu > 0 ? MtuMode.Custom : previous?.MtuMode ?? MtuMode.Auto;

        // Optional 6th arg: decide every connection for this config instead of leaving it to the route table.
        var useRouter = args.Count > 5
            ? args[5].Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes"
            : previous?.UseRouter ?? true;

        // Optional 7th and 8th args: answer what arrives from the tunnel, and whether its whole network may reach
        // this machine; absent keeps what is stored.
        var allowInbound = args.Count > 6
            ? args[6].Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes"
            : previous?.AllowInbound ?? false;
        var inboundNetwork = args.Count > 7
            ? args[7].Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes"
            : previous?.InboundNetwork ?? false;

        // Optional 9th arg: take the routing list; absent keeps the stored value.
        var useRouting = args.Count > 8
            ? args[8].Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes"
            : previous?.UseRouting ?? true;
        if (await ServerListsOnly.RoutingOffRefusalAsync(store, args[0], useRouting || !(previous?.UseRouting ?? true), ct).ConfigureAwait(false) is { } kept)
        {
            return kept;
        }

        // Optional 10th and 11th args: the port and the host of the websocket front of the settings; absent keeps
        // what is stored.
        var port = args.Count > 9 ? ConfigTransport.PortSent(args[9]) : previous?.WebSocketPort ?? 0;
        if (port < 0)
        {
            return new IpcAck(false, "invalid websocket port (1-65535)");
        }

        var host = args.Count > 10 ? args[10].Trim() : previous?.WebSocketHost ?? string.Empty;
        if (!WsEndpoint.Dials(host))
        {
            return new IpcAck(false, "invalid websocket host");
        }

        var baseTransport = previous ?? new ConfigTransport(args[0], false);
        var requested = baseTransport.WithTransportSettings(
            on, mtu, useIpv6, ipv6Mode.Value, mtuMode, useRouter, allowInbound, inboundNetwork, useRouting, host, port);
        var updated = await ProfileTransportEdits.MergeAsync(
            store, previous, requested, args.Count, profileText, ct).ConfigureAwait(false);
        if (updated is null)
        {
            return ProfileTransportEdits.Refused();
        }
        var proxies = TransportProxyCatalog.For(store);
        await proxies.EnsureSelectionAsync(args[0], ct).ConfigureAwait(false);
        var proxyChanges = await TransportProxyChanges.CaptureAsync(store, IsRunningMember(args[0]) ? [args[0]] : [], ct).ConfigureAwait(false);
        await store.SetConfigTransportAsync(updated, ct);
        await proxies.LegacySettingsAsync(args[0], previous, updated, args.Count > 11 && args[11] == "legacy", ct).ConfigureAwait(false);

        // Transport applies on a fresh tunnel; flag a reconnect when the running target is affected and something
        // actually changed - IPv6 also swaps the adapter address, so a real edit here always needs a fresh tunnel.
        if (IsRunningMember(args[0]) && (ConfigTransportChanges.RequiresRestart(previous, updated, ipv6Available: ipv6Available)
            || (await proxyChanges.ChangedAsync(ct).ConfigureAwait(false)).Count > 0))
        {
            MarkRestartRequired(args[0]);
        }

        logger.LogInformation("{Name}: carried inside a websocket: {On}, packet size {Mtu} ({Mode}), IPv6 allowed: {V6}, routing list: {Routing} - takes effect on reconnect",
            args[0], on, mtu, MtuModes.Text(mtuMode), useIpv6, useRouting);
        if ((previous?.UseWebSocket ?? false) == on)
        {
            return new IpcAck(true, string.Empty);
        }

        return new IpcAck(true, on
            ? IpcMessage.Key("Agent_WebSocketEnabled")
            : IpcMessage.Key("Agent_WebSocketDisabled"));
    }

    private async Task<IpcAck> SetSignalAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "set-signal requires a config name and on/off");
        }

        if (!await configRepo.ExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        var on = args[1].Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes";
        var previous = await store.GetConfigTransportAsync(args[0], ct).ConfigureAwait(false) ?? new ConfigTransport(args[0], false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        await store.SetConfigTransportAsync(previous with { AllowSignal = on }, ct).ConfigureAwait(false);
        if (previous.AllowSignal != on && IsRunningMember(args[0]))
        {
            MarkRestartRequired(args[0]);
        }

        logger.LogInformation("{Name}: the signal of the server to disconnect is taken: {On} - takes effect on reconnect", args[0], on);
        return new IpcAck(true, string.Empty);
    }

    private async Task<IpcAck> SetHoldTrafficAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "set-hold-traffic requires a config name and on/off");
        }

        if (!await configRepo.ExistsAsync(args[0], ct).ConfigureAwait(false))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        var on = args[1].Trim().ToLowerInvariant() is "on" or "1" or "true" or "yes";
        var previous = await store.GetConfigTransportAsync(args[0], ct).ConfigureAwait(false) ?? new ConfigTransport(args[0], false, 0) { Ipv6Mode = Ipv6Mode.Auto };
        var profileText = await store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false);
        var change = await ProfileTransportEdits.HoldAsync(
            store, previous, on, profileText, ct).ConfigureAwait(false);
        if (change is null)
        {
            return ProfileTransportEdits.Refused();
        }

        await store.SetConfigTransportAsync(change, ct).ConfigureAwait(false);
        logger.LogInformation("{Name}: a tunnel that has stood is taken down by the user alone: {On}", args[0], on);
        return new IpcAck(true, string.Empty);
    }

    private async Task<IpcAck> SetConfigVpnDnsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2 || string.IsNullOrWhiteSpace(args[0]) || VpnDns.Read(args[1]) is not { } mode)
        {
            return new IpcAck(false, "set-config-vpn-dns requires a config name and default, network, server or own");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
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

        var previous = await store.GetConfigDnsAsync(args[0], ct);
        await VpnDns.SaveAsync(store, args[0], null, mode, servers, ct);
        var moved = mode != (previous?.VpnMode ?? VpnDnsMode.Default)
            || (servers is not null && !string.Equals(servers, previous?.VpnServers ?? string.Empty, StringComparison.Ordinal));
        if (moved && IsRunningMember(args[0]))
        {
            MarkRestartRequired(args[0]);
        }

        logger.LogInformation("{Name}: names through the tunnel will be asked of '{Choice}' - takes effect on reconnect", args[0], VpnDns.Describe(mode, servers));
        return new IpcAck(true, IpcMessage.Key("Agent_VpnDnsSaved", VpnDns.Describe(mode, servers)));
    }

    private async Task<IpcAck> SetConfigDnsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "set-config-dns requires a config name");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        // Optional 2nd arg: preferred DNS servers; empty clears the override.
        var servers = args.Count > 1 ? args[1].Trim() : string.Empty;
        await VpnDns.SaveAsync(store, args[0], servers, null, null, ct);

        // DNS applies on a fresh tunnel; flag a reconnect when the running target is affected.
        if (IsRunningMember(args[0]))
        {
            MarkRestartRequired(args[0]);
        }

        logger.LogInformation("{Name}: names outside the tunnel will be resolved by '{Servers}' (empty means your provider's own servers) - takes effect on reconnect", args[0], servers);
        return new IpcAck(true, servers.Length == 0
            ? IpcMessage.Key("Agent_DnsReset")
            : IpcMessage.Key("Agent_DnsSaved", servers));
    }

    private async Task<IpcAck> SetConfigExclusionsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "set-config-exclusions requires a config name");
        }

        if (!await configRepo.ExistsAsync(args[0], ct))
        {
            return new IpcAck(false, $"unknown config: {args[0]}");
        }

        // Arg 2: bypass list (line/comma-separated); local subnets are included explicitly.
        var exclusions = args.Count > 1 ? args[1].Trim() : string.Empty;
        await store.SetConfigExclusionsAsync(new ConfigExclusions(args[0], exclusions), ct);

        // Exclusions apply on a fresh tunnel; flag a reconnect when the running target is affected.
        if (IsRunningMember(args[0]))
        {
            MarkRestartRequired(args[0]);
        }

        logger.LogInformation("{Name}: the list of addresses and names kept out of the tunnel was saved ({Len} characters) - takes effect on reconnect", args[0], exclusions.Length);
        return new IpcAck(true, IpcMessage.Key("Agent_ExclusionsSaved"));
    }

    // Default LAN bypass CIDRs (RFC1918 + connected subnets), newline-separated.
    private IpcAck ListLocalSubnets()
    {
        return new IpcAck(true, string.Join('\n', routes.DefaultExclusionEntries()));
    }

    // Private networks and hosts the stored configurations reach, each behind the name of the one reaching it and
    // a tab; newline-separated.
    private async Task<IpcAck> ListTunnelSubnetsAsync(CancellationToken ct)
    {
        var lines = new List<string>();
        foreach (var name in await store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            if (await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) is not { Length: > 0 } text)
            {
                continue;
            }

            foreach (var network in PrivateNetworks.Reachable(text))
            {
                lines.Add($"{name}\t{network}");
            }
        }

        return new IpcAck(true, string.Join('\n', lines));
    }

    /// <summary>
    /// The configurations whose tunnels are up right now.
    /// </summary>
    protected virtual IReadOnlyCollection<string> RunningMembers()
    {
        return control.Running && BoundTarget is { Length: > 0 } target ? [target] : [];
    }

    private async Task<IReadOnlyDictionary<string, RunningTransportProxy>> RunningTransportProxiesAsync(CancellationToken ct)
    {
        var actual = new Dictionary<string, RunningTransportProxy>(StringComparer.Ordinal);
        foreach (var name in RunningMembers())
        {
            if (await RunningTransportState.ReadAsync(store, name, serviceManager, logger, ct).ConfigureAwait(false) is { } transport)
            {
                actual[name] = transport;
            }
        }

        return actual;
    }

    /// <summary>
    /// Who says what share of a routing list each tunnel carries.
    /// </summary>
    protected virtual TunnelDutyRoster Roster => roster;

    /// <summary>
    /// Asks the tunnel of one configuration for a reconnect.
    /// </summary>
    protected virtual void MarkRestartRequired(string config)
    {
        control.SetRestartRequired();
    }

    // Asks every tunnel that is up for a reconnect.
    private void MarkRestartRequired()
    {
        foreach (var name in RunningMembers())
        {
            MarkRestartRequired(name);
        }
    }

    /// <summary>
    /// Asks for a reconnect every tunnel that is up but the one of the configuration named.
    /// </summary>
    public void RerouteOthers(string config)
    {
        foreach (var name in RunningMembers())
        {
            if (!string.Equals(name, config, StringComparison.Ordinal))
            {
                MarkRestartRequired(name);
            }
        }
    }

    /// <summary>
    /// Fetches the files of the geo sources a server handed out.
    /// </summary>
    public void FetchOffered(IReadOnlyList<GeoSource> sources) => EnqueueGeoRefresh(sources, forceResolve: false);

    /// <summary>
    /// Takes up what a subscription refresh changed: a rewritten text rebuilds the session, a config that is gone drops it.
    /// </summary>
    protected virtual void TakeRefreshed(SubscriptionOutcome outcome)
    {
        if (control.Running && (outcome.Reconnect.Any(IsRunningMember) || outcome.Dropped.Any(IsRunningMember)))
        {
            control.Invalidate();
        }
    }

    protected virtual bool IsConnectedMember(string config) => control.Connected && IsRunningMember(config);

    protected bool IsRunningMember(string config)
    {
        return RunningMembers().Contains(config, StringComparer.Ordinal);
    }

    private async Task<IpcAck> ListGeoAsync(CancellationToken ct)
    {
        var tokens = await geo.CategoriesAsync(ct);
        return new IpcAck(true, string.Join('\n', tokens));
    }

    // Every entry a geo rule expands to, as a JSON array.
    private async Task<IpcAck> GetGeoEntriesAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "get-geo-entries requires a rule token");
        }

        var entries = await geo.EntriesAsync(args[0], ct);
        // A limit of 0 asks for the whole category; without one the answer stays a short page.
        var cap = args.Count > 1 && int.TryParse(args[1], System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var parsed)
            ? (parsed <= 0 ? entries.Count : parsed)
            : 300;
        var json = System.Text.Json.JsonSerializer.Serialize(new { total = entries.Count, entries = entries.Take(cap).ToArray() });
        return new IpcAck(true, json);
    }

    private async Task<IpcAck> GetRuntimeConfigAsync(CancellationToken ct)
    {
        var (config, applied) = await InspectTargetAsync(ct);
        if (string.IsNullOrEmpty(config))
        {
            return new IpcAck(false, IpcMessage.Key("Agent_NoConfigSelected"));
        }

        return new IpcAck(true, await inspector.RenderAsync(store, config, applied, ct));
    }

    // The channel ladder, run for the config this window reports on.
    private async Task<IpcAck> CheckChannelAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var (config, _) = await InspectTargetAsync(ct);
        return await checks.ChannelAsync(store, config, args.Count > 0 ? args[0] : string.Empty, ct);
    }

    // Why one destination goes where it goes, under the rules in force for this window's config.
    private async Task<IpcAck> CheckTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return new IpcAck(false, "check-target requires a domain, an address, an app token or a geo rule");
        }

        var (config, _) = await InspectTargetAsync(ct);
        return await checks.TargetAsync(store, config, await AppFinds.TargetAsync(store, args[0], ct).ConfigureAwait(false), ct);
    }

    private async Task<IpcAck> ProbeTargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return new IpcAck(false, "probe-target requires a domain or an address");
        }

        var (config, _) = await InspectTargetAsync(ct);
        var path = args.Count > 1 && args[1].Length > 0 ? args[1] : ProbePaths.Auto;
        var upload = args.Count > 2 ? args[2] : string.Empty;
        return await checks.ProbeAsync(store, config, args[0], path, upload, ct);
    }

    // What the tunnel decides for right now. A tunnel this user does not own carries nothing to report.
    private async Task<IpcAck> GetSessionsAsync(CancellationToken ct)
    {
        var (config, applied) = await InspectTargetAsync(ct);
        return new IpcAck(true, applied && config.Length > 0
            ? inspector.HeldSessions(config).ToPayload()
            : SessionReport.Empty.ToPayload());
    }

    // Every destination the agent can put a name to: what was measured before, what it resolved for this config,
    // which outlives a disconnect, and what the tunnel carries right now. Only a rule-backed name is ever
    // resolved, so under a routing list of addresses the journal is the only source that carries names at all.
    private async Task<IpcAck> KnownHostsAsync(CancellationToken ct)
    {
        var (config, _) = await InspectTargetAsync(ct);
        var hosts = new List<string>(await logStore.ListProbeTargetsAsync(KnownHostList.HistoryRows, ct));
        if (config.Length > 0)
        {
            foreach (var resolution in await store.ListDomainResolutionsAsync(config, ct))
            {
                hosts.Add(resolution.Domain);
            }

            foreach (var held in inspector.HeldSessions(config).Sessions)
            {
                hosts.Add(held.Name.Length > 0 ? held.Name : held.Host);
            }
        }

        return new IpcAck(true, KnownHostList.Payload(hosts));
    }

    // What the server of this window's configuration offers; it is asked again behind the answer.
    private async Task<IpcAck> ServerOfferAsync(CancellationToken ct)
    {
        var (config, _) = await InspectTargetAsync(ct);
        var scope = CurrentScope;
        var text = await scope.Store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
        scope.Offers.Warm([(config, text)], OfferChangedAsync);

        return new IpcAck(true, OfferReply.Render(config, await scope.Offers.OfferAsync(config, text, ct).ConfigureAwait(false)));
    }

    private async Task<IpcAck> ResetHelloCacheAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var scope = CurrentScope;
        if (args.Count != 1 || await scope.Store.GetConfigTextAsync(args[0], ct).ConfigureAwait(false) is not { } text)
        {
            return new IpcAck(false, "unknown-config");
        }

        var connected = await scope.Offers.OfferAsync(args[0], text, ct).ConfigureAwait(false);
        await ServerOfferStore.ResetAsync(scope.Store, args[0], ct).ConfigureAwait(false);
        scope.Offers.WarmFresh(args[0], text, OfferChangedAsync, CancellationToken.None, connected);
        return new IpcAck(true, string.Empty);
    }

    public ServerOffers ConnectedOffers => ScopeFor(activeScope.OwnerRoot, activeScope.OwnerSid).Offers;

    public async Task PrepareConnectedOfferAsync(
        string config,
        string? text,
        CancellationToken ct)
    {
        var scope = ScopeFor(activeScope.OwnerRoot, activeScope.OwnerSid);
        await scope.Offers.BeforeConnectAsync(config, text, name => ScopedOfferChangedAsync(scope, name), ct).ConfigureAwait(false);
    }

    public void RefreshConnectedOffer(string config, CancellationToken ct)
    {
        var root = activeScope.OwnerRoot;
        var sid = activeScope.OwnerSid;
        _ = Task.Run(() => RefreshConnectedOfferAsync(root, sid, config, ct));
    }

    private async Task RefreshConnectedOfferAsync(
        string root,
        string? sid,
        string config,
        CancellationToken ct)
    {
        var prior = _connectionScope.Value;
        try
        {
            var scope = ScopeFor(root, sid);
            _connectionScope.Value = scope;
            var text = await scope.Store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
            scope.Offers.WarmFresh(config, text, name => ScopedOfferChangedAsync(scope, name), ct);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Config}: server refresh could not start", config);
        }
        finally
        {
            _connectionScope.Value = prior;
        }
    }

    private async Task ScopedOfferChangedAsync(BrokerScope scope, string config)
    {
        var prior = _connectionScope.Value;
        try
        {
            _connectionScope.Value = scope;
            await OfferChangedAsync(config).ConfigureAwait(false);
        }
        finally
        {
            _connectionScope.Value = prior;
        }
    }

    // Asks the servers of this user's configurations what they offer, in the background.
    private async Task WarmOffersAsync(CancellationToken ct)
    {
        var scope = CurrentScope;
        scope.Offers.Warm(await OfferTargetsAsync(scope, ct).ConfigureAwait(false), OfferChangedAsync);
    }

    // Every configuration of the scope with its text, for their servers to be asked what they offer.
    private static async Task<IReadOnlyList<(string Config, string? Text)>> OfferTargetsAsync(BrokerScope scope, CancellationToken ct)
    {
        var targets = new List<(string Config, string? Text)>();
        foreach (var name in await scope.Store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            targets.Add((name, await scope.Store.GetConfigTextAsync(name, ct).ConfigureAwait(false)));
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

        var scope = CurrentScope;
        try
        {
            var proxies = await scope.Offers.RefreshProxiesAsync(args[0], await OfferTargetsAsync(scope, ct).ConfigureAwait(false),
                OfferChangedAsync, ct).ConfigureAwait(false);
            return new IpcAck(proxies.Failures.Count == 0, JsonSerializer.Serialize(
                proxies.Failures.Count == 0 ? (object)proxies.Items : proxies, IpcJson.Options));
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
            await WarmOffersAsync(ct).ConfigureAwait(false);
        }

        return ack;
    }

    // Asks the servers of the configurations a subscription or a bundle brought.
    private async Task<IpcAck> AskNewServersAsync(IpcAck ack, CancellationToken ct)
    {
        await WarmUnaskedAsync(CurrentScope, ct).ConfigureAwait(false);

        return ack;
    }

    // Asks in the background the servers of the configurations of a library that were never asked under their text.
    private async Task WarmUnaskedAsync(BrokerScope scope, CancellationToken ct)
    {
        await scope.Offers.WarmUnaskedAsync(await OfferTargetsAsync(scope, ct).ConfigureAwait(false), OfferChangedAsync, ct).ConfigureAwait(false);
    }

    // A server that offers the tunnel something else now shows it in the next snapshot; a config whose server allows
    // none but its own routing lists takes one of them, and a tunnel up on it takes the next connect.
    private Task OfferChangedAsync(string config)
    {
        _ = CheckConfigurationUpdatesAsync(config);
        return OfferSettingsChangedAsync(config);
    }

    private async Task OfferSettingsChangedAsync(string config)
    {
        var scope = CurrentScope;
        FindAppsLater(scope);
        if (IsRunningMember(config)
            && (await scope.Store.GetConfigTransportAsync(config, CancellationToken.None).ConfigureAwait(false))?.AllowInbound == true
            && activeScope.IsOwnedBy(scope.UserRoot, scope.Sid) && IsRunningMember(config))
        {
            MarkRestartRequired();
        }

        if (await KeepServerListsAsync(scope.Store, config, CancellationToken.None).ConfigureAwait(false)
            && activeScope.IsOwnedBy(scope.UserRoot, scope.Sid) && IsRunningMember(config))
        {
            MarkRestartRequired();
        }

        await BroadcastIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
    }

    /// <summary>
    /// Puts on the routing list a config whose server allows none but its own lists, and puts one of them in use in
    /// place of the list in use, unless a tunnel ahead of it sets a limit of its own. Returns whether either changed.
    /// </summary>
    public async Task<bool> KeepServerListsAsync(IStateStore scoped, string config, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(scoped);

        var routed = await ServerListsOnly.RoutingOnAsync(scoped, config, ct).ConfigureAwait(false);
        if (routed)
        {
            logger.LogInformation("{Config}: its server allows none but its own routing lists; the configuration takes the routing list", config);
        }

        var limit = await ServerListsOnly.OfAsync(scoped, config, ct).ConfigureAwait(false);
        var inUse = await ConfigRouting.SelectedListAsync(scoped, config, ct).ConfigureAwait(false);
        if (ServerListsOnly.Switch(limit, inUse) is not { } pick)
        {
            return routed;
        }

        var from = inUse is { } held ? (await scoped.GetRoutingListStampAsync(held, ct).ConfigureAwait(false))?.Name : null;
        var to = (await scoped.GetRoutingListStampAsync(pick, ct).ConfigureAwait(false))?.Name;
        Journal(SwitchLog.RoutingList(from, to));
        await ConfigRouting.SelectListAsync(scoped, config, pick, ct).ConfigureAwait(false);
        logger.LogInformation("{Config}: its server allows none but its own routing lists; routing list {List} is put in use", limit!.Config, pick);

        return true;
    }

    /// <summary>
    /// Searches the programs of the machine for the names of the routing lists of the user that owns the tunnel, in
    /// the background.
    /// </summary>
    public void FindAppsLater() => FindAppsLater(ScopeFor(activeScope.OwnerRoot, activeScope.OwnerSid));

    // Has the programs searched again behind a command that changed a routing list of the asking user.
    private IpcAck Searched(IpcAck ack)
    {
        if (ack.Ok)
        {
            FindAppsLater(CurrentScope);
        }

        return ack;
    }

    // Searches the programs of the machine for the names of the routing lists of a user, in the background.
    private void FindAppsLater(BrokerScope scope) => _ = Task.Run(() => FindAppsAsync(scope));

    // Keeps what each app:<name> of the routing lists of a user stands for; a find that changes what the list in use
    // names is put in force on the running tunnels.
    private async Task FindAppsAsync(BrokerScope scope)
    {
        await _finding.WaitAsync().ConfigureAwait(false);
        try
        {
            var search = await AppFinds.SearchListsAsync(scope.Store, () => InstalledPrograms.List(scope.Sid), note => logger.LogInformation("{Note}", note))
                .ConfigureAwait(false);
            if (search is not { Changed.Count: > 0 })
            {
                return;
            }

            logger.LogInformation("programs found again for {Names}", string.Join(", ", search.Changed.Select(name => "app:" + name)));
            if (activeScope.IsOwnedBy(scope.UserRoot, scope.Sid))
            {
                foreach (var member in RunningMembers())
                {
                    if (await scope.Store.GetActiveRoutingListIdAsync(member).ConfigureAwait(false) is { } listId
                        && await ConfigRouting.SelectedListAsync(scope.Store, member).ConfigureAwait(false) == listId
                        && await scope.Store.GetRoutingListStampAsync(listId).ConfigureAwait(false) is { } stamp
                        && AppFinds.NamesOf(stamp.Rules).Intersect(search.Changed, StringComparer.OrdinalIgnoreCase).Any())
                    {
                        await RoutingProjection.ProjectAsync(scope.Store, scope.Geo, Roster, member, logger, CancellationToken.None).ConfigureAwait(false);
                    }
                }

                AnnounceRules();
            }

            await BroadcastIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "the programs of this machine were not searched for the names of the routing lists; the programs found before stay in force");
        }
        finally
        {
            _finding.Release();
        }
    }

    /// <summary>
    /// The configs whose servers may limit the routing lists while a config comes up, the one ahead first.
    /// </summary>
    protected virtual IReadOnlyList<string> ServerListsOrder(string config) =>
        [.. RunningMembers().Where(name => !string.Equals(name, config, StringComparison.Ordinal)), config];

    // The limit the server of the first tunnel up of this user sets on the routing lists.
    private async Task<ListsLimit?> ServerListsLimitAsync(CancellationToken ct) =>
        activeScope.IsOwnedBy(CurrentScope.UserRoot, CurrentScope.Sid)
            ? await ServerListsOnly.FirstAsync(store, RunningMembers(), ct).ConfigureAwait(false)
            : null;

    // What asking the servers has to say, at the level its news deserves.
    private void OfferNote(string message, Exception? ex)
    {
        if (ex is null)
        {
            logger.LogInformation("{Message}", message);
        }
        else
        {
            logger.LogWarning(ex, "{Message}", message);
        }
    }

    // The tunnel the config screen reports on: the running one while this user owns it, otherwise the config
    // the next connect would raise.
    // The tunnel a question is about, and whether it is up and ours. The mode answers for the picked server.
    protected virtual async Task<(string Config, bool Applied)> InspectTargetAsync(CancellationToken ct)
    {
        var scope = CurrentScope;
        var applied = control.Running && activeScope.IsOwnedBy(scope.UserRoot, scope.Sid);
        var name = applied
            ? control.RunningTarget ?? control.Target ?? string.Empty
            : await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct) ?? string.Empty;
        return (name, applied);
    }

    // Apps + services for per-app tunneling; enumerated as SYSTEM to read restricted paths. Rows are tab-separated: kind, label, value, detail.
    private static IpcAck ListProcesses()
    {
        var lines = ProcessCatalog.List()
            .Select(e => string.Join('\t', e.Kind, e.Label, e.Value, e.Detail));
        return new IpcAck(true, string.Join('\n', lines));
    }

    // Counts the routes a rule set would put into the tunnel; a Windows host carries any number of them.
    private async Task<IpcAck> CountRoutesAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return new IpcAck(false, "count-routes requires a mode (full|split)");
        }

        var full = string.Equals(args[0], "full", StringComparison.OrdinalIgnoreCase);
        var draft = await geo.MaterializeDraftAsync([.. args.Skip(1)], ct);
        // A name carries no address until connect, where it resolves and cuts or adds about two routes.
        var names = draft.Domains.Count + draft.DirectDomains.Count + draft.BlockDomains.Count;
        var count = SystemRoutes.Tunneled(full, draft.Routes, draft.DirectRoutes, draft.BlockRoutes).Count + (names * 2);
        return new IpcAck(true, $"{{\"routes\":{count.ToString(System.Globalization.CultureInfo.InvariantCulture)},\"limit\":0}}");
    }

    private static bool IsAppRule(string rule) =>
        TokenOf(rule).StartsWith("app:", StringComparison.OrdinalIgnoreCase);

    // The rule without its role.
    private static string TokenOf(string rule)
    {
        var bar = rule.IndexOf('|');
        return bar > 0 ? rule[(bar + 1)..] : rule;
    }

    // Rules that only take effect on a fresh tunnel: any app rule, whose matcher is built at bring-up. Ranges are
    // re-decided by the routing cache and names by the proxy, both on the rule announcement.
    private static bool RequiresReconnect(string rule, bool directIsEager)
    {
        if (IsAppRule(rule))
        {
            return true;
        }

        var bar = rule.IndexOf('|');
        var role = bar > 0 ? rule[..bar].ToLowerInvariant() : "proxy";
        // Every bucket is resolved per destination and re-decided live, so only app rules still need a fresh tunnel.
        return role switch
        {
            "direct" or "exclude" => directIsEager,
            _ => false,
        };
    }

    // Nothing is materialized at bring-up any more; kept so the reconnect rule reads the same on both sides.
    private static bool DirectIsEager(RoutingList? list) => false;

    protected async Task<IpcAck> SaveEditableListAsync(
        IReadOnlyList<string> args,
        IReadOnlyDictionary<string, RuleRoute>? changes,
        CancellationToken ct)
    {
        var result = await OfferedLists.ReadOnlyRefusalAsync(store, args, ct).ConfigureAwait(false)
            ?? await SaveRoutingListAsync(args, ct, changes).ConfigureAwait(false);
        return Searched(result);
    }

    private async Task<IpcAck> SaveRoutingListAsync(
        IReadOnlyList<string> args,
        CancellationToken ct,
        IReadOnlyDictionary<string, RuleRoute>? changes = null)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "save-routing-list requires id and name");
        }

        if (!long.TryParse(args[0], out var id) || id < 0)
        {
            return new IpcAck(false, "invalid routing list id");
        }

        var name = args[1].Trim();
        if (name.Length == 0)
        {
            return new IpcAck(false, "name is required");
        }

        var lists = await store.ListRoutingListsAsync(ct);

        foreach (var entry in args.Skip(2))
        {
            var token = TokenOf(entry);
            if (!token.StartsWith("app:" + TrafficFilter.Prefix, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            var valid = TrafficFilter.TryRead(token[4..], out var filter);
            if (!valid || !entry.StartsWith("block|", StringComparison.OrdinalIgnoreCase))
            {
                var invalid = IpcMessage.Key("Routing_FilterInvalid");
                return new IpcAck(false, invalid);
            }

            if (OwnAppRule.Names(filter.Target))
            {
                var forbidden = IpcMessage.Key("Agent_RoutingListOwnApp", filter.Target);
                return new IpcAck(false, forbidden);
            }
        }

        // A rule on this application would tunnel the agent's own downloads, the resolver upstream and the
        // websocket carrier. The window keeps such a rule out; this closes the same door to the console.
        var own = args.Skip(2).FirstOrDefault(rule => IsAppRule(rule) && OwnAppRule.Names(TokenOf(rule)));
        if (own is not null)
        {
            return new IpcAck(false, IpcMessage.Key("Agent_RoutingListOwnApp", own));
        }

        // Proxy geo (domains/geoip) applies live; app rules and the Block bucket need a fresh tunnel, and so does
        // Direct while its bucket is small enough to be materialized at bring-up. The eager flag is read on both
        // sides: a bucket that crosses the threshold either way leaves stale routes behind or lacks fresh ones.
        var previous = id > 0 ? await store.GetRoutingListAsync(id, ct) : null;
        var previousEager = DirectIsEager(previous);
        var previousReconnect = previous is null
            ? new HashSet<string>(StringComparer.Ordinal)
            : previous.Rules.Select(GeoConfigurator.FormatWithRole)
                .Where(r => RequiresReconnect(r, previousEager))
                .ToHashSet(StringComparer.Ordinal);

        var resultId = await geo.ApplyToRoutingListAsync(id, name, args.Skip(2).ToList(), ct);

        // The first list applies at once.
        if (id == 0 && lists.Count == 0)
        {
            await ConfigRouting.SelectCurrentListAsync(store, resultId, ct).ConfigureAwait(false);
        }

        // Flag a reconnect only when the running tunnel routes through this list and a connect-time rule changed.
        if (RunningMembers().Count > 0)
        {
            var eager = DirectIsEager(await store.GetRoutingListAsync(resultId, ct));
            var newReconnect = args.Skip(2).Where(r => RequiresReconnect(r, eager)).ToHashSet(StringComparer.Ordinal);
            if (await RunningListAsync(resultId, ct).ConfigureAwait(false) && !newReconnect.SetEquals(previousReconnect))
            {
                MarkRestartRequired();
            }
        }

        var tokens = await TunnelTokensAsync(resultId, ct).ConfigureAwait(false);
        await ApplySavedRulesAsync(resultId, tokens, changes, ct).ConfigureAwait(false);
        logger.LogInformation("saved routing list {Id} '{Name}' ({Rules} rules)", resultId, name, args.Count - 2);
        return new IpcAck(true, resultId.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    protected virtual async Task ApplySavedRulesAsync(
        long listId,
        IReadOnlySet<string> tokens,
        IReadOnlyDictionary<string, RuleRoute>? changes,
        CancellationToken ct)
    {
        await KeepAddressesAsync(listId, tokens, ct).ConfigureAwait(false);
        await ReprojectAsync(listId, ct).ConfigureAwait(false);
        AnnounceRules();
    }

    // Each tunnel carries its own share of the list, so the shares are cut afresh before the edit is announced.
    private async Task ReprojectAsync(long listId, CancellationToken ct)
    {
        foreach (var member in RunningMembers())
        {
            if (await store.GetActiveRoutingListIdAsync(member, ct).ConfigureAwait(false) == listId
                && await ConfigRouting.SelectedListAsync(store, member, ct).ConfigureAwait(false) == listId)
            {
                await RoutingProjection.ProjectAsync(store, geo, Roster, member, logger, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> RunningListAsync(long listId, CancellationToken ct)
    {
        foreach (var member in RunningMembers())
        {
            if (await store.GetActiveRoutingListIdAsync(member, ct).ConfigureAwait(false) == listId)
            {
                return true;
            }
        }

        return false;
    }

    // The tunnel runs in its own process and polls for nothing: a rule change is announced to it here, and it
    // decides every destination in use against the new rules.
    private void AnnounceRules() => Announce(RuntimeSnapshotPipe.OpRules);

    // Each tunnel decides its own destinations, so every one that is up hears it.
    private void Announce(string op)
    {
        foreach (var tunnel in RunningMembers())
        {
            _ = Task.Run(() => RuntimeSnapshotPipe.Send(tunnel, op, logger));
        }
    }

    internal void AnnounceLogSettings()
    {
        foreach (var tunnel in RunningMembers())
        {
            _ = RuntimeSnapshotPipe.RefreshLogSettingsAsync(tunnel, logger);
        }
    }

    // Stores the order the routing-list catalogue is shown in.
    private async Task<IpcAck> ReorderRoutingListsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count == 0)
        {
            return new IpcAck(false, "reorder-routing-lists requires the ordered ids");
        }

        var stored = (await store.ListRoutingListSummariesAsync(ct))
            .Select(summary => summary.Id)
            .ToHashSet();
        var ids = RoutingListIds.Parse(args);
        if (ids is null || ids.Any(id => !stored.Contains(id)))
        {
            return new IpcAck(false, "reorder-routing-lists takes the ids of stored lists");
        }

        await store.SetRoutingListOrderAsync(ids, ct);
        return new IpcAck(true, "reordered routing lists");
    }

    private async Task<IpcAck> RemoveRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], out var id) || id <= 0)
        {
            return new IpcAck(false, "remove-routing-list requires a positive id");
        }

        var refusal = await ServerListsOnly.RemovalRefusalAsync(store, id, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        await store.RemoveRoutingListAsync(id, ct).ConfigureAwait(false);
        await KeepAddressesAsync(id, new HashSet<string>(StringComparer.Ordinal), ct).ConfigureAwait(false);
        logger.LogInformation("removed routing list {Id}", id);
        return new IpcAck(true, $"removed routing list {id}");
    }

    /// <summary>
    /// Takes the newer versions of the lists the server keeps read-only, for the user whose tunnel runs.
    /// </summary>
    public Task TakeReadOnlyVersionsAsync(IReadOnlyList<long> ids, CancellationToken ct) =>
        TakeVersionsAsync(ScopeFor(activeScope.OwnerRoot, activeScope.OwnerSid), ids, ct);

    // Takes the newer versions of the read-only lists in the scope of their user, the way the update of a list does.
    private async Task TakeVersionsAsync(BrokerScope scope, IReadOnlyList<long> ids, CancellationToken ct)
    {
        _connectionScope.Value = scope;
        foreach (var id in ids)
        {
            try
            {
                var taken = await UpdateRoutingListAsync([id.ToString(System.Globalization.CultureInfo.InvariantCulture)], ct).ConfigureAwait(false);
                if (taken.Ok)
                {
                    logger.LogInformation("routing list {Id} took the newer version its server keeps read-only", id);
                }
                else
                {
                    logger.LogWarning("routing list {Id} did not take the newer version its server keeps read-only: {Message}", id, taken.Message);
                }
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "routing list {Id} did not take the newer version its server keeps read-only", id);
            }
        }
    }

    // Takes the newer version the server handed out for a list, by the commands that save a list and its settings.
    private async Task<IpcAck> UpdateRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], out var id) || id <= 0)
        {
            return new IpcAck(false, "update-routing-list requires a positive id");
        }

        if (await OfferedLists.WaitingAsync(store, id, ct).ConfigureAwait(false) is not { } waiting)
        {
            return new IpcAck(false, $"routing list {id} holds the newest version of its server");
        }

        var saved = await SaveRoutingListAsync(waiting.SaveArgs, ct);
        if (!saved.Ok)
        {
            return saved;
        }

        await OfferedLists.SettleAsync(store, id, ct).ConfigureAwait(false);

        return await SetRoutingSettingsAsync(waiting.SettingsArgs, ct);
    }

    private async Task<IpcAck> GetRoutingListAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], out var id) || id <= 0)
        {
            return new IpcAck(false, "get-routing-list requires a positive id");
        }

        var list = await store.GetRoutingListStampAsync(id, ct);
        if (list is null)
        {
            return new IpcAck(false, $"unknown routing list: {id}");
        }

        var tokens = list.Rules.Select(GeoConfigurator.FormatWithRole);
        return new IpcAck(true, string.Join('\n', tokens));
    }

    private async Task<IpcAck> SetRoutingSettingsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], out var id) || id <= 0)
        {
            return new IpcAck(false, "set-routing-settings requires a positive routing list id");
        }

        if (await store.GetRoutingListStampAsync(id, ct) is null)
        {
            return new IpcAck(false, $"unknown routing list: {id}");
        }

        // Args after id: exclusions, all-UDP, mode, use-global-proxy. All optional; all-default clears the row.
        // IPv6 is per-config now (set-websocket), no longer carried here.
        var exclusions = args.Count > 1 ? args[1].Trim() : string.Empty;
        var udpArg = args.Count > 2 ? args[2].Trim().ToLowerInvariant() : "off";
        var allUdp = udpArg is "on" or "1" or "true" or "yes";
        var globalArg = args.Count > 4 ? args[4].Trim().ToLowerInvariant() : "off";
        var useGlobalProxy = globalArg is "on" or "1" or "true" or "yes";

        // Mode mirrors the global-proxy flag: full routes everything minus Direct, split tunnels only Proxy.
        var mode = useGlobalProxy ? "full" : "split";

        // Every field here is read once at bring-up, so a real change needs a fresh tunnel - but a save that
        // changes nothing must not light the banner.
        var previous = await store.GetRoutingSettingsAsync(id, ct);
        var changed = (previous?.AllUdp ?? false) != allUdp
            || (previous?.UseGlobalProxy ?? false) != useGlobalProxy
            || !string.Equals(previous?.Exclusions ?? string.Empty, exclusions, StringComparison.Ordinal);

        if (exclusions.Length == 0 && !allUdp && !useGlobalProxy)
        {
            await store.RemoveRoutingSettingsAsync(id, ct);
        }
        else
        {
            await store.SetRoutingSettingsAsync(new RoutingSettings(id, exclusions, allUdp, mode, useGlobalProxy), ct);
        }

        // Settings apply on a fresh tunnel; flag a reconnect when the running tunnel routes through this list.
        if (changed && RunningMembers().Count > 0)
        {
            if (await RunningListAsync(id, ct).ConfigureAwait(false))
            {
                MarkRestartRequired();
            }
        }

        logger.LogInformation("routing list {Id} saved: exclusions {Len} characters, all UDP through the tunnel: {Udp}, mode {Mode}, everything through the tunnel except the direct list: {Global}", id, exclusions.Length, allUdp, mode, useGlobalProxy);
        return new IpcAck(true, IpcMessage.Key("Agent_RoutingSettingsSaved"));
    }

    private async Task<IpcAck> GetRoutingSettingsAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !long.TryParse(args[0], out var id) || id <= 0)
        {
            return new IpcAck(false, "get-routing-settings requires a positive id");
        }

        if (await store.GetRoutingListStampAsync(id, ct) is null)
        {
            return new IpcAck(false, $"unknown routing list: {id}");
        }

        var settings = await store.GetRoutingSettingsAsync(id, ct);
        var json = System.Text.Json.JsonSerializer.Serialize(new
        {
            exclusions = settings?.Exclusions ?? string.Empty,
            allUdp = settings?.AllUdp ?? false,
            mode = settings?.Mode ?? "split",
            useGlobalProxy = settings?.UseGlobalProxy ?? false,
        });
        return new IpcAck(true, json);
    }

    private async Task<IpcAck> AssignRoutingAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return new IpcAck(false, "assign-routing requires a list id (or 'none')");
        }

        long? listId = null;
        if (!args[0].Equals("none", StringComparison.OrdinalIgnoreCase))
        {
            if (!long.TryParse(args[0], out var id) || id <= 0)
            {
                return new IpcAck(false, "invalid routing list id");
            }

            if (await store.GetRoutingListStampAsync(id, ct) is null)
            {
                return new IpcAck(false, $"unknown routing list: {id}");
            }

            listId = id;
        }

        var selectedConfig = await store.GetSettingAsync(StateKeys.SelectedTarget, ct).ConfigureAwait(false);
        var refusal = await ServerListsOnly.AssignmentRefusalAsync(store, selectedConfig, listId, ct).ConfigureAwait(false);
        if (refusal is not null)
        {
            return refusal;
        }

        var currentList = await ConfigRouting.CurrentListAsync(store, ct).ConfigureAwait(false);
        Journal(SwitchLog.RoutingList(await ListNameAsync(currentList, ct), await ListNameAsync(listId, ct)));
        await ConfigRouting.SelectCurrentListAsync(store, listId, ct).ConfigureAwait(false);
        if (currentList != listId && selectedConfig is not null && RunningMembers().Contains(selectedConfig, StringComparer.Ordinal))
        {
            // Routing applies on a fresh tunnel; flag a restart instead of re-applying live.
            MarkRestartRequired();
        }

        logger.LogInformation("routing list {List} selected for {Config}", listId, selectedConfig);
        return new IpcAck(true, $"routing: {listId?.ToString(System.Globalization.CultureInfo.InvariantCulture) ?? "none"} (applies on reconnect)");
    }

    // Keeps a switchover in the log whatever the capture floor is: it is what a support thread reads first.
    private void Journal(string? line)
    {
        if (line is { Length: > 0 })
        {
            logStore.AppendAgent(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), SwitchLog.LevelId, SwitchLog.Source, line);
        }
    }

    // The name a routing list id stands for; null id is routing off.
    private async Task<string?> ListNameAsync(long? listId, CancellationToken ct)
    {
        return listId is long id ? (await store.GetRoutingListStampAsync(id, ct))?.Name : null;
    }

    /// <summary>
    /// Sets what the machine is asked to keep up. A machine on one tunnel connects the selected configuration.
    /// </summary>
    protected virtual async Task<IpcAck> SetConnectionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1)
        {
            return new IpcAck(false, "set-connection requires connect or disconnect");
        }

        var connect = args[0].Equals("connect", StringComparison.OrdinalIgnoreCase);
        if (!connect && !args[0].Equals("disconnect", StringComparison.OrdinalIgnoreCase))
        {
            return new IpcAck(false, $"unknown connection state: {args[0]}");
        }

        var scope = CurrentScope;

        // The single machine-wide tunnel belongs to one user; another user's request needs an explicit takeover.
        if (control.Running && !activeScope.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            var takeover = connect && args.Any(a => a.Equals("takeover", StringComparison.OrdinalIgnoreCase));
            if (!takeover)
            {
                return new IpcAck(false, IpcMessage.Key("Agent_TunnelOwnedByOther"));
            }
        }

        if (connect)
        {
            var owned = control.Running && activeScope.IsOwnedBy(scope.UserRoot, scope.Sid);
            activeScope.SetOwner(scope.UserRoot, scope.Sid);
            var target = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct);
            if (!string.IsNullOrEmpty(target))
            {
                control.SetTarget(target);
            }

            await store.SetSettingAsync("last-owner-root", scope.UserRoot, ct);
            await store.SetSettingAsync("last-owner-target", target ?? string.Empty, ct);
            if (owned && control.KeepRunning())
            {
                logger.LogInformation("connect requested by {Root}; {Config} is already {State}, so it is left standing",
                    scope.UserRoot, control.RunningTarget, control.Connected ? "connected" : "being dialled");
                return new IpcAck(true, control.Connected ? "connected" : "connecting");
            }

            if (owned && control.RunningTarget is { } previous && previous != target)
            {
                var selections = VpnNodeSelections.For(store);
                selections.Clear(previous);
            }

            control.SetRunning(true);
            logger.LogInformation("connect requested by {Root}", scope.UserRoot);
            return new IpcAck(true, "connecting");
        }

        if (control.RunningTarget is { } stopped)
        {
            var selections = VpnNodeSelections.For(store);
            selections.Clear(stopped);
        }

        control.SetRunning(false);
        logger.LogInformation("disconnect requested by {Root}", scope.UserRoot);
        return new IpcAck(true, "disconnecting");
    }

    private async Task<IpcAck> SelectConfigAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        // An empty name unpicks the configuration: the next connect has no target until one is chosen again.
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return await ClearSelectedConfigAsync(ct);
        }

        var name = args[0];
        if (!await configRepo.ExistsAsync(name, ct))
        {
            return new IpcAck(false, $"unknown config: {name}");
        }

        var currentSelection = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct);
        if (string.Equals(name, currentSelection, StringComparison.Ordinal))
        {
            return new IpcAck(true, $"already active: {name}");
        }

        // Persist the per-user selection; reflect it on the shared control only when this user owns the tunnel or none runs.
        await store.SetSettingAsync(AgentControl.SelectedTargetKey, name, ct);
        Journal(SwitchLog.Config(currentSelection, name));
        if (!control.Running || activeScope.IsOwnedBy(CurrentScope.UserRoot, CurrentScope.Sid))
        {
            control.SetTarget(name);
        }

        logger.LogInformation("selected configuration '{Config}'", name);

        // No auto-switch; the tunnel keeps running. Selection takes effect on the next connect.
        return new IpcAck(true, control.Running ? $"selected {name} (reconnect to apply)" : $"selected {name}");
    }

    // Leaves this user with no configuration selected; a tunnel bound to it has nothing left to run for and
    // is taken down with the selection.
    private async Task<IpcAck> ClearSelectedConfigAsync(CancellationToken ct)
    {
        var previous = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct);
        await store.SetSettingAsync(AgentControl.SelectedTargetKey, string.Empty, ct);
        Journal(SwitchLog.Config(previous, null));
        var owned = activeScope.IsOwnedBy(CurrentScope.UserRoot, CurrentScope.Sid);
        if (!control.Running || owned)
        {
            control.ClearTarget();
        }

        if (control.Running && owned)
        {
            if (control.RunningTarget is { } stopped)
            {
                var selections = VpnNodeSelections.For(store);
                selections.Clear(stopped);
            }

            control.SetRunning(false);
            logger.LogInformation("no configuration selected, so the tunnel bound to it is being taken down");
            return new IpcAck(true, "selection cleared, disconnecting");
        }

        logger.LogInformation("no configuration selected");
        return new IpcAck(true, "selection cleared");
    }

    private async Task<IpcAck> AddSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "add-source requires a kind (geosite/geoip) and a url");
        }

        var kind = args[0].Equals("geoip", StringComparison.OrdinalIgnoreCase) ? "geoip" : "geosite";
        var url = args[1].Trim();
        if (url.Length == 0)
        {
            return new IpcAck(false, "url is required");
        }

        var existing = await store.ListGeoSourcesAsync(ct);
        var position = existing.Count == 0 ? 1 : existing.Max(s => s.Position) + 1;
        var name = GeoSourceNames.Free(existing, kind, position);
        var source = new GeoSource(name, kind, url, position);
        await store.SaveGeoSourceAsync(source, ct);
        logger.LogInformation("added geo source {Name} ({Kind}) {Url}", name, kind, url);

        // Download + re-materialize off the command path; the ack returns immediately.
        EnqueueGeoRefresh([source], forceResolve: false);
        return new IpcAck(true, IpcMessage.Key("Agent_SourceAdded", name));
    }

    private async Task<IpcAck> RemoveSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "remove-source requires a name");
        }

        var name = args[0];
        await store.RemoveGeoSourceAsync(name, ct);
        _lastError.TryRemove(name, out _);
        try
        {
            var path = TunnelPaths.GeoDataFile(name);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (IOException)
        {
        }

        await geo.RematerializeAllRoutingListsAsync(ct);
        logger.LogInformation("removed geo source {Name}", name);
        return new IpcAck(true, IpcMessage.Key("Agent_SourceRemoved", name));
    }

    private async Task<IpcAck> EditSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 3)
        {
            return new IpcAck(false, "edit-source requires a name, a kind (geosite/geoip) and a url");
        }

        var name = args[0];
        var kind = args[1].Equals("geoip", StringComparison.OrdinalIgnoreCase) ? "geoip" : "geosite";
        var url = args[2].Trim();
        if (url.Length == 0)
        {
            return new IpcAck(false, "url is required");
        }

        var existing = (await store.ListGeoSourcesAsync(ct))
            .FirstOrDefault(s => string.Equals(s.Name, name, StringComparison.Ordinal));
        if (existing is null)
        {
            return new IpcAck(false, $"unknown source: {name}");
        }

        // Keep the opaque name and position; only kind/url change.
        var source = existing with { Kind = kind, Url = url, Pin = existing.Url == url ? existing.Pin : string.Empty, ExpectedSha256 = existing.Url == url ? existing.ExpectedSha256 : string.Empty };
        await store.SaveGeoSourceAsync(source, ct);

        // On a url change the cached conditional-GET validators (keyed by the unchanged name) would make a
        // new host falsely return 304 and keep the old data; drop the cached file to force a full download.
        if (!string.Equals(existing.Url, url, StringComparison.Ordinal))
        {
            try
            {
                var path = TunnelPaths.GeoDataFile(name);
                if (File.Exists(path))
                {
                    File.Delete(path);
                }
            }
            catch (IOException)
            {
            }
        }

        logger.LogInformation("edited geo source {Name} ({Kind}) {Url}", name, kind, url);

        // Download + re-materialize off the command path; the ack returns immediately.
        EnqueueGeoRefresh([source], forceResolve: true);
        return new IpcAck(true, IpcMessage.Key("Agent_SourceEdited", name));
    }

    private async Task<IpcAck> RestoreGeoDefaultsAsync(CancellationToken ct)
    {
        var restored = await GeoDefaults.RestoreAsync(store, ct).ConfigureAwait(false);
        EnqueueGeoRefresh(restored, forceResolve: true);
        return new IpcAck(true, IpcMessage.Key("Agent_GeoDefaultsRestored"));
    }

    private async Task<IpcAck> UpdateSourcesAsync(CancellationToken ct)
    {
        // User-initiated refresh forces re-resolve even for unchanged sources.
        var sources = await store.ListGeoSourcesAsync(ct);
        EnqueueGeoRefresh(sources, forceResolve: true);
        return new IpcAck(true, IpcMessage.Key("Agent_UpdateAllStarted", sources.Count));
    }

    private async Task<IpcAck> UpdateSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "update-source requires a name");
        }

        var sources = await store.ListGeoSourcesAsync(ct);
        var source = sources.FirstOrDefault(s => string.Equals(s.Name, args[0], StringComparison.Ordinal));
        if (source is null)
        {
            return new IpcAck(false, $"unknown source: {args[0]}");
        }

        // User-initiated per-source update forces re-resolve.
        EnqueueGeoRefresh([source], forceResolve: true);
        return new IpcAck(true, IpcMessage.Key("Agent_UpdateSourceStarted", source.Name));
    }

    /// <summary>
    /// Check every source for a newer remote file; returns how many have an update available.
    /// </summary>
    public async Task<(int Available, int Total)> CheckAllSourcesAsync(CancellationToken ct)
    {
        var sources = await store.ListGeoSourcesAsync(ct);
        if (sources.Count == 0)
        {
            return (0, 0);
        }

        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(20));

        var available = 0;
        foreach (var source in sources)
        {
            if (await CheckOneAsync(source, budget.Token) == GeoUpdateChecker.Status.Available)
            {
                available++;
            }
        }

        await BroadcastIfChangedAsync(ct);
        return (available, sources.Count);
    }

    /// <summary>
    /// Downloads every geo source now (the periodic auto-update); a changed base advances the geo-updated tick. Returns the source count.
    /// </summary>
    public async Task<int> UpdateAllSourcesAsync(CancellationToken ct)
    {
        var sources = await store.ListGeoSourcesAsync(ct);
        if (sources.Count > 0)
        {
            EnqueueGeoRefresh(sources, forceResolve: false);
        }

        return sources.Count;
    }

    // Republishes what the store holds about the sources; the snapshot is built from it on every push.
    private async Task<IpcAck> RefreshSourcesAsync(CancellationToken ct)
    {
        await BroadcastIfChangedAsync(ct);
        return new IpcAck(true, string.Empty);
    }

    private async Task<IpcAck> CheckSourcesAsync(CancellationToken ct)
    {
        var (available, total) = await CheckAllSourcesAsync(ct);
        if (total == 0)
        {
            return new IpcAck(true, IpcMessage.Key("Agent_NoSourcesToCheck"));
        }

        return new IpcAck(true, available == 0
            ? IpcMessage.Key("Agent_CheckedNoUpdates", total)
            : IpcMessage.Key("Agent_CheckedUpdatesAvailable", total, available));
    }

    private async Task<IpcAck> CheckSourceAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "check-source requires a name");
        }

        var sources = await store.ListGeoSourcesAsync(ct);
        var source = sources.FirstOrDefault(s => string.Equals(s.Name, args[0], StringComparison.Ordinal));
        if (source is null)
        {
            return new IpcAck(false, $"unknown source: {args[0]}");
        }

        var status = await CheckOneAsync(source, ct);
        await BroadcastIfChangedAsync(ct);
        return new IpcAck(true, status switch
        {
            GeoUpdateChecker.Status.Available => IpcMessage.Key("Agent_SourceUpdateAvailable", source.Name),
            GeoUpdateChecker.Status.UpToDate => IpcMessage.Key("Agent_SourceUpToDate", source.Name),
            _ => IpcMessage.Key("Agent_SourceCheckFailed", source.Name),
        });
    }

    private async Task<GeoUpdateChecker.Status> CheckOneAsync(GeoSource source, CancellationToken ct)
    {
        GeoUpdateChecker.Status status;
        try
        {
            // Per-source ceiling; bounds the single-source path that has no outer budget.
            using var perSource = CancellationTokenSource.CreateLinkedTokenSource(ct);
            perSource.CancelAfter(TimeSpan.FromSeconds(10));
            status = await geoUpdateChecker.CheckAsync(source, perSource.Token);
        }
        catch (OperationCanceledException)
        {
            return GeoUpdateChecker.Status.Unknown;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "could not check the rule database {Name} for a newer version; the copy already downloaded stays in use", source.Name);
            return GeoUpdateChecker.Status.Unknown;
        }

        if (status != GeoUpdateChecker.Status.Unknown)
        {
            await store.SetGeoUpdateAvailableAsync(source.Name, status == GeoUpdateChecker.Status.Available, ct);
        }

        return status;
    }

    private static string ShortError(Exception ex)
    {
        var inner = ex is AggregateException agg && agg.InnerException is not null ? agg.InnerException : ex;
        var message = (inner.Message ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        if (message.Length == 0)
        {
            message = inner.GetType().Name;
        }

        return message.Length > 200 ? message[..200] + "…" : message;
    }

    // Queue a geo refresh, coalesced through the session coordinator. forceResolve re-validates even unchanged sources.
    private void EnqueueGeoRefresh(IReadOnlyList<GeoSource> sources, bool forceResolve)
    {
        lock (_geoSessionGate)
        {
            if (_geoRunning)
            {
                _geoQueued = true;
                _geoQueuedForce |= forceResolve;
                foreach (var source in sources)
                {
                    _geoQueuedNames.Add(source.Name);
                }

                return;
            }

            _geoRunning = true;
        }

        _ = RunGeoSessionChainAsync(sources, forceResolve);
    }

    // Run sessions one at a time; drain queued requests. The running flag and queue share one lock.
    private async Task RunGeoSessionChainAsync(IReadOnlyList<GeoSource> sources, bool forceResolve)
    {
        while (true)
        {
            try
            {
                await _geoDownloadGate.WaitAsync().ConfigureAwait(false);
                try
                {
                    await RunGeoSessionAsync(sources, forceResolve).ConfigureAwait(false);
                }
                finally
                {
                    _geoDownloadGate.Release();
                }
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "refreshing the rule databases failed part-way; the rules already in force keep working and the refresh is tried again");
            }

            HashSet<string> queuedNames;
            lock (_geoSessionGate)
            {
                if (!_geoQueued)
                {
                    _geoRunning = false;
                    return;
                }

                queuedNames = new HashSet<string>(_geoQueuedNames, StringComparer.Ordinal);
                forceResolve = _geoQueuedForce;
                _geoQueued = false;
                _geoQueuedForce = false;
                _geoQueuedNames.Clear();
            }

            // Re-read the stored sources so a source added or removed between the trigger and this run is
            // reflected; a queued name whose source is gone is simply dropped. A store failure here must not
            // escape the chain (that would leave _geoRunning stuck true and wedge all future refreshes) - fall
            // back to an empty set, which still runs a forced re-validate and loops to drain any further queue.
            try
            {
                var all = await store.ListGeoSourcesAsync(CancellationToken.None);
                sources = all.Where(source => queuedNames.Contains(source.Name)).ToList();
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "the list of rule databases could not be re-read, so the queued refresh only re-checks what is already loaded");
                sources = [];
            }
        }
    }

    // One refresh session: download changed sources, re-materialize lists, bump the resolve epoch when forced or changed.
    private async Task RunGeoSessionAsync(IReadOnlyList<GeoSource> sources, bool forceResolve)
    {
        // Time the session for diagnostics.
        var geoSw = System.Diagnostics.Stopwatch.StartNew();
        logger.LogDebug("geo refresh session: {Count} source(s) [{Names}], forceResolve={Force}",
            sources.Count, string.Join(",", sources.Select(source => source.Name)), forceResolve);

        // Claim only sources not already in flight.
        var pending = sources.Where(source => _updating.TryAdd(source.Name, default)).ToList();
        var changed = false;
        var rebuilt = false;
        if (pending.Count > 0)
        {
            var progress = CreateGeoProgressPublisher();
            using var stopProgress = new CancellationTokenSource();
            var reporting = progress.RunAsync(stopProgress.Token);
            progress.Notify();
            try
            {
                // Download sources concurrently; slow ones don't block the others.
                var downloads = pending.Select(async source =>
                {
                    try
                    {
                        var srcSw = System.Diagnostics.Stopwatch.StartNew();
                        var before = await store.GetGeoFileAsync(source.Name).ConfigureAwait(false);
                        var reporter = new SourceProgress(_updating, source.Name, progress);
                        var after = await geoFileUpdater.UpdateAsync(source, reporter).ConfigureAwait(false);
                        // Compare by content hash, not timestamp; 304 leaves the hash equal.
                        var srcChanged = before is null || !string.Equals(before.Sha256, after.Sha256, StringComparison.Ordinal);
                        if (srcChanged)
                        {
                            changed = true;
                        }

                        logger.LogDebug("geo source {Name}: {State} in {Ms} ms",
                            source.Name, srcChanged ? "changed" : "unchanged (304/same hash)", srcSw.ElapsedMilliseconds);

                        // Downloaded: the store drops the update flag, the prior failure goes here.
                        _lastError.TryRemove(source.Name, out _);
                        // Indeterminate while re-materializing.
                        var volume = _updating[source.Name].Download;
                        _updating[source.Name] = (volume with { Percent = -1 }, true);
                    }
                    catch (Exception ex)
                    {
                        logger.LogWarning(ex, "the rule database {Name} could not be downloaded; the copy already on disk stays in use, rules do not change", source.Name);
                        _lastError[source.Name] = ShortError(ex);
                        _updating.TryRemove(source.Name, out _);
                    }

                    await progress.PublishAsync().ConfigureAwait(false);
                });
                await Task.WhenAll(downloads).ConfigureAwait(false);

                stopProgress.Cancel();
                await reporting.ConfigureAwait(false);

                try
                {
                    using (logger.Step("re-materialize routing lists"))
                    {
                        rebuilt = await RematerializeAllUsersAsync(force: forceResolve).ConfigureAwait(false);
                    }
                }
                catch (Exception ex)
                {
                    logger.LogError(ex, "the routing lists could not be rebuilt from the refreshed databases; they keep the rules they had, so a new database does not take effect until this succeeds");
                }
            }
            finally
            {
                foreach (var source in pending)
                {
                    _updating.TryRemove(source.Name, out _);
                }

                stopProgress.Cancel();
                await reporting.ConfigureAwait(false);
                await progress.PublishAsync().ConfigureAwait(false);
            }
        }

        // Advance the resolve epoch when forced or changed; stamp the refresh time.
        if (forceResolve || changed || rebuilt)
        {
            await BumpResolveEpochAsync();
        }

        await store.SetSettingAsync("geo-last-refresh", DateTimeOffset.UtcNow.ToString("O", System.Globalization.CultureInfo.InvariantCulture));

        // A real base change advances the geo-updated tick and is pushed so the tray can announce it.
        if (changed)
        {
            Interlocked.Increment(ref _geoUpdatedTick);
            await BroadcastIfChangedAsync(CancellationToken.None);
        }

        if (changed || rebuilt)
        {
            await ReprojectRunningAsync(CancellationToken.None).ConfigureAwait(false);
        }

        logger.LogDebug("geo refresh session done: changed={Changed}, rebuilt={Rebuilt}, re-resolve triggered={Bumped} [{Ms} ms]",
            changed, rebuilt, forceResolve || changed || rebuilt, geoSw.ElapsedMilliseconds);
    }

    // A base that changed reaches the running tunnel without a reconnect: its share is cut afresh from the rebuilt
    // lists of the user who raised it and announced, as a saved list is. The tunnel reads only the share it was
    // handed, so without this a list that sends a category through it lets what the category gained go past it.
    private async Task ReprojectRunningAsync(CancellationToken ct)
    {
        var members = RunningMembers();
        if (members.Count == 0)
        {
            return;
        }

        try
        {
            var owner = activeScope.Store;
            var ownerGeo = new GeoConfigurator(owner, geoFiles);
            foreach (var member in members)
            {
                await RoutingProjection.ProjectAsync(owner, ownerGeo, Roster, member, logger, ct);
            }

            AnnounceRules();
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "the refreshed rule databases could not be handed to the running tunnel; they take effect on the next connect");
        }
    }

    // Internal counters (not user settings): resolve epoch and last-refresh stamp.
    private async Task BumpResolveEpochAsync()
    {
        var current = await store.GetSettingAsync("geo-resolve-epoch");
        var next = (long.TryParse(current, System.Globalization.NumberStyles.Integer, System.Globalization.CultureInfo.InvariantCulture, out var value) ? value : 0) + 1;
        await store.SetSettingAsync("geo-resolve-epoch", next.ToString(System.Globalization.CultureInfo.InvariantCulture));
    }

    // Re-materialize routing lists for every known user against the current geo bases.
    private async Task<bool> RematerializeAllUsersAsync(CancellationToken ct = default, bool force = true)
    {
        var rebuilt = false;
        foreach (var root in registry.OpenedRoots())
        {
            var scopeStore = storeFactory.For(root);
            var configurator = new GeoConfigurator(scopeStore, geoFiles);
            if (force)
            {
                await configurator.RematerializeAllRoutingListsAsync(ct).ConfigureAwait(false);
                rebuilt = true;
            }
            else
            {
                rebuilt |= await configurator.RematerializeChangedSourcesAsync(ct).ConfigureAwait(false);
            }
        }

        return rebuilt;
    }

    /// <summary>
    /// Refresh the geo cache when it is older than its validity window.
    /// </summary>
    public async Task RefreshStaleGeoAsync(CancellationToken ct)
    {
        var sources = await store.ListGeoSourcesAsync(ct);
        if (sources.Count == 0)
        {
            return;
        }

        // Only refresh when something consumes geo routing.
        if (await ConfigRouting.CurrentListAsync(store, ct) is null && !control.Running)
        {
            return;
        }

        var settings = await settingsStore.LoadAsync(ct);
        var validity = TimeSpan.FromHours(Math.Clamp(settings.GeoCacheValidityHours, 1, 24 * 30));
        var last = await store.GetSettingAsync("geo-last-refresh", ct);
        if (last is not null
            && DateTimeOffset.TryParse(last, System.Globalization.CultureInfo.InvariantCulture, System.Globalization.DateTimeStyles.RoundtripKind, out var when)
            && DateTimeOffset.UtcNow - when < validity)
        {
            return;   // still within the validity window
        }

        EnqueueGeoRefresh(sources, forceResolve: true);
    }

    private GeoProgressPublisher CreateGeoProgressPublisher() =>
        new GeoProgressPublisher(
            () => BroadcastIfChangedAsync(CancellationToken.None, includeTray: false),
            ex => logger.LogWarning(ex, "the rule database download status could not be sent"));

    private sealed class SourceProgress : IProgress<GeoDownload>
    {
        private readonly System.Collections.Concurrent.ConcurrentDictionary<string, (GeoDownload Download, bool Finished)> _updates;
        private readonly string _name;
        private readonly GeoProgressPublisher _publisher;

        /// <summary>
        /// ctor
        /// </summary>
        public SourceProgress(
            System.Collections.Concurrent.ConcurrentDictionary<string, (GeoDownload Download, bool Finished)> updates,
            string name,
            GeoProgressPublisher publisher)
        {
            _updates = updates;
            _name = name;
            _publisher = publisher;
        }

        public void Report(GeoDownload value)
        {
            if (_updates[_name].Download != value)
            {
                _updates[_name] = (value, false);
                _publisher.Notify();
            }
        }
    }

    private async Task<IpcAck> SetSettingAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2)
        {
            return new IpcAck(false, "set-setting requires a key and a value");
        }

        var key = args[0];
        if (!await settingsStore.SetAsync(key, args[1], ct))
        {
            return new IpcAck(false, $"invalid setting or value; keys: {string.Join(", ", SettingsStore.Keys())}");
        }

        if (SettingsStore.IsGeoScheduleSetting(key))
        {
            SettingChangeSignal.Notify(GeoUpdateCheckService.ChangeName);
            logger.LogInformation("set setting {Key}", key);
            return new IpcAck(true, $"set {key}");
        }

        if (LogLevelWatcher.HandlesSetting(key))
        {
            var (loaded, _) = await logSettings.ApplyAsync().ConfigureAwait(false);
            AnnounceLogSettings();
            if (!loaded)
            {
                return new IpcAck(true, $"set {key}");
            }

            if (key == LogLevelWatcher.SettingKey)
            {
                var level = logLevel.Current;
                logger.LogInformation("log level set to {Level}", level);
                return new IpcAck(true, $"log level = {level}");
            }

            var routing = RouteLog.Enabled ? "on" : "off";
            logger.LogInformation("routing log {State}", routing);
            return new IpcAck(true, $"routing log {routing}");
        }

        // The route lifetime applies live; the running tunnel adopts it for what it already holds.
        if (key == AppSettings.RouteTtlKey)
        {
            Announce(RuntimeSnapshotPipe.OpTtl);
            logger.LogInformation("route lifetime set to {Value} s", args[1]);
            return new IpcAck(true, $"route lifetime = {args[1]} s");
        }

        // The local proxy applies live: the listener moves to the new settings before the answer goes back.
        if (LocalProxyService.HandlesSetting(key))
        {
            await proxy.RefreshAsync(ct).ConfigureAwait(false);
            logger.LogInformation("set setting {Key}", key);
            return proxy.Error.Length > 0
                ? new IpcAck(false, $"the local proxy did not start: {proxy.Error}")
                : new IpcAck(true, $"set {key}");
        }

        if (WindowsHotspotService.HandlesSetting(key))
        {
            hotspot.RequestSettingsRefresh();
            logger.LogInformation("set setting {Key}", key);
            return new IpcAck(true, $"set {key}");
        }

        // Another source or channel is read at once, so the window shows what it offers.
        if (key is SettingKeys.UpdateSource or SettingKeys.UpdateChannel or SettingKeys.TestUpdateUrl or "allow-prerelease")
        {
            logger.LogInformation("set setting {Key}", key);
            var scope = CurrentScope;
            lock (_updateStateGate)
            {
                _updateSelectionRevision++;
                Volatile.Write(ref _updateScope, scope);
                if (_updateWake.CurrentCount == 0)
                {
                    _updateWake.Release();
                }
            }

            return new IpcAck(true, $"set {key}");
        }

        var value = args[1];
        if (await AppliedAsync(key, value, ct).ConfigureAwait(false) is { } applied)
        {
            return applied;
        }

        logger.LogInformation("set setting {Key} = {Value}", key, args[1]);
        return new IpcAck(true, $"set {key} = {args[1]} (applies on reconnect)");
    }

    /// <summary>
    /// Answers a setting the machine takes at once; null for one that waits for a reconnect.
    /// </summary>
    protected virtual Task<IpcAck?> AppliedAsync(string key, string value, CancellationToken ct)
    {
        return Task.FromResult<IpcAck?>(null);
    }

    private async Task<IpcAck> CollectDiagnosticsAsync(CancellationToken ct)
    {
        try
        {
            var scope = CurrentScope;
            var tray = await BuildTrayStatusAsync(scope, ct).ConfigureAwait(false);
            var active = new Dictionary<string, BundleSession>(StringComparer.Ordinal);
            if (activeScope.IsOwnedBy(scope.UserRoot, scope.Sid))
            {
                foreach (var name in RunningMembers())
                {
                    var connected = IsConnectedMember(name);
                    var held = inspector.HeldSessions(name);
                    var transport = await RunningTransportState.ReadAsync(scope.Store, name, serviceManager, logger, ct).ConfigureAwait(false);
                    active[name] = BundleSession.Capture(connected, transport, held.Mode);
                }
            }

            var path = await diagnostics.CollectAsync(scope.Store, tray, active, ct).ConfigureAwait(false);
            return new IpcAck(true, path);
        }
        catch (Exception ex)
        {
            logger.LogError(ex, "the diagnostics archive could not be built; nothing was written to disk");
            return new IpcAck(false, IpcMessage.Key("Agent_DiagnosticsFailed", ex.Message));
        }
    }

    // Reads a window of one log table for the in-app viewer (OpReadLog), newest first. The agent queries the
    // DB as SYSTEM so an unprivileged UI can view logs it cannot open directly.
    private readonly record struct LogReadOptions(
        string Table,
        long? BeforeId,
        int Limit,
        int? Level,
        string? Search,
        LogTail? Tail);

    private static bool TryReadLogOptions(IReadOnlyList<string> args, out LogReadOptions query)
    {
        if (args.Count < 1 || !IsKnownTable(args[0]))
        {
            query = default;
            return false;
        }

        var table = args[0];
        var limit = args.Count > 1 && int.TryParse(args[1], out var l) ? Math.Clamp(l, 1, 2000) : 400;
        long? beforeId = args.Count > 2 && long.TryParse(args[2], out var b) && b > 0 ? b : null;
        var level = SqliteLogStore.IsLeveled(table) && args.Count > 3 ? LogLevels.MinId(args[3]) : null;
        var search = args.Count > 4 && args[4].Length > 0 ? args[4] : null;
        var tail = args.Count > 6 && long.TryParse(args[5], out var oldest) && oldest > 0
            && long.TryParse(args[6], out var newest) && newest >= oldest
            ? new LogTail(oldest, newest)
            : default(LogTail?);
        query = new LogReadOptions(table, beforeId, limit, level, search, tail);
        return true;
    }

    private async Task<IpcAck> ReadLogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!TryReadLogOptions(args, out var query))
        {
            return new IpcAck(false, "read-log requires a known table (ageo|routes)");
        }

        var window = await QueryLogWindowAsync(query, ct).ConfigureAwait(false);
        return EncodeLogWindow(window);
    }

    private static IpcAck EncodeLogWindow(LogWindow window)
    {
        var json = JsonSerializer.Serialize(window, IpcJson.Options);
        return new IpcAck(true, json);
    }

    private async Task<LogWindow> QueryLogWindowAsync(LogReadOptions query, CancellationToken ct)
    {
        var page = await logStore.QueryAsync(query.Table, query.BeforeId, query.Limit, query.Level, query.Search, ct, query.Tail)
            .ConfigureAwait(false);
        var rows = page.Rows;
        var lines = rows.Select(LogFormat.Render).ToList();
        var ids = rows.Select(row => row.Id).ToArray();
        var firstId = rows.Count > 0 ? rows[^1].Id : 0L;
        var matchCount = query.Search is null ? 0
            : await logStore.CountAsync(query.Table, query.Level, query.Search, ct).ConfigureAwait(false);
        return new LogWindow
        {
            Lines = lines,
            Ids = ids,
            FirstId = firstId,
            IsDelta = page.IsDelta,
            HasOlder = page.HasOlder,
            MatchCount = matchCount
        };
    }

    private async Task<IpcAck> ClearLogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !IsKnownTable(args[0]))
        {
            return new IpcAck(false, "clear-log requires a known table (ageo|routes)");
        }

        await logStore.ClearAsync(args[0], ct);
        logger.LogInformation("log cleared: {Table}", args[0]);
        return new IpcAck(true, "log cleared");
    }

    // Renders a whole log table to text for the UI to save under the user's account (OpExportLog).
    private async Task<IpcAck> ExportLogAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 1 || !IsKnownTable(args[0]))
        {
            return new IpcAck(false, "export-log requires a known table");
        }

        var text = await logStore.RenderAsync(args[0], LogFormat.Render, ct);
        logger.LogInformation("log rendered for export: {Table} ({Chars} chars)", args[0], text.Length);
        return new IpcAck(true, text);
    }

    private static bool IsKnownTable(string name)
    {
        return name is SqliteLogStore.AgentTable or SqliteLogStore.DnsTable or SqliteLogStore.RoutesTable
            or SqliteLogStore.ChecksTable or SqliteLogStore.ProbeTable;
    }

    private async Task<IpcAck> CheckUpdateAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var silent = args.Count > 0 && string.Equals(args[0], "silent", StringComparison.Ordinal);
        var scope = CurrentScope;
        if (silent && args.Count > 1 && string.Equals(args[1], IpcContract.CheckUpdateDetached, StringComparison.Ordinal))
        {
            Volatile.Write(ref _updateScope, scope);
            scope.UpdateCheck.Start(() => CheckDetachedAsync(scope, ct));
            return new IpcAck(true, string.Empty);
        }

        var result = await _updateChecks.RunAsync(0, () => CheckUpdateCoreAsync(silent, scope, null, ct), ct)
            .ConfigureAwait(false);
        var busy = IpcMessage.Key("Agent_UpdateOperationRunning");
        return result?.ToAck() ?? new IpcAck(false, busy);
    }

    private sealed record UpdateCheckResult(bool Ok, string Message, TimeSpan Delay)
    {
        public IpcAck ToAck() => new(Ok, Message);
    }

    private async Task<UpdateCheckResult> CheckUpdateCoreAsync(
        bool silent,
        BrokerScope scope,
        TimeSpan? maxAge,
        CancellationToken ct)
    {
        var selectionRevision = Volatile.Read(ref _updateSelectionRevision);
        var settings = await settingsStore.LoadAsync(ct).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(settings.EffectiveUpdateUrl))
        {
            var missing = IpcMessage.Key("Agent_UpdateUrlNotSet");
            return new UpdateCheckResult(false, missing, UpdateCheckSchedule.Interval);
        }

        lock (_updateStateGate)
        {
            if (!updateState.TryBeginCheck(silent))
            {
                var busy = IpcMessage.Key("Agent_UpdateOperationRunning");
                return new UpdateCheckResult(false, busy, UpdateCheckSchedule.RetryDelay);
            }
        }

        var target = default(UpdateCheckTarget);
        var attempt = default(UpdateAttempt<UpdateInfo>);
        var superseded = false;
        try
        {
            if (!silent)
            {
                await BroadcastIfChangedAsync(ct).ConfigureAwait(false);
            }

            target = await ResolveUpdateTargetAsync(settings, scope, selectionRevision, ct).ConfigureAwait(false);
            if (maxAge is { } age)
            {
                var remaining = _updateSchedule.Remaining(target, age);
                if (remaining > TimeSpan.Zero)
                {
                    return new UpdateCheckResult(true, string.Empty, remaining);
                }
            }

            var version = Version();
            var buildTarget = AppSettings.BuildTarget;
            attempt = await UpdateSources.CheckAvailableAsync(
                target.Routes,
                target.Channel,
                (route, token) => updateChecker.CheckAsync(route, target.Channel, version, buildTarget, token),
                info => info.Compatible ? info.Version : string.Empty,
                NoteUpdateFailure,
                ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogWarning(ex, "update check failed");
        }
        finally
        {
            lock (_updateStateGate)
            {
                superseded = selectionRevision != _updateSelectionRevision;
                updateState.EndCheck(!superseded && attempt?.Succeeded != true);
                if (!superseded && target is not null && attempt is not null && !ct.IsCancellationRequested)
                {
                    _updateSchedule.Complete(target, attempt.Succeeded);
                    var count = target.Routes.Count;
                    ApplyUpdateCheck(target.Selection, attempt, count, target.Channel, selectionRevision);
                }
            }

            await BroadcastIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
        }

        if (superseded)
        {
            var changed = IpcMessage.Key("Agent_UpdateOfferChanged");
            return new UpdateCheckResult(false, changed, UpdateCheckSchedule.RetryDelay);
        }

        if (target is null || attempt is null || !attempt.Succeeded)
        {
            var key = attempt is null ? "Agent_UpdateServerUnavailable"
                : target?.Routes.Count > 1 ? "Agent_UpdateSourcesUnavailable"
                : attempt.Error is null ? "Agent_UpdateCheckFailed" : "Agent_UpdateServerUnavailable";
            var failed = IpcMessage.Key(key);
            return new UpdateCheckResult(false, failed, UpdateCheckSchedule.Interval);
        }

        var info = attempt.Offer;
        var message = info is null ? IpcMessage.Key("Agent_NoUpdates")
            : info.Available ? IpcMessage.Key("Agent_UpdateAvailable", info.Version)
            : IpcMessage.Key("Agent_UpToDate");
        return new UpdateCheckResult(true, message, UpdateCheckSchedule.Interval);
    }

    internal Task WaitForUpdateCheckAsync(TimeSpan delay, CancellationToken ct) => _updateWake.WaitAsync(delay, ct);

    /// <summary>
    /// Checks for updates when due and returns the delay until the next check.
    /// </summary>
    public async Task<TimeSpan> CheckScheduledUpdateAsync(CancellationToken ct)
    {
        var result = await _updateChecks.RunAsync(0, CheckAsync, ct, wait: true).ConfigureAwait(false);
        return result?.Delay ?? UpdateCheckSchedule.RetryDelay;

        Task<UpdateCheckResult> CheckAsync()
        {
            var scope = Volatile.Read(ref _updateScope) ?? CurrentScope;
            return CheckUpdateCoreAsync(true, scope, UpdateCheckSchedule.Interval, ct);
        }
    }

    private async Task<UpdateCheckTarget> ResolveUpdateTargetAsync(
        AppSettings settings,
        BrokerScope scope,
        long revision,
        CancellationToken ct)
    {
        var channel = settings.UpdateChannel;
        var origin = await SettledOriginAsync(settings, ct).ConfigureAwait(false);
        var servers = channel == UpdateChannels.Test ? [] : await UpdateServersAsync(scope, ct).ConfigureAwait(false);
        var selection = channel == UpdateChannels.Test
            ? TestUpdateFeed.Route(settings.TestUpdateUrl)
            : UpdateSources.Pick(settings.UpdateUrl, origin, settings.UpdateSource, servers);
        var routes = UpdateSources.Candidates(settings.UpdateUrl, origin, servers, channel, settings.TestUpdateUrl);
        return new UpdateCheckTarget(channel, selection, routes, revision);
    }

    private void ApplyUpdateCheck(UpdateRoute selection, UpdateAttempt<UpdateInfo> attempt, int count, string channel, long revision)
    {
        var text = string.Empty;
        if (!attempt.Succeeded)
        {
            var route = attempt.Route;
            var key = UpdateSources.FaultKey(route, false, attempt.Error);
            var host = key == UpdateSources.GoneKey ? route.Gone : route.Host;
            text = count > 1 ? IpcMessage.Key("Agent_UpdateSourcesUnavailable") : IpcMessage.Key(key, host);
        }

        _updateFault = UpdateSources.Next(_updateFault, text, DateTimeOffset.UtcNow, selection, channel);
        if (attempt.Succeeded)
        {
            var offer = attempt.Offer is { } found ? found with { Selection = selection } : null;
            updateState.ReplaceOffer(offer);
            _updateOfferRevision = revision;
        }
        else if (_updateOfferRevision != revision || updateState.Latest?.MatchesSelection(selection, channel) != true)
        {
            updateState.ReplaceOffer(null);
        }
    }

    // The origin once the version running is known; the source that handed the setup becomes it after the install.
    private async Task<UpdateOrigin> SettledOriginAsync(AppSettings settings, CancellationToken ct)
    {
        var (origin, handed) = UpdateSources.Settle(settings.UpdateOrigin, settings.UpdateHanded, Version());
        if (!ReferenceEquals(handed, settings.UpdateHanded))
        {
            await settingsStore.SetOriginAsync(origin, handed, ct).ConfigureAwait(false);
            logger.LogInformation("the installed copy came from {Source}", origin.Server ? UpdateSources.HostOf(origin.Url) : "the releases of the project");
        }

        return origin;
    }

    // The servers of the configs of a user that hand out the releases.
    private static async Task<IReadOnlyList<UpdateServer>> UpdateServersAsync(BrokerScope scope, CancellationToken ct)
    {
        var offers = new List<(string Config, ServerOffer Offer, string? Text)>();
        foreach (var name in await scope.ConfigRepo.ListAsync(ct).ConfigureAwait(false))
        {
            var text = await scope.ConfigRepo.ReadTextAsync(name, ct).ConfigureAwait(false);
            offers.Add((name, await scope.Offers.OfferAsync(name, text, ct).ConfigureAwait(false), text));
        }

        return UpdateSources.Servers(offers);
    }

    // Records an unsuccessful source check.
    private void NoteUpdateFailure(UpdateRoute route, Exception? error)
    {
        var key = UpdateSources.FaultKey(route, false, error);
        var host = key == UpdateSources.GoneKey ? route.Gone : route.Host;
        if (error is not null)
        {
            logger.LogWarning(error, "the update source {Host}: {Failure}", host, key);
        }
        else
        {
            logger.LogWarning("the update source {Host}: {Failure}", host, key);
        }
    }

    // The source that handed the setup of a version to the window is recorded before the setup runs.
    private async Task HandOverAsync(string version, CancellationToken ct)
    {
        var route = updateState.Latest?.Route;
        if (route is null || version.Length == 0)
        {
            return;
        }

        var settings = await settingsStore.LoadAsync(ct).ConfigureAwait(false);
        await settingsStore.SetOriginAsync(settings.UpdateOrigin, route.Handed(version), ct).ConfigureAwait(false);
    }

    // Checks for an update silently off the command path.
    private async Task CheckDetachedAsync(BrokerScope scope, CancellationToken ct)
    {
        try
        {
            await _updateChecks.RunAsync(
                0,
                () => CheckUpdateCoreAsync(true, scope, UpdateCheckSchedule.WindowMaxAge, ct),
                ct,
                wait: true).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "the background update check failed");
        }
    }

    // Records the setup download phase and percent reported by the UI process that owns the byte-pump; it rides
    // the snapshot so the tray and every window share one update state. A phase transition or a percent change is
    // broadcast at once, since no periodic pump runs during an app self-update and the tray menu reads the shared
    // percent (#17). The "failed" phase latches the download-failed flag for the tray warning.
    private async Task<IpcAck> ReportUpdateDownloadAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var phase = args.Count > 0 ? args[0] : "idle";
        var newPhase = phase switch
        {
            "downloading" => UpdateDownloadPhase.Downloading,
            "downloaded" => UpdateDownloadPhase.Downloaded,
            "installing" or "preparing" => UpdateDownloadPhase.Installing,
            _ => UpdateDownloadPhase.Idle,
        };
        var newFailed = phase == "failed";
        var percent = args.Count > 1 && int.TryParse(args[1], out var parsed) ? parsed : 0;
        var setupPath = args.Count > 2 ? args[2] : string.Empty;
        var version = args.Count > 3 ? args[3] : string.Empty;
        var installer = newPhase == UpdateDownloadPhase.Installing && args.Count > 4 && int.TryParse(args[4], out var pid) ? pid : 0;

        bool phaseChanged;
        bool percentChanged;
        bool hadCancel;
        lock (_updateStateGate)
        {
            if (updateState.CheckRunning && newPhase is UpdateDownloadPhase.Downloading or UpdateDownloadPhase.Installing)
            {
                var busy = IpcMessage.Key("Agent_UpdateOperationRunning");
                return new IpcAck(false, busy) { UpdateCheckAfter = updateState.CheckCompleted };
            }

            var starting = newPhase is UpdateDownloadPhase.Downloading or UpdateDownloadPhase.Installing
                && updateState.DownloadPhase != newPhase;
            if (starting && (_updateOfferRevision != _updateSelectionRevision
                || newPhase == UpdateDownloadPhase.Installing && !updateState.ReadyFor(version))
                || newPhase is UpdateDownloadPhase.Downloading or UpdateDownloadPhase.Installing
                && updateState.Latest is { } current && !string.Equals(version, current.Version, StringComparison.Ordinal))
            {
                return new IpcAck(false, IpcMessage.Key("Agent_UpdateOfferChanged"));
            }

            hadCancel = updateState.CancelRequested;
            phaseChanged = updateState.DownloadPhase != newPhase || updateState.DownloadFailed != newFailed;
            percentChanged = updateState.DownloadPercent != percent;
            updateState.DownloadPhase = newPhase;
            updateState.DownloadFailed = newFailed;
            updateState.DownloadPercent = percent;
            updateState.DownloadedSetupPath = setupPath;
            updateState.DownloadedVersion = version;
            updateState.InstallerPid = installer;
            // Clear a pending cancel only on a phase transition (a fresh start drops a stale one, a stop consumes
            // it); a per-percent tick must not clear it, so a cancel set mid-download survives until the byte-pump
            // sees it (#17).
            if (phaseChanged)
            {
                updateState.CancelRequested = false;
            }
        }

        if (phaseChanged || percentChanged || hadCancel)
        {
            await BroadcastIfChangedAsync(ct);
        }

        if (newPhase == UpdateDownloadPhase.Downloaded && phaseChanged)
        {
            await HandOverAsync(version, ct).ConfigureAwait(false);
        }

        if (newPhase == UpdateDownloadPhase.Installing)
        {
            _ = WatchInstallerAsync(installer);
        }

        return new IpcAck(true, "ok");
    }

    // Holds the install until its setup ends, then offers the downloaded update again if this agent is still here.
    private async Task WatchInstallerAsync(int pid)
    {
        try
        {
            if (pid > 0)
            {
                using var setup = System.Diagnostics.Process.GetProcessById(pid);
                await setup.WaitForExitAsync().ConfigureAwait(false);
            }
            else
            {
                await Task.Delay(_installHold).ConfigureAwait(false);
            }
        }
        catch (ArgumentException)
        {
            // The setup has already ended.
        }
        catch (Exception ex) when (ex is InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogWarning(ex, "cannot follow the update setup {Pid}; the install is held for {Minutes} min", pid, (int)_installHold.TotalMinutes);
            await Task.Delay(_installHold).ConfigureAwait(false);
        }

        if (!EndInstall(pid))
        {
            return;
        }

        logger.LogInformation("the update setup {Pid} ended and the agent was not replaced; the downloaded update can be installed again", pid);
        await BroadcastIfChangedAsync(CancellationToken.None).ConfigureAwait(false);
    }

    // Returns an install to Downloaded under the update gate.
    private bool EndInstall(int pid)
    {
        lock (_updateStateGate)
        {
            return updateState.EndInstall(pid);
        }
    }

    // Flags a cancel on a running download so it rides the next snapshot; the UI that owns the byte-pump aborts
    // it. Ignored when no download is in flight, so a stale request cannot cancel a later download.
    private async Task<IpcAck> CancelUpdateDownloadAsync(CancellationToken ct)
    {
        var flagged = false;
        lock (_updateStateGate)
        {
            if (updateState.DownloadPhase == UpdateDownloadPhase.Downloading)
            {
                updateState.CancelRequested = true;
                flagged = true;
            }
        }

        if (flagged)
        {
            await BroadcastIfChangedAsync(ct);
        }

        return new IpcAck(true, "ok");
    }

    private async Task<IpcAck> DownloadGeoAsync(CancellationToken ct)
    {
        await _geoDownloadGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await DownloadGeoSourcesAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            _geoDownloadGate.Release();
        }
    }

    private async Task<IpcAck> DownloadGeoSourcesAsync(CancellationToken ct)
    {
        var activeStore = store;
        await GeoDefaults.SeedAsync(activeStore, geoFiles, logger, ct).ConfigureAwait(false);

        var sources = await activeStore.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        if (sources.Count == 0)
        {
            return new IpcAck(true, IpcMessage.Key("Agent_NoSourcesToDownload"));
        }

        // Mark every source in-flight so each status snapshot carries per-source download percent: the
        // installer's bootstrapper reads those snapshots to drive a real progress bar instead of an
        // indeterminate spinner. Download concurrently (like "Обновить все") so the aggregate climbs
        // smoothly and the whole step takes the time of the slowest source, not the sum.
        foreach (var source in sources)
        {
            _updating[source.Name] = default;
        }

        var failed = new System.Collections.Concurrent.ConcurrentBag<string>();
        var progress = CreateGeoProgressPublisher();
        using var stopProgress = new CancellationTokenSource();
        var reporting = progress.RunAsync(stopProgress.Token);
        progress.Notify();
        try
        {
            var downloads = sources.Select(async source =>
            {
                try
                {
                    var reporter = new SourceProgress(_updating, source.Name, progress);
                    await geoFileUpdater.UpdateAsync(source, reporter, ct).ConfigureAwait(false);
                    _lastError.TryRemove(source.Name, out _);
                }
                catch (OperationCanceledException) when (ct.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    failed.Add(source.Name);
                    _lastError[source.Name] = ShortError(ex);
                    logger.LogWarning(ex, "the rule database {Name} could not be downloaded; the rules stay as they are", source.Name);
                }

                // Completes the source's contribution to installer progress.
                var volume = _updating[source.Name].Download;
                _updating[source.Name] = (volume with { Percent = 100 }, true);
                await progress.PublishAsync().ConfigureAwait(false);
            });
            await Task.WhenAll(downloads).ConfigureAwait(false);

            stopProgress.Cancel();
            await reporting.ConfigureAwait(false);

            try
            {
                await RematerializeAllUsersAsync(ct).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "the databases were downloaded but the routing lists could not be rebuilt from them; the previous rules stay in force");
                return new IpcAck(false, IpcMessage.Key("Agent_ListsDownloadedProcessFailed", ex.Message));
            }
        }
        finally
        {
            foreach (var source in sources)
            {
                _updating.TryRemove(source.Name, out _);
            }

            stopProgress.Cancel();
            await reporting.ConfigureAwait(false);
            await progress.PublishAsync().ConfigureAwait(false);
        }

        return failed.IsEmpty
            ? new IpcAck(true, IpcMessage.Key("Agent_ListsDownloaded", sources.Count))
            : new IpcAck(false, IpcMessage.Key("Agent_ListsDownloadedPartial", sources.Count - failed.Count, sources.Count, string.Join(", ", failed)));
    }

    // Says what the running tunnels of the asking user show right now.
    private IpcAck LookAtLink()
    {
        return activeScope.IsOwnedBy(CurrentScope.UserRoot, CurrentScope.Sid) ? checks.LookAtLink() : new IpcAck(true, string.Empty);
    }

    private async Task<string> BuildJsonAsync(
        BrokerScope scope,
        bool trayOnly,
        CancellationToken ct)
    {
        if (trayOnly)
        {
            var status = await BuildTrayStatusAsync(scope, ct).ConfigureAwait(false);
            var message = new { Type = IpcContract.SnapshotType, Snapshot = status };
            return JsonSerializer.Serialize(message, IpcJson.Options);
        }

        var snapshot = await BuildSnapshotAsync(scope, ct).ConfigureAwait(false);
        var envelope = new IpcEnvelope(IpcContract.SnapshotType, snapshot);
        return JsonSerializer.Serialize(envelope, IpcJson.Options);
    }

    private (UpdateOrigin Origin, UpdateRoute Route, UpdateInfo? Offer) CurrentUpdate(
        AppSettings settings,
        IReadOnlyList<UpdateServer> servers)
    {
        var version = Version();
        var origin = UpdateSources.Settle(settings.UpdateOrigin, settings.UpdateHanded, version).Origin;
        var route = settings.UpdateChannel == UpdateChannels.Test
            ? TestUpdateFeed.Route(settings.TestUpdateUrl)
            : UpdateSources.Pick(settings.UpdateUrl, origin, settings.UpdateSource, servers);
        var offer = updateState.Latest is { } held && held.MatchesSelection(route, settings.UpdateChannel)
            && Volatile.Read(ref _updateOfferRevision) == Volatile.Read(ref _updateSelectionRevision) ? held : null;
        return (origin, route, offer);
    }

    private async Task<TrayStatus> BuildTrayStatusAsync(BrokerScope scope, CancellationToken ct)
    {
        var owned = activeScope.IsOwnedBy(scope.UserRoot, scope.Sid);
        var selected = await scope.Store.GetSettingAsync(AgentControl.SelectedTargetKey, ct).ConfigureAwait(false);
        var states = await scope.Store.ListTunnelStatesAsync(ct).ConfigureAwait(false);
        var bound = owned ? BoundTarget : null;
        var status = owned && control.HoldingWithdrawal ? ConnectionStatus.Connecting
            : states.FirstOrDefault(state => state.Name == bound)?.Status ?? ConnectionStatus.Disconnected;
        var settings = await settingsStore.LoadAsync(ct).ConfigureAwait(false);
        var servers = updateState.Latest is null || settings.UpdateChannel == UpdateChannels.Test
            ? [] : await UpdateServersAsync(scope, ct).ConfigureAwait(false);
        var (_, _, update) = CurrentUpdate(settings, servers);
        var downloaded = update is not null && updateState.ReadyFor(update.Version);
        var active = owned && control.Running;
        var failure = active ? control.DnsFailure : null;
        var tick = Volatile.Read(ref _geoUpdatedTick);
        var tray = new TrayStatus
        {
            BoundStatus = status,
            Active = active,
            SelectedTarget = selected,
            BoundTarget = bound,
            ConnectFailed = owned && control.ConnectFailed,
            DisconnectFailed = owned && control.DisconnectFailed,
            ShowNotifications = settings.ShowNotifications,
            UpdateUrl = settings.EffectiveUpdateUrl,
            UpdateAvailable = update?.Available ?? false,
            UpdateVersion = update?.Version ?? string.Empty,
            UpdateDownloaded = downloaded,
            UpdateInstalling = downloaded && updateState.DownloadPhase == UpdateDownloadPhase.Installing,
            UpdateDownloading = updateState.DownloadPhase == UpdateDownloadPhase.Downloading,
            UpdateDownloadPercent = updateState.DownloadPercent,
            UpdateDownloadFailed = updateState.DownloadFailed,
            UpdateChecking = updateState.Checking,
            UpdateCheckFailed = updateState.CheckFailed,
            GeoUpdatedTick = tick,
            DnsUnreachable = failure is not null,
            DnsFailureReason = failure?.Reason,
            DnsConflictProcess = failure?.Process,
        };
        return await DescribeTrayAsync(tray, scope, states, ct).ConfigureAwait(false);
    }

    protected virtual Task<TrayStatus> DescribeTrayAsync(
        TrayStatus tray,
        BrokerScope scope,
        IReadOnlyList<TunnelState> states,
        CancellationToken ct) => Task.FromResult(tray);

    private async Task<StatusSnapshot> BuildSnapshotAsync(BrokerScope scope, CancellationToken ct)
    {
        var store = scope.Store;
        var configRepo = scope.ConfigRepo;
        var states = await store.ListTunnelStatesAsync(ct);

        // The live connection view belongs to the tunnel owner; other users see their own idle library.
        var owned = activeScope.IsOwnedBy(scope.UserRoot, scope.Sid);
        var selectedTarget = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct) ?? string.Empty;
        var selectedRouting = await ConfigRouting.CurrentListAsync(store, ct).ConfigureAwait(false);
        var boundTarget = owned ? BoundTarget : null;
        var limit = owned ? await ServerListsOnly.FirstAsync(store, RunningMembers(), ct).ConfigureAwait(false) : null;
        var foundApps = await AppFinds.ReadAsync(store, ct).ConfigureAwait(false);

        // Derive each config's status from the bound tunnel's state alone.
        var boundState = boundTarget is not null ? states.FirstOrDefault(s => s.Name == boundTarget) : null;
        var boundConfig = boundState?.Name;
        var boundStatus = owned && control.HoldingWithdrawal ? ConnectionStatus.Connecting
            : boundState?.Status ?? ConnectionStatus.Disconnected;
        var activeVpnNode = boundStatus == ConnectionStatus.Connected ? control.ActiveVpnNodeFor(boundTarget) : null;

        // Keepalive view of the running tunnel: how long ago its peer last answered.
        var handshakeAge = boundState is not null ? control.HandshakeAge : -1;
        var link = boundState is not null ? control.Link : LinkReading.Empty;
        var now = boundState is not null ? control.Now : LinkNow.Unknown;

        var catalog = TransportProxyCatalog.For(store);
        var (proxyState, transportProxies) = await catalog.ReadSnapshotAsync(ct).ConfigureAwait(false);
        var configs = new List<ConfigEntry>();
        // Computed at most once per snapshot, and only for a config that has no saved exclusions.
        var defaultExclusions = default(string);
        var members = new Dictionary<string, SubscriptionMember>(StringComparer.Ordinal);
        foreach (var member in await store.ListSubscriptionMembersAsync(null, ct))
        {
            members[member.ConfigName] = member;
        }

        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var stale = subscriptions.Where(item => item.Stale)
            .ToDictionary(item => item.Name, item => item.Offered, StringComparer.Ordinal);
        var offered = new List<(string Config, ServerOffer Offer, string? Text)>();
        foreach (var name in await configRepo.ListAsync(ct))
        {
            var configText = await configRepo.ReadTextAsync(name, ct);
            var geoSettings = await store.GetTunnelGeoAsync(name, ct);
            var transport = await store.GetConfigTransportAsync(name, ct);
            var configDns = await store.GetConfigDnsAsync(name, ct);
            var configEx = await store.GetConfigExclusionsAsync(name, ct);
            // No row -> show the runtime default LAN bypass; saving freezes it.
            var exclusions = configEx?.Exclusions ?? (defaultExclusions ??= string.Join('\n', routes.DefaultExclusionEntries()));
            var status = boundState is not null && string.Equals(name, boundConfig, StringComparison.Ordinal)
                ? DisplayStatus(boundState.Status)
                : ConnectionStatus.Idle;
            var rules = geoSettings is not null ? geoSettings.Rules.Select(GeoConfigurator.Format).ToList() : [];
            var bound = string.Equals(name, boundConfig, StringComparison.Ordinal);
            var handshake = bound ? handshakeAge : -1;
            var reading = bound ? link : LinkReading.Empty;
            var shown = bound ? now : LinkNow.Unknown;
            var member = members.GetValueOrDefault(name);
            var offer = await scope.Offers.OfferAsync(name, configText, ct).ConfigureAwait(false);
            var profileSettings = ClientProfileSettings.Resolve(name, configText, transport, configDns, offer);
            transport = profileSettings.Transport;
            configDns = profileSettings.Dns;
            var vpnDns = VpnDns.Showing(configDns, offer.Dns(), WgConfigEditor.GetDns(configText), PrivateNetworks.Beside(routes.LocalSubnets()));
            offered.Add((name, offer, configText));
            var offeredSubscription = member is null ? null : offer.Subscription();
            var runningTransport = IsRunningMember(name)
                ? await RunningTransportState.ReadAsync(store, name, serviceManager, logger, ct).ConfigureAwait(false) : null;
            var proxy = proxyState.Selections.SingleOrDefault(one => one.Config == name)
                ?? new TransportProxySelection(name, null, Enabled: false, UserChosen: false);
            var staleRevision = member is null ? null : stale.GetValueOrDefault(member.Subscription);
            var serverFakeDns = ServerRoutePlan.SupportsFakeDns(offer.Routes);
            var policy = ConfigPolicy.From(offer);
            var serverRouteRevision = ServerRoutePlan.Revision(offer.Routes);
            var vpnCatalogVersion = ServerOfferStore.VpnCatalogVersion(scope.Store, name);
            configs.Add(new ConfigEntry(name, ReadEndpoint(configText), geoSettings?.GeoSplit ?? false, status, rules, transport?.UseWebSocket ?? false, configDns?.Servers ?? string.Empty, exclusions, transport?.Mtu ?? 0, Ipv6Plan.Enabled(transport, configText), handshake, reading.RxBitsPerSecond, reading.TxBitsPerSecond, reading.HandshakesPerMinute, shown.LossPercent, shown.RttMs, member?.Subscription ?? string.Empty, member is { Present: false }, WgConfigEditor.GetMtu(configText), transport?.MtuMode ?? MtuMode.Auto, MtuPlan.ResolveForLearnedLink(transport, configText), transport?.UseRouter ?? true, transport?.AllowInbound ?? false, transport?.InboundNetwork ?? false, string.Join(", ", WgConfigEditor.GetAddresses(configText)), WsEndpoint.Of(configText, offer, transport)?.Display() ?? string.Empty, transport?.UseRouting ?? true, transport?.WebSocketHost ?? string.Empty, transport?.WebSocketPort ?? 0, WsEndpoint.SourceOf(configText, offer) == WsSource.Settings, staleRevision is not null, reading.Churning, shown.LossStreak, transport?.AllowSignal ?? true, offer.SignalAllowed, transport?.HoldTraffic ?? true, configDns?.VpnMode ?? VpnDnsMode.Default, configDns?.VpnServers ?? string.Empty, vpnDns.Shown, vpnDns.Network, vpnDns.Server, vpnDns.Default, vpnDns.DefaultNetwork, offer.PresetsOnly, offer.Ours, offeredSubscription?.Fault ?? string.Empty, offeredSubscription?.Detail ?? string.Empty, proxy.Reference, proxy.UserChosen, runningTransport, proxy.Enabled,
                ServicesPort: transport?.ServicesPort ?? 0, DefaultServicesPort: offer.ServicesPort() > 0 ? offer.ServicesPort() : ConfigServices.Port(configText), Ipv6Mode: Ipv6Modes.Of(transport), Ipv6Available: Ipv6Plan.Available(configText),
                TransportProxyAutomatic: proxy.Automatic, IsXray: XrayClientProfile.IsConfig(configText), LockedSettings: profileSettings.Locked, TransportProxyPlan: TransportProxyCatalog.ReadFailoverPlan(proxyState, proxy, configText), SubscriptionOfferedRevision: staleRevision, XrayTun: transport?.XrayTun, ServerFakeDns: serverFakeDns,
                ServerRouteRevision: serverRouteRevision, Policy: policy,
                ActiveVpnNode: bound ? activeVpnNode : null, VpnCatalogVersion: vpnCatalogVersion));
        }

        var routingLists = new List<RoutingListEntry>();
        foreach (var summary in await store.ListRoutingListSummariesAsync(ct))
        {
            routingLists.Add(new RoutingListEntry(summary.Id, summary.Name, summary.RuleCount, summary.RouteCount,
                summary.DomainCount, summary.ProxyRuleCount, summary.DirectRuleCount, summary.BlockRuleCount,
                summary.AllUdp, summary.UseGlobalProxy, summary.Source, summary.HasUpdate, summary.ReadOnly));
        }

        var settings = await settingsStore.LoadAsync(ct);

        var geoFiles = (await store.ListGeoFilesAsync(ct)).ToDictionary(f => f.Name, StringComparer.Ordinal);
        var sources = new List<SourceEntry>();
        foreach (var source in await store.ListGeoSourcesAsync(ct))
        {
            geoFiles.TryGetValue(source.Name, out var meta);
            var updated = meta is null
                ? null
                : meta.UpdatedAt.ToLocalTime().ToString("yyyy-MM-dd HH:mm", System.Globalization.CultureInfo.InvariantCulture);
            var updating = _updating.TryGetValue(source.Name, out var progress);
            var updateAvailable = meta?.UpdateAvailable ?? false;
            var error = updating && !progress.Finished ? null : _lastError.GetValueOrDefault(source.Name);
            var volume = progress.Download;
            sources.Add(new SourceEntry(source.Name, source.Kind, source.Url, updated, meta?.CategoryCount ?? 0, updating, volume.Percent, updateAvailable, error, volume.Read, volume.Total));
        }

        var updateServers = UpdateSources.Servers(offered);
        var (updateOrigin, updateRoute, update, updateCheckCompleted, downloadedForCurrent, installing) = ReadUpdate();
        var updateFault = _updateFault.For(updateRoute, settings.UpdateChannel);

        (UpdateOrigin Origin, UpdateRoute Route, UpdateInfo? Offer, long Completed, bool Downloaded, bool Installing) ReadUpdate()
        {
            lock (_updateStateGate)
            {
                var (origin, route, offer) = CurrentUpdate(settings, updateServers);
                var downloaded = offer is not null && updateState.ReadyFor(offer.Version);
                var runningInstaller = downloaded && updateState.DownloadPhase == UpdateDownloadPhase.Installing;
                return (origin, route, offer, updateState.CheckCompleted, downloaded, runningInstaller);
            }
        }
        var connectFailed = owned && control.ConnectFailed;
        var disconnectFailed = owned && control.DisconnectFailed;
        var dnsFailure = owned && control.Running ? control.DnsFailure : null;
        var retryPath = owned ? control.RetryPath : null;
        var protection = owned ? control.ProtectionFor(boundTarget) : null;
        var version = Version();
        var describedConfigs = await ConfigurationUpdates.DescribeAsync(store, configs, ct).ConfigureAwait(false);
        var running = owned && control.Running;
        var restart = owned && control.RestartRequired;
        var snapshot = new StatusSnapshot(version, boundTarget, describedConfigs, routingLists, running, boundStatus, restart, selectedTarget, selectedRouting, sources,
            settings.EffectiveUpdateUrl,
            update?.Available ?? false,
            update?.Version ?? string.Empty,
            update?.SetupUrl ?? string.Empty,
            update?.Description ?? string.Empty,
            settings.GeoAutoCheck,
            settings.GeoCheckIntervalHours,
            settings.GeoCacheValidityHours,
            connectFailed,
            AppSettings.EngineVersion,
            settings.TunnelAllUdp,
            settings.LogLevel,
            settings.RouteLog,
            connectFailed ? control.ConnectFailReason.ToString() : string.Empty,
            connectFailed ? (control.ConnectFailDetail ?? string.Empty) : string.Empty,
            owned ? control.RetryAttempt : 0,
            settings.SurviveReboot,
            settings.PeriodicReconnect,
            settings.PeriodicReconnectIntervalSeconds,
            settings.RouteTtlSeconds,
            settings.ShowNotifications,
            settings.AllowPrerelease,
            update?.Sha256 ?? string.Empty,
            updateState.DownloadPhase == UpdateDownloadPhase.Downloading,
            downloadedForCurrent,
            updateState.DownloadPercent,
            downloadedForCurrent ? updateState.DownloadedSetupPath : string.Empty,
            disconnectFailed,
            disconnectFailed ? (control.DisconnectFailDetail ?? string.Empty) : string.Empty,
            updateState.DownloadFailed,
            updateState.CancelRequested,
            updateState.Checking,
            updateState.CheckFailed,
            Volatile.Read(ref _geoUpdatedTick),
            AppSettings.BuildTarget,
            UpdateInstalling: installing,
            ProxyEnabled: settings.ProxyEnabled,
            ProxySocksPort: settings.ProxySocksPort,
            ProxyHttpPort: settings.ProxyHttpPort,
            ProxyAnonymous: settings.ProxyAnonymous,
            ProxyCredentials: settings.ProxyCredentials,
            ProxyRunning: proxy.Running,
            ProxyError: proxy.Error,
            ProxyAddresses: proxy.Addresses,
            ProxyClients: ProxyClientNames.Describe(proxy.Peers()),
            DnsUnreachable: dnsFailure is not null,
            DnsFailureReason: dnsFailure?.Reason,
            DnsConflictProcess: dnsFailure?.Process,
            RetryPathIssue: retryPath is { Failures: >= DialPathProbe.FailedAttempts } ? retryPath.Issue : DialPathIssue.None,
            RetryPathTarget: retryPath?.Target,
            ProtectionIssue: protection?.Issue ?? ProtectionIssue.None,
            ProtectionProduct: protection?.Product,
            ProtectionTarget: protection?.Target,
            NameTransport: owned && control.Running ? inspector.NameTransport : string.Empty,
            SystemNames: owned && control.Running ? inspector.SystemNames : string.Empty,
            ShareMode: settings.ShareMode,
            ShareEthernet: settings.ShareEthernet,
            HotspotSupported: hotspot.Supported,
            HotspotReason: hotspot.Reason,
            HotspotRunning: hotspot.Running,
            HotspotError: hotspot.Error,
            HotspotSsid: settings.HotspotSsid,
            HotspotPassword: settings.HotspotPassword,
            HotspotBand: settings.HotspotBand,
            HotspotBandActual: hotspot.BandActual,
            HotspotClients: hotspot.Clients,
            HotspotMaxClients: hotspot.MaxClients,
            SubscriptionAutoRefresh: settings.SubscriptionAutoRefresh,
            SubscriptionRefreshIntervalHours: settings.SubscriptionRefreshIntervalHours,
            MultiServer: settings.MultiServer,
            DnsTransport: settings.DnsTransport,
            LocalDoh: settings.LocalDoh,
            OtherVpn: settings.OtherVpn ? "on" : "off",
            UpdateSetupAsset: update?.Asset,
            ReconnectAlways: true,
            ServerListsOf: limit?.Config ?? string.Empty,
            ServerLists: limit?.Lists,
            FoundApps: foundApps,
            UpdateChannel: settings.UpdateChannel,
            ReleaseChannel: AppSettings.ReleaseChannel,
            UpdateSources: settings.UpdateUrl.Length > 0 && settings.UpdateChannel != UpdateChannels.Test
                ? UpdateSources.Entries(settings.UpdateUrl, updateOrigin, updateServers)
                : null,
            UpdateSource: updateRoute.Key,
            UpdateSourceError: updateFault.Text,
            UpdateSourceErrorSince: updateFault.Since,
            UpdateSetupPin: update?.Route?.Pin ?? string.Empty,
            TransportProxies: transportProxies,
            TestUpdateAvailable: settings.TestUpdateAvailable,
            TestUpdateUrl: settings.TestUpdateAvailable ? settings.TestUpdateUrl : string.Empty);
        var described = Describe(snapshot, scope, states, settings);
        var probeTarget = described.MultiServer ? described.SelectedTarget : running ? boundTarget : selectedTarget;
        var probeConfig = probeTarget ?? string.Empty;
        var probeOffer = offered.Find(entry => entry.Config == probeConfig).Offer ?? ServerOffer.None;
        var probe = ProbeOffer.From(probeConfig, probeOffer);
        var stamp = SubscriptionStamp.Compute(subscriptions, members.Values);
        return described with
        {
            ProbeOffer = probe,
            UpdateCheckCompleted = updateCheckCompleted,
            SupportsLogFollow = true,
            SupportsXray = XrayProcess.Available,
            SubscriptionStamp = stamp,
        };
    }

    /// <summary>
    /// The finished snapshot, as the supervisor driving the machine sees it. One that keeps a single tunnel adds
    /// nothing to it.
    /// </summary>
    protected virtual StatusSnapshot Describe(
        StatusSnapshot snapshot,
        BrokerScope scope,
        IReadOnlyList<TunnelState> states,
        AppSettings settings)
    {
        return snapshot;
    }

    protected static string DisplayStatus(string profileStatus)
    {
        return profileStatus switch
        {
            "connected" => ConnectionStatus.Connected,
            "connecting" => ConnectionStatus.Connecting,
            "disconnecting" => ConnectionStatus.Disconnecting,
            _ => ConnectionStatus.Idle,
        };
    }

    // Extract Endpoint from a config's wg-quick text.
    private static string ReadEndpoint(string config)
    {
        if (XrayClientProfile.TryEndpoint(config, out var uri))
        {
            return uri.Authority;
        }

        foreach (var line in config.Split('\n'))
        {
            var trimmed = line.Trim();
            if (trimmed.StartsWith("Endpoint", StringComparison.OrdinalIgnoreCase))
            {
                return trimmed[(trimmed.IndexOf('=') + 1)..].Trim();
            }
        }

        return string.Empty;
    }

    private static string Version()
    {
        return typeof(AgentStatusBroker).Assembly.GetName().Version?.ToString() ?? "0";
    }
}
