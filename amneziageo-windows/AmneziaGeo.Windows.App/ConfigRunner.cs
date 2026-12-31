using System.Diagnostics;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Runs the selected config and re-runs on each change.
/// </summary>
internal sealed partial class ConfigRunner(
    ServiceManager serviceManager,
    UapiClient uapi,
    NetworkReconciler reconciler,
    SettingsStore settingsStore,
    AgentControl control,
    ActiveTunnelScope activeScope,
    TunnelDutyRoster roster,
    GeoConfigurator geo,
    AgentStatusBroker broker,
    RouteManager routes,
    SessionBook sessions,
    DnsConfigurator dns,
    ILogger<WindowsFirewall> guardLogger,
    ILogger<ConfigRunner> logger)
{
    private IStateStore store => activeScope.Store;
    private ConfigRepository configRepo => activeScope.ConfigRepo;

    private static readonly TimeSpan _livenessPoll = TimeSpan.FromSeconds(5);

    // No-handshake/no-rx window: data-driven unreachable signal.
    private static readonly TimeSpan _noResponseWindow = TimeSpan.FromSeconds(12);

    // How often the tunnel process is asked about the server during an attempt.
    private static readonly TimeSpan _statusPoll = TimeSpan.FromMilliseconds(250);
    private static readonly TimeSpan _serviceStatusRetry = TimeSpan.FromSeconds(1);
    private const int WintunQuickRetryLimit = 2;
    private static readonly TimeSpan _proxyAttemptTime = TimeSpan.FromSeconds(20);
    private static readonly TimeSpan _proxyCycleTime = TimeSpan.FromSeconds(70);

    private static readonly TimeSpan _networkLook = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _networkLookLimit = TimeSpan.FromSeconds(16);

    // Stop budget before the tunnel process is killed outright.
    private static readonly TimeSpan _stopTimeout = TimeSpan.FromSeconds(15);

    // Interval between re-issued stop requests.
    private static readonly TimeSpan _stopRetry = TimeSpan.FromSeconds(1);

    // How long the agent waits for the tunnel process to take down what its session changed.
    private static readonly TimeSpan _cleanupWait = TimeSpan.FromSeconds(10);

    private TunnelDuties _duties = TunnelDuties.Sole;
    private string _config = string.Empty;
    private bool _isXray;
    private AppSettings _settings = new();

    // Liveness tracking. -1 forces the first poll after (re)connect to seed the baseline rather than count as
    // progress.
    private long _lastRxBytes = -1;
    private long _lastTxBytes = -1;

    // Polls in a row the tunnel's counters could not be read on, and whether the last restart was asked for by a
    // tunnel service that stopped rather than by the ladder.
    private int _unreadable;
    private bool _serviceLost;
    private const int UnreadableLimit = 3;

    // The ladder a link that has stopped carrying is repaired by. The rungs below the reconnect leave the
    // session, its routes, its DNS and its firewall standing, so a NAT that dropped the mapping or a server that
    // moved costs a second instead of a full bring-up.
    private static readonly RecoveryStep[] _ladder = [RecoveryStep.Rebind, RecoveryStep.Resolve, RecoveryStep.Restart];
    private LinkRecovery _recovery = new(_ladder);

    // Whether the tunnel is taken down by the user alone, and whether it stands held while it carries nothing.
    private readonly LeakHold _hold = new();
    private readonly ProxyRecovery _proxyRecovery = new();

    // Launches that failed in a row. A busy machine misses the window once or twice; one that keeps missing it
    // has something wrong with the tunnel process itself, and the user hears that instead of dialling forever.
    private int _launchStreak;
    private const int LaunchStreakLimit = 5;

    // The member whose tunnel service an attempt started and no teardown has removed since.
    private string _launched = string.Empty;

    // The service manager's own start deadline; the service is still coming up when it elapses.
    private const int ScStartTimeout = 1053;

    // Throughput and handshake rate of the running tunnel, and the journal line that keeps their history.
    private readonly LinkMeter _meter = new();
    private static readonly TimeSpan _linkLogInterval = TimeSpan.FromSeconds(60);
    private DateTimeOffset _linkLoggedAt;
    private bool _churnLogged;

    // Echoes inside the tunnel: the only thing that says what it loses, the peer counters keeping no trace of a
    // packet that never arrived.
    private LinkLossProbe? _loss;

    // The addresses of the bases of rules and updates, kept while the tunnel carries, and whether the journal has
    // been told where the link broke since it last carried.
    private IReadOnlyList<IPEndPoint> _bases = [];
    private bool _causeTold;

    // The listener the server of the session takes the tunnel down through.
    private CancellationTokenSource? _signalRun;
    private readonly object _signalGate = new();
    private ServerOffers? _connectedOffers;
    private Action<string>? _received;
    private SignalPlace? _listening;

    /// <summary>
    /// Runs sessions per target change.
    /// </summary>
    public async Task RunAsync(
        string initial,
        CancellationToken ct,
        TunnelDuties? assigned = null)
    {
        _duties = assigned ?? TunnelDuties.Sole;
        try
        {
            await SuperviseAsync(initial, ct).ConfigureAwait(false);
        }
        finally
        {
            try
            {
                await LeaveAsync().ConfigureAwait(false);
            }
            finally
            {
                EndHandoff();
                ReleaseServiceHold();
            }
        }
    }

    // Takes down the tunnel the supervisor leaves standing as it ends.
    private async Task LeaveAsync()
    {
        var member = _launched;
        if (member.Length == 0)
        {
            return;
        }

        logger.LogInformation("{Member}: its supervisor ended with the tunnel service still in place, so the tunnel is taken down", member);
        try
        {
            if (control.Running)
            {
                Stop(member);
                await SetStateAsync("disconnected").ConfigureAwait(false);
                return;
            }

            await SetStateAsync("disconnecting").ConfigureAwait(false);
            await TeardownForDisconnectAsync(member).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Member}: the tunnel its supervisor left could not be taken down; it stays until the next connect or the next start of the agent removes it", member);
        }
    }

    // Runs a session, and another one after each change signal.
    private async Task SuperviseAsync(string initial, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            var changeToken = control.ChangeToken;
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, changeToken))
            {
                if (control.HoldingWithdrawal)
                {
                    await IdleAsync(linked.Token).ConfigureAwait(false);
                    continue;
                }

                var config = await ResolveAsync(initial, ct);
                _config = config;

                if (!control.Running)
                {
                    EndHandoff();
                    await TeardownForDisconnectAsync(config).ConfigureAwait(false);
                    ReleaseServiceHold();
                    await IdleAsync(linked.Token);
                    continue;
                }

                try
                {
                    await RunSessionAsync(config, linked.Token);
                }
                catch (OperationCanceledException)
                {
                    // Shutdown ends the supervisor; a change signal just re-runs the loop.
                    if (ct.IsCancellationRequested)
                    {
                        return;
                    }
                }
                catch (Exception ex)
                {
                    // Don't let a transient fault kill the supervisor.
                    logger.LogError(ex, "the tunnel session stopped with an error ({Reason}); the connection is torn down and dialled again", ex.Message);
                    Stop(config);
                    await SetStateAsync("disconnected");
                    await DelayAsync(_livenessPoll, linked.Token);
                }
            }
        }
    }

    private async Task<string> ResolveAsync(string initial, CancellationToken ct)
    {
        // Latch the running target so a new selection doesn't switch until reconnect; teardown follows the same
        // latch, otherwise a disconnect after a mid-session switch stops the service of the wrong config.
        var name = control.RunningTarget ?? control.Target ?? initial;
        if (control.Running && !string.IsNullOrEmpty(name) && broker.ConnectedOffers.Importing(name)
            || await configRepo.ExistsAsync(name, ct).ConfigureAwait(false))
        {
            return name;
        }

        // Broken binding: clear the dangling selection and idle.
        if (!string.IsNullOrEmpty(name))
        {
            await store.SetSettingAsync(AgentControl.SelectedTargetKey, string.Empty, ct);
            control.ClearTarget();
            logger.LogInformation("the selected configuration '{Config}' no longer exists; the selection is cleared and nothing will connect until you pick another one", name);
        }

        return string.Empty;
    }

    private static async Task IdleAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private WindowsFirewall? OpenRouteHold()
    {
        try
        {
            var interfaces = WindowsFirewall.DirectInterfaces();
            var local = routes.LocalSubnets();
            return WindowsFirewall.HoldServerRoutes(guardLogger, local, interfaces);
        }
        catch (NetworkInformationException ex)
        {
            logger.LogWarning(ex, "Cannot identify interfaces for pending VPN routes");
            return null;
        }
    }

    private async Task RunSessionAsync(string config, CancellationToken ct)
    {
        _settings = await settingsStore.LoadAsync(ct);

        if (string.IsNullOrEmpty(config))
        {
            await SetStateAsync("disconnected");

            // Fail the connect instead of perpetual "connecting…".
            if (control.Running)
            {
                control.FailConnect(ConnectFailureReason.NoTargetSelected, string.Empty);
            }

            await IdleAsync(ct);
            return;
        }

        var offers = broker.ConnectedOffers;
        using var routeHold = new ServerRouteHold(OpenRouteHold);
        var importing = offers.Importing(config);
        if (!routeHold.Ensure(importing) || !await offers.WaitForImportAsync(config, ct).ConfigureAwait(false))
        {
            await SetStateAsync("disconnected").ConfigureAwait(false);
            control.FailConnect(ConnectFailureReason.ServerRoutesUnavailable, string.Empty);
            return;
        }

        if (!await configRepo.ExistsAsync(config, ct).ConfigureAwait(false))
        {
            routeHold.Dispose();
            logger.LogError("configuration {Config} is no longer in the library; the connection cannot start until it is imported again", config);
            await SetStateAsync("disconnected");

            // Missing .conf: fail the connect.
            if (control.Running)
            {
                control.FailConnect(ConnectFailureReason.ConfigMissing, string.Empty);
            }

            await IdleAsync(ct);
            return;
        }

        var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);
        var required = await offers.NeedsRouteHoldAsync(config, text, ct).ConfigureAwait(false);
        if (!routeHold.Ensure(required))
        {
            await SetStateAsync("disconnected").ConfigureAwait(false);
            control.FailConnect(ConnectFailureReason.ServerRoutesUnavailable, string.Empty);
            return;
        }

        _isXray = XrayClientProfile.IsConfig(text);
        ReapForeignTunnels(roster.Standing(config));
        Stop(config);

        _launchStreak = 0;
        await SetStateAsync("connecting");
        _linkedPeer = null;
        _failedNode = null;
        _proxyRecovery.Connected(null);
        try
        {
            await broker.PrepareConnectedOfferAsync(config, text, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
        }
        catch (InvalidOperationException ex) when (ex.Message == OfferedRoutes.Unavailable)
        {
            logger.LogWarning(ex, "{Config}: server routes unavailable", config);
            await SetStateAsync("disconnected").ConfigureAwait(false);
            control.FailConnect(ConnectFailureReason.ServerRoutesUnavailable, string.Empty);
            return;
        }

        await ProjectRoutingAsync(config, ct).ConfigureAwait(false);
        var dialled = await ConnectWithRetryAsync(config, ct).ConfigureAwait(false);
        if (!dialled.Ok)
        {
            return;
        }

        routeHold.Dispose();
        config = dialled.Config;

        logger.LogInformation("connected through {Config}; traffic now follows the routing rules", config);
        sessions.Of(config).Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), config);
        await SetStateAsync("connected");

        _lastRxBytes = -1;
        _lastTxBytes = -1;
        _unreadable = 0;
        _recovery = new LinkRecovery(_ladder, _settings.DeadThresholdSeconds);
        _hold.Raised();
        _ = KeepBasesAsync(ct);
        if (!_isXray)
        {
            await MonitorPeerAsync(config, ct).ConfigureAwait(false);
        }

        try
        {
            while (!ct.IsCancellationRequested)
            {
                var changingNode = control.VpnNodeSwitch;
                var lost = await WaitForServiceAsync(config, changingNode, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    break;
                }

                if (control.Promotion.ReceiveDemotion(_sessionPid))
                {
                    _duties = TunnelDuties.None;
                    _staging = false;
                }

                var promoting = !lost && control.Promotion.Receive(_sessionPid)
                    && !changingNode.IsCompleted && control.CanCarry && roster.For(config).CarriesDefault;
                if (promoting)
                {
                    _duties = TunnelDuties.Sole;
                    _staging = false;
                }

                if (!lost && !await ProtectSessionAsync(config, promoting, ct).ConfigureAwait(false))
                {
                    logger.LogError("{Config}: the service could not confirm traffic protection", config);
                    lost = true;
                }

                if (lost)
                {
                    control.LostService();
                }
                else if (promoting)
                {
                    control.Promotion.Confirm(_sessionPid);
                }

                if (changingNode.IsCompleted)
                {
                    if (_hold.Active && _handoff is null)
                    {
                        _handoff = await HoldNodeSwitchAsync(config, ct).ConfigureAwait(false);
                        if (_handoff is null && serviceManager.QueryState(config) == "RUNNING")
                        {
                            await DelayAsync(_livenessPoll, ct).ConfigureAwait(false);
                            continue;
                        }
                    }

                    control.ResetVpnNodeSwitch();
                    await SetStateAsync(ConnectionStatus.Connecting).ConfigureAwait(false);
                    return;
                }

                var asked = lost ? RecoveryStep.Restart : Sample(config);
                if (lost)
                {
                    _serviceLost = true;
                }
                else if (_serviceLost)
                {
                    control.LostService();
                }

                if (_serviceLost && _serviceHold is not null)
                {
                    await PermitStandbyTransportsAsync(config, _serviceHold, ct).ConfigureAwait(false);
                }

                if (_isXray && !_serviceLost)
                {
                    await UpdateXrayHealthAsync(config, ct).ConfigureAwait(false);
                    continue;
                }

                if (!_serviceLost && !_recovery.Repairing && _hold.Carries())
                {
                    logger.LogInformation("{Config}: the tunnel carries again", config);
                    sessions.Of(config).Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), config);
                    await SetStateAsync("connected");
                }

                if (!_recovery.Repairing)
                {
                    _causeTold = false;
                }

                if (asked is not { } repair)
                {
                    continue;
                }

                if (!_causeTold)
                {
                    _causeTold = true;
                    _ = TellCauseAsync(config, ct);
                }

                if (!_serviceLost && _recovery.Stuck && _hold.Stalled())
                {
                    logger.LogWarning("{Config}: {Reason}, and the repairs did not bring it back; the leak guard keeps the tunnel up, so what the rules send through it does not leave directly, and the repairs go on",
                        config, _recovery.Reason);
                    sessions.Of(config).Dropped(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                    await ShowHeldAsync();
                }

                var switchProxy = await HasReserveProxyAsync(config, ct).ConfigureAwait(false);
                var gone = !switchProxy && repair != RecoveryStep.Restart && await FrontGoneAsync(config, ct).ConfigureAwait(false);
                var switchNode = !switchProxy && (repair == RecoveryStep.Restart || gone || _recovery.Stuck)
                    && await HasAlternativeAsync(config, ct).ConfigureAwait(false);
                if (repair != RecoveryStep.Restart && !gone && !switchNode && !switchProxy)
                {
                    await RepairAsync(config, repair, ct).ConfigureAwait(false);
                    continue;
                }

                if (!_serviceLost && (switchNode || switchProxy) && _hold.Active)
                {
                    _handoff = switchProxy
                        ? await HoldProxySwitchAsync(config, ct).ConfigureAwait(false)
                        : await HoldNodeSwitchAsync(config, ct).ConfigureAwait(false);
                    if (_handoff is null)
                    {
                        await RepairAsync(config, repair, ct).ConfigureAwait(false);
                        continue;
                    }
                }

                _failedNode = switchProxy ? null : _linkedPeer?.Id ?? LinkedVpn.Original;
                _proxyRecovery.Redial(switchProxy);
                StopLossProbe();
                _linkedPeer = null;

                if (switchProxy)
                {
                    logger.LogInformation("{Config}: the transport stopped carrying traffic, trying the remaining proxies", config);
                }
                else if (gone)
                {
                    logger.LogWarning("{Config}: {Reason}, and its server offers no websocket front any more; reconnecting now, without the websocket",
                        config, _recovery.Reason);
                }
                else if (_serviceLost)
                {
                    logger.LogWarning("{Config}: the tunnel service was lost, reconnecting",
                        config);
                }
                else
                {
                    logger.LogWarning("{Config}: {Reason}, and the repairs that keep the session standing did not bring it back; reconnecting now (attempt {Attempt})",
                        config, _recovery.Reason, _recovery.Attempt);
                }

                sessions.Of(config).Dropped(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds());
                _lastRxBytes = -1;
                _lastTxBytes = -1;
                await SetStateAsync("connecting");
                Stop(config);

                // A live config rename may have moved the config; re-resolve and re-project before re-dialing.
                var current = await ReresolveConfigAsync(config, ct);
                if (!string.Equals(current, config, StringComparison.Ordinal))
                {
                    logger.LogInformation("configuration {Old} was renamed to {New} while connected; reconnecting under the new name", config, current);
                    await ProjectRoutingAsync(current, ct);
                    config = current;
                }

                var redialled = await ConnectWithRetryAsync(config, ct).ConfigureAwait(false);
                if (!redialled.Ok)
                {
                    return;
                }

                config = redialled.Config;

                sessions.Of(config).Raised(DateTimeOffset.UtcNow.ToUnixTimeMilliseconds(), config);
                await SetStateAsync("connected");
                _lastRxBytes = -1;
                _lastTxBytes = -1;
                _hold.Raised();
                _ = KeepBasesAsync(ct);
                if (!_isXray)
                {
                    await MonitorPeerAsync(config, ct).ConfigureAwait(false);
                }

                // The session that follows is a new one: it is judged from the bottom of the ladder again.
                _recovery.Reset();
            }
        }
        finally
        {
            StopLossProbe();
            sessions.Of(config).Closed();

            // A user disconnect announces "disconnecting", then tears down and reports the outcome (clean, or a
            // stuck teardown kept as connected); a re-run (reconfigure/re-dial) just drops to disconnected.
            if (!control.Running)
            {
                _hold.Released();
                await SetStateAsync("disconnecting");
                await TeardownForDisconnectAsync(config).ConfigureAwait(false);
                ReleaseServiceHold();
            }
            else
            {
                if (_hold.Active && control.Withdrawing(config) && _handoff is null)
                {
                    _handoff = await HoldProxySwitchAsync(config, CancellationToken.None).ConfigureAwait(false)
                        ?? WindowsFirewall.HoldAcrossDial(guardLogger);
                }

                _hold.Dialled();
                Stop(config);
                await SetStateAsync("disconnected");
            }
        }
    }

    // Dials with retry. Transient/network failures keep the connection desired and retry after a pause that grows
    // up to the configured interval, while local/config failures latch and stop. Returns true on handshake, false
    // on a fatal failure or a change signal (disconnect/reconfigure). The attempt counter lives on the control so
    // it survives a signal-driven supervisor re-entry.
    private async Task<(bool Ok, string Config)> ConnectWithRetryAsync(string config, CancellationToken ct)
    {
        using var probing = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var path = new AgentControl.RetryPathStatus(config, ct);
        control.RetryPath = path;
        var token = probing.Token;
        _ = Task.Run(() => MonitorRetryPathAsync(path, token), token);
        try
        {
            return await ConnectWithRetryAsync(config, path, ct).ConfigureAwait(false);
        }
        finally
        {
            control.RetryPath = null;
            probing.Cancel();
        }
    }

    private async Task MonitorRetryPathAsync(AgentControl.RetryPathStatus path, CancellationToken ct)
    {
        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var target = path.Target;
                var bind = PhysicalPath.RetryBypass();
                var targets = UnderlayReady() && bind is not null
                    ? await RetryProbeTargets.ForConfigAsync(store, target, ct).ConfigureAwait(false) : [];
                var issue = await DialPathProbe.CheckAsync(targets, bind, ct).ConfigureAwait(false);
                if (string.Equals(path.Target, target, StringComparison.Ordinal))
                {
                    path.Issue = issue;
                }
                await Task.Delay(DialPathProbe.CheckInterval, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            path.Issue = DialPathIssue.None;
            logger.LogDebug(ex, "{Config}: the connection path could not be checked", path.Target);
        }
    }

    private async Task<(bool Ok, string Config)> ConnectWithRetryAsync(string config, AgentControl.RetryPathStatus path, CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            _activeVpnNode = null;
            var candidates = default(IReadOnlyList<ProxyReference>);
            var network = default(NetworkTarget);
            var cacheStore = store;
            var generation = ServerOfferStore.CacheGeneration(cacheStore, config);
            var nodes = Array.Empty<LinkedVpnNode>();
            var choices = VpnNodeSelections.For(cacheStore);
            var selection = choices.Get(config);
            try
            {
                if (!_isXray)
                {
                    nodes = await VpnNodesAsync(config, ct).ConfigureAwait(false);
                    if (nodes.Length < 2)
                    {
                        candidates = await TransportProxyCatalog.For(store).FailoverAsync(config, ct).ConfigureAwait(false);
                    }
                }

                var automatic = nodes.Length > 1 || candidates is not null;
                network = await WaitForNetworkAsync(config, ct, automatic).ConfigureAwait(false);
                if (network is null)
                {
                    return (false, config);
                }
            }
            catch (Exception ex) when (ex is TransportProxyFault or InvalidDataException or JsonException)
            {
                logger.LogWarning(ex, "{Config}: the selected transport proxy was rejected before the tunnel started", config);
                var detail = ex is TransportProxyFault fault ? fault.Code : "proxy-catalog-invalid";
                await StopRetryAsync(config, ConnectFailureReason.TransportRejected, detail, ct).ConfigureAwait(false);
                return (false, config);
            }

            if (generation != ServerOfferStore.CacheGeneration(cacheStore, config))
            {
                continue;
            }

            if (nodes.Length < 2 && selection is not null)
            {
                choices.ClearManual(config, selection);
                control.SignalStatus();
            }

            var outcome = nodes.Length > 1
                ? await TryVpnNodesAsync(config, nodes, cacheStore, generation, selection, ct).ConfigureAwait(false)
                : candidates is null
                    ? await TryAddressesAsync(config, network, cacheStore, generation, ct).ConfigureAwait(false)
                    : await TryProxyCandidatesAsync(config, candidates, ct).ConfigureAwait(false);
            if (outcome.Ok && !await ProtectSessionAsync(config, true, ct).ConfigureAwait(false))
            {
                logger.LogError("{Config}: unable to confirm tunnel protection for process {Pid}", config, _sessionPid);
                Halt(config);
                if (!_hold.Active)
                {
                    ReleaseServiceHold();
                }

                outcome = new ConnectOutcome(false, ConnectFailureReason.TrafficProtectionUnavailable, string.Empty);
            }

            if (outcome.Ok)
            {
                EndHandoff();
                control.ClearRetry();
                _launchStreak = 0;
                return (true, config);
            }

            if (ct.IsCancellationRequested)
            {
                return (false, config);
            }

            _launchStreak = outcome.Reason == ConnectFailureReason.ServiceLaunchFailed ? _launchStreak + 1 : 0;
            if (_handoff is null && (!ConnectRetry.IsTransient(outcome.Reason) || _launchStreak > LaunchStreakLimit))
            {
                logger.LogWarning("could not connect through {Config}: {Reason} {Detail}; a retry does not get past this, so dialling stops here", config, outcome.Reason, outcome.Detail);
                await StopRetryAsync(config, outcome.Reason, outcome.Detail, ct).ConfigureAwait(false);
                return (false, config);
            }

            path.Failures = DialPathProbe.IsNetworkFailure(outcome.Reason) ? path.Failures + 1 : 0;
            var attempt = control.NextRetry();
            var delay = ConnectRetry.Delay(attempt, _settings.PeriodicReconnect, _settings.PeriodicReconnectIntervalSeconds);
            if (outcome.Reason == ConnectFailureReason.EngineStopped)
            {
                logger.LogWarning("the tunnel of {Config} stopped by itself with {Fault}; trying again in {Delay}s, attempt {Attempt}",
                    config, outcome.Detail, (int)delay.TotalSeconds, attempt);
            }
            else
            {
                logger.LogWarning("could not reach the server of {Config}: {Reason}; trying again in {Delay}s, attempt {Attempt}",
                    config, outcome.Reason, (int)delay.TotalSeconds, attempt);
            }
            await SetStateAsync("connecting");
            await WaitRetryAsync(delay, ct);

            // A rename between attempts moves the configuration; the attempt that follows dials the name it
            // carries now.
            var renamed = await ReresolveConfigAsync(config, ct);
            if (!string.Equals(renamed, config, StringComparison.Ordinal))
            {
                logger.LogInformation("configuration {Old} was renamed to {New} while it was being dialled; the next attempt goes under the new name", config, renamed);
                Stop(config);
                await ProjectRoutingAsync(renamed, ct);
                config = renamed;
                path.Failures = 0;
                path.Target = renamed;
                path.Issue = DialPathIssue.None;
            }
        }

        return (false, config);
    }

    // Serves the announced backoff. A network wake ends this wait and nothing else: it must not cancel the
    // change token, or the supervisor re-enters from the top and dials again immediately (#206).
    private async Task WaitRetryAsync(TimeSpan delay, CancellationToken ct)
    {
        var wake = control.BeginRetryWait();
        try
        {
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wake))
            {
                await DelayAsync(delay, linked.Token);
            }
        }
        finally
        {
            control.EndRetryWait();
        }
    }

    private async Task<NetworkTarget?> WaitForNetworkAsync(
        string member,
        CancellationToken ct,
        bool automatic)
    {
        var watch = default(Stopwatch);
        var delay = _networkLook;
        while (!ct.IsCancellationRequested)
        {
            var wake = control.BeginRetryWait(waitingForNetwork: true);
            try
            {
                var server = automatic ? new NetworkTarget(string.Empty, [], false) : await ServerAddressAsync(member, ct).ConfigureAwait(false);
                if (ct.IsCancellationRequested)
                {
                    return null;
                }

                if (OnNetwork(server))
                {
                    if (watch is not null)
                    {
                        var seconds = (int)watch.Elapsed.TotalSeconds;
                        logger.LogInformation("{Member}: a way to the server is there after {Sec}s, so the tunnel is started", member, seconds);
                    }

                    return server;
                }

                if (watch is null)
                {
                    LogNetworkWait(member, server.Address);
                    watch = Stopwatch.StartNew();
                }

                using var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, wake);
                await DelayAsync(delay, linked.Token).ConfigureAwait(false);
            }
            finally
            {
                control.EndRetryWait();
            }

            if (wake.IsCancellationRequested)
            {
                delay = _networkLook;
            }
            else if (delay < _networkLookLimit)
            {
                delay *= 2;
            }
        }

        return null;
    }

    private void LogNetworkWait(string member, IPAddress? address)
    {
        if (address is null)
        {
            logger.LogInformation("{Member}: this machine is not on a network yet, so the tunnel is not started; it is dialled as soon as one is there", member);
        }
        else
        {
            logger.LogInformation("{Member}: this machine has no way to the server {Server} yet, so the tunnel is not started; it is dialled as soon as there is one", member, address);
        }
    }

    // Whether the server is reachable beside the tunnels; with its address unknown, whether this machine is on a
    // network at all.
    private bool OnNetwork(NetworkTarget server)
    {
        return server.Ready(routes.ReachesBeside, UnderlayReady);
    }

    // Resolves the network destination of the member's transport.
    private Task<NetworkTarget> ServerAddressAsync(string member, CancellationToken ct) =>
        NetworkTargetAsync(store, member, ResolveDialAsync, ct);

    /// <summary>
    /// Resolves the selected carrier or the direct UDP destination.
    /// </summary>
    internal static async Task<NetworkTarget> NetworkTargetAsync(IStateStore source, string member,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> resolve, CancellationToken ct = default)
    {
        var selected = await TransportProxyCatalog.For(source).ResolveAsync(member, ct).ConfigureAwait(false);
        if (selected is not null)
        {
            var proxyHost = selected.Record.Proxy.Host;
            return new NetworkTarget(proxyHost, TunnelEndpoint.Ordered(await resolve(proxyHost, ct).ConfigureAwait(false)), true);
        }

        var text = await source.GetConfigTextAsync(member, ct).ConfigureAwait(false) ?? string.Empty;
        var endpoint = XrayClientProfile.TryEndpoint(text, out var xrayEndpoint)
            ? $"{xrayEndpoint.Host}:{xrayEndpoint.Port}"
            : WgConfigEditor.GetEndpoint(text);
        if (TunnelEndpoint.Parse(endpoint) is not { } target)
        {
            return new NetworkTarget(string.Empty, [], false);
        }

        if (IPAddress.TryParse(target.Host, out var literal))
        {
            return new NetworkTarget(target.Host, [literal], false);
        }

        var addresses = TunnelEndpoint.Ordered(await resolve(target.Host, ct).ConfigureAwait(false));
        if (addresses.Count == 0)
        {
            var cached = await source.GetSettingAsync(TunnelPaths.EndpointIpKey(member), ct).ConfigureAwait(false);
            if (ServerAddress(endpoint, cached) is { } known)
            {
                addresses = [known];
            }
        }

        return new NetworkTarget(target.Host, addresses, false);
    }

    /// <summary>
    /// Checks the physical path to the transport destination.
    /// </summary>
    internal sealed record NetworkTarget(string Host, IReadOnlyList<IPAddress> Addresses, bool Proxied)
    {
        internal IPAddress? Address => Addresses.FirstOrDefault();

        internal bool Ready(Func<IPAddress, bool> reaches, Func<bool> underlay) =>
            Addresses.Count > 0 ? Addresses.Any(reaches) : !Proxied && underlay();
    }

    /// <summary>
    /// The server address a dial checks the way to: the one the configuration names, else the one that worked
    /// last time.
    /// </summary>
    internal static IPAddress? ServerAddress(string? endpoint, string? cached)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var host = Host(endpoint.Trim()).Trim('[', ']');
        if (IPAddress.TryParse(host, out var literal))
        {
            return literal;
        }

        return TunnelEndpoint.Read(cached, host) ?? (IPAddress.TryParse(cached, out var known) ? known : null);
    }

    // The retargeted latch after a live rename moved the config.
    private async Task<string> ReresolveConfigAsync(string current, CancellationToken ct)
    {
        var latched = control.RunningTarget;
        if (!string.IsNullOrEmpty(latched) && await configRepo.ExistsAsync(latched, ct))
        {
            return latched;
        }

        return current;
    }

    private async Task ProjectRoutingAsync(string config, CancellationToken ct)
    {
        if (await broker.KeepServerListsAsync(store, config, ct).ConfigureAwait(false))
        {
            broker.RerouteOthers(config);
        }

        await RoutingProjection.ProjectAsync(store, geo, roster, config, logger, ct).ConfigureAwait(false);
    }

    // What asking the server has to say, at the level its news deserves.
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

    private async Task SetStateAsync(string status)
    {
        var connected = status == ConnectionStatus.Connected;
        control.SetConnected(connected, _config, _activeVpnNode);
        if (connected)
        {
            broker.FindAppsLater();
        }

        try
        {
            var state = new TunnelState(_config, status, DateTimeOffset.UtcNow);
            await store.SaveTunnelStateAsync(state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the connection state could not be saved; the app may show an out-of-date state until the next change");
        }
        finally
        {
            control.SignalStatus();
        }
    }

    // Reads the hold of the traffic of the configuration into the hold and the ladder.
    private async Task GuardAsync(string config, CancellationToken ct)
    {
        var transport = await ClientProfileSettings.TransportAsync(store, config, ct).ConfigureAwait(false);
        _hold.Set(transport?.HoldTraffic ?? true);
        _recovery.Held = _hold.Active;
    }

    // Shows a held tunnel as connecting, while the set keeps counting it as standing.
    private async Task ShowHeldAsync()
    {
        control.HoldTraffic();
        try
        {
            var state = new TunnelState(_config, "connecting", DateTimeOffset.UtcNow);
            await store.SaveTunnelStateAsync(state).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the connection state could not be saved; the app may show an out-of-date state until the next change");
        }
        finally
        {
            control.SignalStatus();
        }
    }

    // Tears the tunnel down for a user disconnect and reports the outcome: a clean "disconnected", or - when the
    // service refuses to stop - a latched disconnect failure that keeps the connected state so the user can retry.
    private async Task TeardownForDisconnectAsync(string config)
    {
        Stop(config);
        // Only RUNNING is a genuine refusal to stop; STOP_PENDING (mapped to "PENDING") is a slow-but-successful
        // stop still in progress, which the next teardown pass and the periodic snapshot resolve to disconnected.
        var state = string.IsNullOrEmpty(config) ? "ABSENT" : serviceManager.QueryState(config);
        if (state == "RUNNING")
        {
            logger.LogWarning("the tunnel of {Config} is still {State} after being asked to stop, so the disconnect did not finish; it stays shown as connected - try again", config, state);
            control.FailDisconnect(state);
            await SetStateAsync("connected");
            return;
        }

        control.ClearDisconnectFail();
        control.ClearRunningTarget();
        await SetStateAsync("disconnected");

        // Return the connect-session transient before the agent idles.
        MemoryReclaim.Trim();
    }

    // Outcome of a single connect attempt with its classified reason.
    private sealed record ConnectOutcome(bool Ok, ConnectFailureReason Reason, string Detail, bool WintunCreationFailed = false)
    {
        public static readonly ConnectOutcome Success = new(true, ConnectFailureReason.Unknown, string.Empty);
        public static readonly ConnectOutcome Cancelled = new(false, ConnectFailureReason.Unknown, string.Empty);
    }

    private async Task<ConnectOutcome> TryAddressesAsync(string member, NetworkTarget target, IStateStore cacheStore, long generation, CancellationToken ct, bool rotate = false)
    {
        if (target.Addresses.Count == 0)
        {
            var unnamed = await TryConnectAsync(member, string.Empty, ct, rotate).ConfigureAwait(false);
            if (unnamed.Ok && Dialled(member) is { } dialled && target.Host.Length > 0)
            {
                await RememberEndpointAsync(member, target, string.Empty, dialled, cacheStore, generation, ct).ConfigureAwait(false);
            }

            return unnamed;
        }

        var network = _dialNode is null && target.Addresses.Count > 1 ? UnderlaySignature() : string.Empty;
        var remembered = ServerOfferStore.ReadAddressHint(cacheStore, member) is { } last && network.Length > 0 && last.Network == network
            && string.Equals(last.Host, target.Host, StringComparison.OrdinalIgnoreCase) && last.Proxied == target.Proxied
                ? last.Address
                : null;
        var candidates = target.Addresses.Where(routes.ReachesBeside).OrderBy(address => !address.Equals(remembered)).ToArray();
        var outcome = new ConnectOutcome(false, ConnectFailureReason.UnderlayUnreachable, string.Empty);
        foreach (var address in candidates)
        {
            ct.ThrowIfCancellationRequested();
            logger.LogInformation("{Member}: connecting to {Host} at {Address}", member, target.Host, address);
            outcome = await TryConnectAsync(member, TunnelEndpoint.Write(target.Host, address), ct, rotate).ConfigureAwait(false);
            if (outcome.Ok)
            {
                if (_dialNode is null)
                {
                    await RememberEndpointAsync(member, target, network, address, cacheStore, generation, ct).ConfigureAwait(false);
                }

                return outcome;
            }

            if (!TryAnotherAddress(outcome.Reason) || serviceManager.QueryState(member) is not ("STOPPED" or "ABSENT"))
            {
                break;
            }
        }

        return outcome;
    }

    private string UnderlaySignature()
    {
        try
        {
            return NetworkWatcher.UnderlaySignature();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the current network could not be identified");
            return string.Empty;
        }
    }

    internal static bool TryAnotherAddress(ConnectFailureReason reason) =>
        reason is ConnectFailureReason.NoHandshake or ConnectFailureReason.Timeout or ConnectFailureReason.UnderlayUnreachable;

    private async Task RememberEndpointAsync(string member, NetworkTarget target, string network, IPAddress address, IStateStore cacheStore, long generation, CancellationToken ct)
    {
        try
        {
            using var cache = await ServerOfferStore.EnterCacheWriteAsync(cacheStore, member, generation, ct).ConfigureAwait(false);
            if (cache is null)
            {
                return;
            }

            if (network.Length > 0)
            {
                ServerOfferStore.KeepAddressHint(cacheStore, member, new ServerOfferStore.AddressHint(network, target.Host, target.Proxied, address));
            }

            if (!target.Proxied)
            {
                await cacheStore.SetSettingAsync(TunnelPaths.EndpointIpKey(member), TunnelEndpoint.Write(target.Host, address), ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Member}: the working address of {Host} could not be saved", member, target.Host);
        }
    }

    private async Task<ConnectOutcome> TryProxyCandidatesAsync(string member, IReadOnlyList<ProxyReference> candidates, CancellationToken ct)
    {
        var key = TunnelPaths.ProxyAttemptKey(member);
        var catalog = TransportProxyCatalog.For(store);
        var ordered = _proxyRecovery.Order(candidates);
        var outcome = await ProxyFailover.RunAsync(ordered, async (reference, token) =>
        {
            var cacheStore = store;
            var generation = ServerOfferStore.CacheGeneration(cacheStore, member);
            var candidate = await catalog.ResolveCandidateAsync(member, reference, token).ConfigureAwait(false);
            var host = candidate.Record.Proxy.Host;
            var addresses = TunnelEndpoint.Ordered(await ResolveDialAsync(host, token).ConfigureAwait(false));
            await store.SetSettingAsync(key, JsonSerializer.Serialize(reference), token).ConfigureAwait(false);
            var raised = false;
            try
            {
                var result = await TryAddressesAsync(member, new NetworkTarget(host, addresses, true), cacheStore, generation, token, rotate: true).ConfigureAwait(false);
                raised = result.Ok;
                if (raised)
                {
                    _proxyRecovery.Connected(reference);
                }

                return raised ? DialOutcome.Raised : DialOutcome.Failed(result.Reason, result.Detail);
            }
            finally
            {
                if (!raised && token.IsCancellationRequested && _launched == member)
                {
                    Halt(member);
                }

                await store.SetSettingAsync(key, string.Empty, CancellationToken.None).ConfigureAwait(false);
            }
        }, (reference, result) => logger.LogInformation("{Member}: proxy {Source}/{Id} failed with {Reason}",
            member, reference.Source, reference.Id, result.Reason), ct, _proxyAttemptTime, _proxyCycleTime).ConfigureAwait(false);

        return new ConnectOutcome(outcome.Up, outcome.Reason, outcome.Detail);
    }

    private async Task<ConnectOutcome> TryConnectAsync(
        string member,
        string dialEndpoint,
        CancellationToken ct,
        bool rotate)
    {
        var outcome = await TryConnectOnceAsync(member, dialEndpoint, ct, rotate).ConfigureAwait(false);
        if (!outcome.WintunCreationFailed)
        {
            return outcome;
        }

        try
        {
            for (var retry = 1; ; retry++)
            {
                var delay = WintunRetryDelay(retry, outcome.WintunCreationFailed);
                if (delay is null || ct.IsCancellationRequested)
                {
                    return outcome;
                }

                await Task.Delay(delay.Value, ct).ConfigureAwait(false);
                var service = serviceManager.QueryState(member);
                var turnPath = TunnelPaths.TurnFile(member);
                if (service != "STOPPED" || TunnelTurn.WaitFree(turnPath, TimeSpan.Zero) is null)
                {
                    return outcome;
                }

                control.BeginWintunRetry();
                logger.LogWarning("{Member}: restarting after Wintun creation failure, retry {Retry}/{Limit} after {DelayMs} ms",
                    member, retry, WintunQuickRetryLimit, delay.Value.TotalMilliseconds);
                outcome = await TryConnectOnceAsync(member, dialEndpoint, ct, rotate).ConfigureAwait(false);
            }
        }
        finally
        {
            if (!outcome.Ok)
            {
                control.EndWintunRetry();
            }
        }
    }

    internal static TimeSpan? WintunRetryDelay(int retry, bool wintunCreationFailed)
    {
        return wintunCreationFailed && retry is > 0 and <= WintunQuickRetryLimit
            ? TimeSpan.FromSeconds(retry)
            : null;
    }

    private async Task<ConnectOutcome> TryConnectOnceAsync(
        string member,
        string dialEndpoint,
        CancellationToken ct,
        bool rotate)
    {
        ct.ThrowIfCancellationRequested();
        if (!rotate)
        {
            await store.SetSettingAsync(TunnelPaths.ProxyAttemptKey(member), string.Empty, ct).ConfigureAwait(false);
        }

        // Clear prior reason so this run's failure isn't stale.
        await store.SetSettingAsync(TunnelPaths.ConnectMessageKey(member), string.Empty, ct);
        await store.SetSettingAsync(TunnelPaths.ConnectReasonKey(member), string.Empty, ct);
        await store.SetSettingAsync(TunnelPaths.DialEndpointKey(member), dialEndpoint, ct).ConfigureAwait(false);
        var nodeKey = TunnelPaths.VpnNodeKey(member);
        if (_dialNode is { } linked)
        {
            await store.SetSettingAsync(nodeKey, linked.Id, ct).ConfigureAwait(false);
        }
        else if (await store.GetSettingAsync(nodeKey, ct).ConfigureAwait(false) is not null)
        {
            await store.RemoveSettingAsync(nodeKey, ct).ConfigureAwait(false);
        }

        // Hand the tunnel what it is on the hook for; it reads this at bring-up. The only tunnel on a machine
        // holds every duty, which is what it has always done.
        var duties = _duties;
        if (duties.CarriesDefault && !roster.For(member).CarriesDefault)
        {
            return new ConnectOutcome(false, ConnectFailureReason.UnderlayUnreachable, string.Empty);
        }

        var dutiesKey = TunnelPaths.DutiesKey(member);
        _staging = duties.CarriesDefault && roster.Staging(member);
        var launch = Fleet.CarrierLaunch.Format(duties, _staging);
        await store.SetSettingAsync(dutiesKey, launch, ct).ConfigureAwait(false);

        // The tunnels standing alongside it. The one carrying the machine permits their adapters in its leak
        // protection, or traffic a rule hands to them dies on its block. A machine running one tunnel has none
        // of them, and nothing is written for it.
        var peers = string.Join('\n', roster.Standing(member).Where(peer => !string.Equals(peer, member, StringComparison.Ordinal)));
        if (peers.Length > 0 || (await store.GetSettingAsync(TunnelPaths.PeersKey(member), ct))?.Length > 0)
        {
            await store.SetSettingAsync(TunnelPaths.PeersKey(member), peers, ct);
        }

        if (!duties.HoldsResolver)
        {
            logger.LogInformation("{Member}: another tunnel holds this machine's name lookups, so rules by domain do not apply to it - only rules by address", member);
        }

        // A service left half-started by an earlier run refuses every start with "already running", so the
        // retry never gets past it and the tunnel never comes up; it is forced down before this attempt.
        if (serviceManager.QueryState(member) == "PENDING")
        {
            logger.LogWarning("{Member}: a tunnel service from an earlier run is stuck starting, so it is forced down first", member);
            StopService(member);
        }

        logger.LogInformation("{Member}: starting the tunnel process", member);
        _launched = member;
        var attempt = DateTime.UtcNow;
        var created = serviceManager.CreateService(member, activeScope.OwnerRoot);
        var serviceName = TunnelPaths.ServiceName(member);
        using var service = new ServiceStatusWatch(serviceName);
        var launchUtc = DateTime.UtcNow;
        var startedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
        var started = await StartServiceAsync(member, ct).ConfigureAwait(false);
        if (ct.IsCancellationRequested)
        {
            return ConnectOutcome.Cancelled;
        }

        var startFailed = created != 0 || started != 0;
        if (startFailed)
        {
            logger.LogWarning("{Member}: the tunnel process did not start cleanly (create {Create}: {CreateMsg}; start {Start}: {StartMsg}); waiting for it anyway, the connect fails if it never answers",
                member, created, ScError(created), started, ScError(started));
        }

        var window = new ConnectWindow(DateTimeOffset.UtcNow, TimeSpan.FromSeconds(_settings.ConnectTimeoutSeconds), _noResponseWindow);
        var sawService = false;
        var serverSilent = false;
        var wintunFailed = false;
        var startAccepted = created == 0 && (started is 0 or ScStartTimeout);
        var lastHeartbeat = window.Started;
        var startupPid = 0u;
        var permittedPid = 0u;
        while (!window.Over(DateTimeOffset.UtcNow))
        {
            if (ct.IsCancellationRequested)
            {
                return ConnectOutcome.Cancelled;
            }

            if (startupPid == 0)
            {
                var startup = service.Read();
                if (startAccepted && !sawService && HasWintunCreationFailure(serviceName, startup))
                {
                    wintunFailed = true;
                    break;
                }

                startupPid = startup?.RunningPid ?? 0;
                if (startupPid != 0)
                {
                    using var generation = OpenStartedProcess(service, startupPid, launchUtc);
                    if (generation is null)
                    {
                        startupPid = 0;
                    }
                }
            }

            var failure = await store.GetSettingAsync(TunnelPaths.ConnectReasonKey(member), ct).ConfigureAwait(false);
            if (Enum.TryParse<ConnectFailureReason>(failure, out var reason))
            {
                window.Failure(reason);
                if (_isXray || reason == ConnectFailureReason.UnderlayUnreachable || window.Over(DateTimeOffset.UtcNow))
                {
                    break;
                }
            }

            var remaining = window.Remaining(DateTimeOffset.UtcNow);
            if (startupPid == 0)
            {
                var wait = remaining < _serviceStatusRetry ? remaining : _serviceStatusRetry;
                await service.WaitAsync(wait, ct).ConfigureAwait(false);
                continue;
            }

            var pipeWait = remaining < _statusPoll ? remaining : _statusPoll;
            if (_isXray)
            {
                if (permittedPid != startupPid && await AllowXrayRetryAsync(member, ct).ConfigureAwait(false))
                {
                    permittedPid = startupPid;
                }

                var timeoutMs = Math.Max(1, (int)pipeWait.TotalMilliseconds);
                var state = await RuntimeSnapshotPipe.ReadXrayStateAsync(member, startupPid, timeoutMs, logger, ct).ConfigureAwait(false);
                if (state is not null)
                {
                    sawService = true;
                    window.Answer(DateTimeOffset.UtcNow);
                    if (state == "ready")
                    {
                        ct.ThrowIfCancellationRequested();
                        _sessionPid = startupPid;
                        control.SetProtection(member, null, ct);
                        return ConnectOutcome.Success;
                    }
                }
                else
                {
                    startupPid = 0;
                }

                await service.WaitAsync(pipeWait, ct).ConfigureAwait(false);
                continue;
            }

            var peerStatus = await uapi.ReadStartupPeerAsync(member, startupPid, pipeWait, ct).ConfigureAwait(false);
            if (peerStatus is { } status)
            {
                var now = DateTimeOffset.UtcNow;
                window.Answer(now);
                var elapsed = (int)(now - window.Started).TotalMilliseconds;
                // Per-poll handshake detail for Debug/Trace.
                logger.LogDebug("{Member}: waiting for the server - last handshake {Handshake}, sent {Tx} B, received {Rx} B, {Ms} ms into this attempt",
                    member, LastHandshake(status.HandshakeSec), status.TxBytes, status.RxBytes, elapsed);
                if (status.HandshakeSec >= startedAt)
                {
                    using var process = OpenStartedProcess(service, startupPid, launchUtc);
                    if (process is null)
                    {
                        startupPid = 0;
                    }
                    else
                    {
                        if ((_dialNode is not null || _handoff is not null)
                            && !await AcceptVpnPeerAsync(member, service, process, startupPid, ct).ConfigureAwait(false))
                        {
                            service.Dispose();
                            Halt(member);
                            return new ConnectOutcome(false, ConnectFailureReason.UnderlayUnreachable, "VPN switch was not confirmed.");
                        }

                        ct.ThrowIfCancellationRequested();
                        _sessionPid = startupPid;
                        logger.LogInformation("{Member}: the server answered after {Ms} ms, the tunnel is up", member, elapsed);
                        control.SetProtection(member, null, ct);
                        return ConnectOutcome.Success;
                    }
                }

                // Service responded: distinguishes launch failure from silent server.
                if (!sawService)
                {
                    sawService = true;
                    lastHeartbeat = now;
                    logger.LogInformation("{Member}: the tunnel process is running after {Ms} ms; waiting for the server to answer", member, elapsed);
                }

                if (now - lastHeartbeat >= TimeSpan.FromSeconds(4))
                {
                    lastHeartbeat = now;
                    logger.LogInformation("{Member}: still no answer from the server - sent {Tx} B, received {Rx} B in {Sec}s",
                        member, status.TxBytes, status.RxBytes, elapsed / 1000);
                }

                // No rx after the window: server silent, give up.
                if (status is { HandshakeSec: 0, RxBytes: 0 } && window.Silent(now))
                {
                    logger.LogWarning("{Member}: the server sent nothing back in {Sec}s ({Tx} B went out), so it is unreachable - check the address, the port and whether the server is running",
                        member, (int)_noResponseWindow.TotalSeconds, status.TxBytes);
                    serverSilent = true;
                    break;
                }
            }
            else
            {
                startupPid = 0;
                logger.LogTrace("{Member}: tunnel service not responding over UAPI yet ({Sec}s)",
                    member, (int)(DateTimeOffset.UtcNow - window.Started).TotalSeconds);
            }

            remaining = window.Remaining(DateTimeOffset.UtcNow);
            var delay = remaining < _statusPoll ? remaining : _statusPoll;
            await DelayAsync(delay, ct).ConfigureAwait(false);
        }

        if (ct.IsCancellationRequested)
        {
            return ConnectOutcome.Cancelled;
        }

        if (startAccepted && !sawService && !wintunFailed)
        {
            var finalStartup = service.Read();
            wintunFailed = HasWintunCreationFailure(serviceName, finalStartup);
        }

        service.Dispose();
        if (wintunFailed)
        {
            var untilUtc = DateTime.UtcNow;
            var spent = untilUtc - launchUtc;
            var detail = ServiceExit.WintunCreationFault;
            logger.LogError("{Member}: tunnel service stopped after {ElapsedMs:F0} ms with {Fault} (SCM Win32 1066, service exit 3)",
                member, spent.TotalMilliseconds, detail);
            var failures = WintunStartupEvents.Read(launchUtc, untilUtc, logger);
            foreach (var failure in failures)
            {
                logger.LogError("{Member}: Kernel-PnP event 411 during this launch, Wintun {Adapter}, problem 0x{Problem:X}, NTSTATUS 0x{Status:X8}",
                    member, failure.Adapter, failure.Problem, failure.Status);
            }

            Halt(member);
            return new ConnectOutcome(false, ConnectFailureReason.EngineStopped, detail, WintunCreationFailed: true);
        }

        var outcome = await ClassifyFailureAsync(member, sawService, serverSilent, startFailed, created, started, ct).ConfigureAwait(false);
        var serviceCode = sawService ? 0 : started == 0 ? created : started;
        var silent = serverSilent && outcome.Reason == ConnectFailureReason.NoHandshake;
        await CheckProtectionAsync(member, attempt, serviceCode, silent, ct).ConfigureAwait(false);
        // A retryable failure keeps the service installed, so the next attempt only restarts it instead of
        // reinstalling a fresh service on every pass (#206).
        if (rotate || ConnectRetry.IsTransient(outcome.Reason))
        {
            Halt(member);
        }
        else
        {
            Stop(member);
        }

        return outcome;
    }

    private static bool HasWintunCreationFailure(string serviceName, ServiceStatusWatch.Snapshot? startup)
    {
        if (startup is { } status)
        {
            return status.State == ServiceStatusWatch.State.Stopped &&
                ServiceExit.IsWintunCreationFailure(status.Win32ExitCode, status.ServiceExitCode);
        }

        var (win32, specific) = ServiceExit.Read(serviceName);
        return ServiceExit.IsWintunCreationFailure(win32, specific);
    }

    private Process? OpenStartedProcess(ServiceStatusWatch service, uint pid, DateTime launchUtc)
    {
        var process = default(Process);
        try
        {
            process = Process.GetProcessById((int)pid);
            var started = process.StartTime.ToUniversalTime();
            if (started >= launchUtc && service.Read()?.RunningPid == pid && !process.HasExited)
            {
                return process;
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or System.ComponentModel.Win32Exception)
        {
            logger.LogDebug(ex, "the tunnel process {Pid} is no longer available", pid);
        }

        process?.Dispose();
        return null;
    }

    // Classifies a failed connect attempt; the service's own stored reason wins over an inferred one.
    private async Task<ConnectOutcome> ClassifyFailureAsync(string member, bool sawService, bool serverSilent, bool startFailed, int created, int started, CancellationToken ct)
    {
        var storedReason = await store.GetSettingAsync(TunnelPaths.ConnectReasonKey(member), ct);
        var storedMessage = await store.GetSettingAsync(TunnelPaths.ConnectMessageKey(member), ct);
        var stored = Enum.TryParse<ConnectFailureReason>(storedReason, out var parsed) ? parsed : ConnectFailureReason.Unknown;

        if (_isXray && stored != ConnectFailureReason.Unknown)
        {
            return new ConnectOutcome(false, stored, TrimDetail(storedMessage));
        }

        // A carrier that refused the connection outright silences the handshake exactly like an unreachable
        // server, so the stored reason wins - otherwise a permanent fault is retried forever.
        if (stored == ConnectFailureReason.TransportRejected)
        {
            logger.LogWarning("{Member}: the server's carrier refused the connection ({Message}); retrying will not help until that is fixed on the server", member, storedMessage);
            return new ConnectOutcome(false, stored, TrimDetail(storedMessage));
        }

        // The error the engine stopped with wins over a server that stayed silent.
        if (stored is ConnectFailureReason.EngineStopped or ConnectFailureReason.UnderlayUnreachable)
        {
            return new ConnectOutcome(false, stored, TrimDetail(storedMessage));
        }

        if (serverSilent)
        {
            return new ConnectOutcome(false, ConnectFailureReason.NoHandshake, string.Empty);
        }

        // UAPI answered but no handshake before the deadline.
        if (sawService)
        {
            return new ConnectOutcome(false, ConnectFailureReason.Timeout, string.Empty);
        }

        // Service never answered UAPI: prefer the reason it stored, else infer from the sc codes.
        logger.LogWarning(
            "{Member}: the tunnel process never came up in {Sec}s, so it most likely failed to launch (start {Start}: {StartMsg}){Reason}",
            member, _settings.ConnectTimeoutSeconds, started, ScError(started),
            string.IsNullOrWhiteSpace(storedMessage) ? string.Empty : $"; reason: {storedMessage}");

        if (stored != ConnectFailureReason.Unknown)
        {
            return new ConnectOutcome(false, stored, TrimDetail(storedMessage));
        }

        // A start that ran out of the service manager's own patience is the same slow launch as one that
        // answered nothing at all - the process is on its way up and the next attempt finds it. Only a refused
        // create, or a start refused outright, is the user's to fix.
        if (startFailed && (created != 0 || started != ScStartTimeout))
        {
            return new ConnectOutcome(false, ConnectFailureReason.ServiceStartFailed, ScError(started != 0 ? started : created));
        }

        return new ConnectOutcome(false, ConnectFailureReason.ServiceLaunchFailed, started == 0 ? string.Empty : ScError(started));
    }

    // How long ago the handshake at this unix time was.
    private static string LastHandshake(long handshakeSec)
    {
        return handshakeSec > 0 ? $"{Math.Max(0, DateTimeOffset.UtcNow.ToUnixTimeSeconds() - handshakeSec)}s ago" : "none yet";
    }

    // Keep the surfaced detail short; the message never carries secrets but may be long.
    private static string TrimDetail(string? message)
    {
        if (string.IsNullOrWhiteSpace(message))
        {
            return string.Empty;
        }

        var trimmed = message.Trim();
        return trimmed.Length > 160 ? trimmed[..160] : trimmed;
    }

    // Whether this machine has a network of its own: an adapter that is up, is neither loopback nor a tunnel,
    // and carries an address it can be reached at. A gateway is not asked for - a server on the same network
    // needs none - so the address is the whole test. The machine's own access point is not a way out of it.
    private static bool UnderlayReady()
    {
        foreach (var ni in NetworkInterface.GetAllNetworkInterfaces())
        {
            if (ni.OperationalStatus != OperationalStatus.Up
                || ni.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || RouteManager.IsTunnelAdapter(ni))
            {
                continue;
            }

            try
            {
                foreach (var ua in ni.GetIPProperties().UnicastAddresses)
                {
                    if (IsRoutable(ua.Address))
                    {
                        return true;
                    }
                }
            }
            catch (NetworkInformationException)
            {
            }
        }

        return false;
    }

    // The address shared access takes on the machine's own access point: clients hang off it, and nothing
    // leaves the machine through it.
    private static readonly IPAddress SharedAccessHost = IPAddress.Parse("192.168.137.1");

    // An address the machine gave itself because nothing handed it one is not a network.
    private static bool IsRoutable(IPAddress address)
    {
        if (address.IsIPv6LinkLocal || IPAddress.IsLoopback(address) || address.Equals(SharedAccessHost))
        {
            return false;
        }

        var octets = address.AddressFamily == AddressFamily.InterNetwork ? address.GetAddressBytes() : null;
        return octets is not [169, 254, _, _];
    }

    // sc.exe error code names.
    private static string ScError(int code) => code switch
    {
        0 => "ok",
        2 => "file not found",
        5 => "access denied",
        ScStartTimeout => "service did not report running in time (timeout)",
        1056 => "service already running",
        1060 => "service does not exist",
        1072 => "service marked for deletion",
        1073 => "service already exists",
        _ => $"code {code}",
    };

    private async Task UpdateXrayHealthAsync(string config, CancellationToken ct)
    {
        var state = await RuntimeSnapshotPipe.ReadXrayStateAsync(config, _sessionPid, 1500, logger, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (state == "stalled" && !control.TrafficHeld)
        {
            logger.LogWarning("{Config}: the Xray path stopped responding", config);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var session = sessions.Of(config);
            session.Dropped(timestamp);
            await ShowHeldAsync().ConfigureAwait(false);
        }
        else if (state == "ready" && control.TrafficHeld)
        {
            logger.LogInformation("{Config}: the Xray path recovered", config);
            var timestamp = DateTimeOffset.UtcNow.ToUnixTimeMilliseconds();
            var session = sessions.Of(config);
            session.Raised(timestamp, config);
            await SetStateAsync(ConnectionStatus.Connected).ConfigureAwait(false);
        }
    }

    // Reads the peer counters into the ladder and returns the repair it asks for. The same reading feeds the
    // screen: the connect control is coloured from the handshake age and the rates.
    private RecoveryStep? Sample(string member)
    {
        _serviceLost = false;
        if (_isXray)
        {
            _serviceLost = serviceManager.QueryState(member) is not ("RUNNING" or "PENDING");
            return _serviceLost ? RecoveryStep.Restart : null;
        }

        if (uapi.TryGetPeerStatus(member) is not { } status)
        {
            // UAPI momentarily unreadable - inconclusive, not a reason to touch a live session. A service that has
            // stopped is another matter: its routes and its firewall are gone, everything leaves past the tunnel
            // while the screen still says connected, and nothing else would ever raise it again.
            if (++_unreadable < UnreadableLimit || serviceManager.QueryState(member) is "RUNNING" or "PENDING")
            {
                return null;
            }

            _unreadable = 0;
            _serviceLost = true;
            return RecoveryStep.Restart;
        }

        _unreadable = 0;

        // The window samples current link metrics on its own cadence.
        var handshakeAge = status.HandshakeSec > 0
            ? HandshakeAge.Step(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - status.HandshakeSec)
            : -1;
        control.SetHandshakeAge(handshakeAge);

        var reading = _meter.Sample(status.RxBytes, status.TxBytes, status.HandshakeSec, _loss?.Percent ?? LinkHealth.LossUnknown, _loss?.RttMs ?? -1, _loss?.Streak ?? 0, _loss?.Now);
        LogLink(member, reading);
        control.SetLink(reading);

        var moved = new LinkSample(
            status.TxBytes > _lastTxBytes,
            status.RxBytes > _lastRxBytes,
            _loss?.RecentPercent ?? LinkHealth.LossUnknown,
            reading.Churning,
            status.HandshakeSec > 0 ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - status.HandshakeSec) : 0,
            _lastTxBytes < 0 ? 0 : Math.Max(0, status.TxBytes - _lastTxBytes),
            _lastRxBytes < 0 ? 0 : Math.Max(0, status.RxBytes - _lastRxBytes));
        _lastRxBytes = status.RxBytes;
        _lastTxBytes = status.TxBytes;

        // No handshake recorded yet (e.g. right after a re-dial) - give it time rather than declaring dead.
        if (status.HandshakeSec <= 0)
        {
            return null;
        }

        var carried = Carried(member);
        return _recovery.Sample(moved, Environment.TickCount64, rebindOnSilence: !carried,
            deadSeconds: carried ? LinkRecovery.CarrierDeadSeconds : LinkRecovery.DeadSeconds);
    }

    // Repairs the link without taking the session down: another source port for a NAT that has dropped the
    // mapping, the endpoint resolved again for a server that has moved. A carried tunnel dials its carrier on
    // loopback, so neither reaches the network, and its repair is left to the carrier's own watchdog.
    private async Task<bool> RepairAsync(string config, RecoveryStep step, CancellationToken ct)
    {
        if (Carried(config))
        {
            logger.LogWarning("{Config}: {Reason}; the tunnel is carried inside a websocket, so its port and address stay as they are and the carrier is re-dialled by its own watchdog (attempt {Attempt})",
                config, _recovery.Reason, _recovery.Attempt);
            return false;
        }

        if (step == RecoveryStep.Rebind)
        {
            var rebound = uapi.Rebind(config);
            logger.LogWarning("{Config}: {Reason}; binding the tunnel to another source port (attempt {Attempt}){Outcome}",
                config, _recovery.Reason, _recovery.Attempt, rebound ? string.Empty : " - the tunnel would not take it");
            if (rebound)
            {
                sessions.Of(config).Repaired(step);
            }

            return rebound;
        }

        var peer = _linkedPeer;
        var text = peer is null ? await store.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? string.Empty : string.Empty;
        var declared = peer is null ? WgConfigEditor.GetEndpoint(text) : peer.Endpoint;
        var key = peer is null ? WgConfigEditor.GetPeerPublicKey(text) : peer.PublicKey;
        if (string.IsNullOrEmpty(declared) || string.IsNullOrEmpty(key))
        {
            return false;
        }

        var resolved = await ResolveEndpointAsync(declared, Dialled(config), ct).ConfigureAwait(false);
        if (resolved is null)
        {
            logger.LogWarning("{Config}: {Reason}, and the server's address {Endpoint} does not resolve; the name itself is unreachable from here",
                config, _recovery.Reason, declared);
            return false;
        }

        var pointed = uapi.SetEndpoint(config, key, resolved);
        logger.LogWarning("{Config}: {Reason}; the server's address was resolved again to {Endpoint} and handed to the tunnel (attempt {Attempt}){Outcome}",
            config, _recovery.Reason, resolved, _recovery.Attempt, pointed ? string.Empty : " - the tunnel would not take it");
        if (pointed)
        {
            sessions.Of(config).Repaired(step);
        }

        return pointed;
    }

    // Keeps the addresses of the bases of rules and updates while the tunnel carries, to knock at them once it stops.
    private async Task KeepBasesAsync(CancellationToken ct)
    {
        try
        {
            var sources = await store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
            _bases = await LinkCause.ResolveAsync([.. sources.Select(source => source.Url), LinkCause.UpdateBase], ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "the addresses of the bases of rules and updates were not kept");
        }
    }

    // Writes to the journal, at the level it keeps by default, where a tunnel that stopped carrying is broken, from
    // knocks outside it.
    private async Task TellCauseAsync(string config, CancellationToken ct)
    {
        try
        {
            var linked = _linkedPeer;
            var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? string.Empty;
            var transport = await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
            var front = linked is null && transport?.UseWebSocket == true
                ? WsEndpoint.Of(text, await ServerOfferStore.ReadAsync(store, config, text, ct).ConfigureAwait(false), transport)
                : null;
            var server = front is { } carrier
                ? await AddressAsync(carrier.Host, ct).ConfigureAwait(false)
                : Dialled(config) ?? (linked is null ? (await ServerAddressAsync(config, ct).ConfigureAwait(false)).Address : null);
            var age = uapi.TryGetPeerStatus(config) is { HandshakeSec: > 0 } peer
                ? (int)(DateTimeOffset.UtcNow.ToUnixTimeSeconds() - peer.HandshakeSec)
                : -1;
            var options = new LinkCauseOptions(
                PhysicalPath.InterfaceIndex() is not null,
                PhysicalPath.Gateway(server?.ToString()),
                server,
                front?.Port ?? TunnelEndpoint.Parse(linked?.Endpoint)?.Port ?? ConfigServices.Target(text)?.Port ?? 0,
                _bases,
                age,
                PhysicalPath.Bypass());
            var report = await LinkCause.FindAsync(options, ct).ConfigureAwait(false);
            logger.LogError("{Config}: the tunnel carries nothing: {Text} ({Cause})", config, report.Text, report.Cause);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Config}: where the tunnel is broken was not found", config);
        }
    }

    // The address the tunnel dials now; none while it dials a carrier on loopback.
    private IPAddress? Dialled(string config)
    {
        return uapi.TryGetEndpoint(config) is { } running
            && IPAddress.TryParse(Host(running).Trim('[', ']'), out var address)
            && !IPAddress.IsLoopback(address)
                ? address
                : null;
    }

    private static async Task<IPAddress?> AddressAsync(string host, CancellationToken ct) =>
        TunnelEndpoint.Ordered(await TunnelEndpoint.ResolveAsync(host, ct).ConfigureAwait(false)).FirstOrDefault();

    private bool Carried(string config)
    {
        return uapi.TryGetEndpoint(config) is { } running
            && IPAddress.TryParse(Host(running), out var address)
            && IPAddress.IsLoopback(address);
    }

    // Asks the server of a tunnel carried inside a websocket where its front stands now; true when it offers none any
    // more, so no carrier brings the tunnel back.
    private async Task<bool> FrontGoneAsync(string config, CancellationToken ct)
    {
        if (!Carried(config))
        {
            return false;
        }

        try
        {
            var text = await store.GetConfigTextAsync(config, ct).ConfigureAwait(false);

            return await new ServerOffers(store, OfferNote).FrontAsync(config, text, ct).ConfigureAwait(false) is null;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Config}: its server could not be asked whether it still offers a websocket front", config);

            return false;
        }
    }

    // Resolves the endpoint a config declares. A host that is already an address resolves to itself, which costs
    // one rung and nothing else.
    private static async Task<string?> ResolveEndpointAsync(string endpoint, IPAddress? current, CancellationToken ct)
    {
        if (TunnelEndpoint.Parse(endpoint) is not { } target)
        {
            return null;
        }

        var addresses = await TunnelEndpoint.ResolveAsync(target.Host, ct).ConfigureAwait(false);
        var address = current?.AddressFamily == AddressFamily.InterNetworkV6
            ? addresses.FirstOrDefault(ip => ip.Equals(current))
            : addresses.FirstOrDefault(ip => ip.AddressFamily == AddressFamily.InterNetwork);
        return address is null ? null : new IPEndPoint(address, target.Port).ToString();
    }

    // The host half of a "host:port", brackets and all; an address that carries none is returned whole.
    private static string Host(string endpoint)
    {
        var colon = endpoint.LastIndexOf(':');
        return colon <= 0 ? endpoint : endpoint[..colon];
    }

    // Gas any other per-tunnel service before raising this target, so two adapters never fight over routes (#168).
    // Writes the link to the journal: a line a minute while it runs, and a warning when it starts or stops
    // re-establishing the session.
    private void LogLink(string member, LinkReading reading)
    {
        var churning = reading.Churning;
        if (churning != _churnLogged)
        {
            _churnLogged = churning;
            if (churning)
            {
                // Loud enough to survive the default capture floor: this is the record a transient outage leaves.
                logger.LogError("{Member}: the session is re-established {Rate} times a minute, so the link carries almost nothing", member, reading.HandshakesPerMinute);
            }
            else
            {
                logger.LogInformation("{Member}: the session stopped re-establishing", member);
            }
        }

        var now = DateTimeOffset.UtcNow;
        if (now - _linkLoggedAt < _linkLogInterval)
        {
            return;
        }

        _linkLoggedAt = now;
        logger.LogInformation("{Member}: link {Link}", member, reading.Describe(_meter.ChurnPerMinute));
    }

    // Starts this session's loss probe: a target inside the tunnel is echoed every few seconds, and what fails to come
    // back is the loss the screen shows. The resolvers follow the peer, which a configuration carving out the
    // local networks routes out of the tunnel: nothing answers there, and the session then measures nothing at all.
    private async Task MonitorPeerAsync(string config, CancellationToken ct)
    {
        var peer = _linkedPeer;
        var place = await SignalForAsync(config, ct).ConfigureAwait(false);
        var text = peer is null ? await store.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? string.Empty : string.Empty;
        var addresses = peer?.Addresses ?? WgConfigEditor.GetAddresses(text);
        var servers = peer?.Dns ?? WgConfigEditor.GetDns(text);
        _meter.ChurnPerMinute = LinkHealth.ChurnPerMinuteFor(peer?.RekeySeconds ?? WgConfigEditor.GetRekeyAfterSeconds(text));
        var probe = new LinkLossProbe(LinkLossProbe.Targets(addresses, servers), echo: TunnelEcho.From(addresses));
        _lossRun = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = _lossRun.Token;
        _loss = probe;
        control.SetProbe(probe);
        _ = Task.Run(() => probe.RunAsync(token), token);
        _ = Task.Run(() => MonitorProtectionAsync(config, token), token);
        var offers = broker.ConnectedOffers;
        var updates = new SemaphoreSlim(1, 1);
        void Received(string name)
        {
            if (name == config && !token.IsCancellationRequested)
            {
                _ = Task.Run(() => FollowOfferAsync(config, offers, updates, token), token);
            }
        }

        _connectedOffers = offers;
        _received = Received;
        offers.Received += Received;
        if (peer is null)
        {
            StartSignal(config, place, token);
            broker.RefreshConnectedOffer(config, token);
        }

        Received(config);
    }

    private void StopLossProbe()
    {
        if (_connectedOffers is { } offers)
        {
            offers.Received -= _received;
            _connectedOffers = null;
            _received = null;
        }

        lock (_signalGate)
        {
            _lossRun?.Cancel();
            StopSignal();
        }

        _lossRun?.Dispose();
        _lossRun = null;
        _loss = null;
        control.SetProbe(null);
    }

    // Listens for the signal of the server of this session to disconnect, at the addresses the tunnel gave the
    // machine.
    private async Task<SignalPlace?> SignalForAsync(string config, CancellationToken ct)
    {
        if (_linkedPeer is not null)
        {
            return null;
        }

        var scoped = store;
        var text = await scoped.GetConfigTextAsync(config, ct).ConfigureAwait(false) ?? string.Empty;
        var offer = await ServerOfferStore.ReadAsync(scoped, config, text, ct).ConfigureAwait(false);
        var transport = await ClientProfileSettings.TransportAsync(scoped, config, ct).ConfigureAwait(false);
        return TunnelSignal.Of(offer, text, Ipv6Plan.Enabled(transport, text), transport?.AllowSignal ?? true);
    }

    private async Task FollowOfferAsync(
        string config,
        ServerOffers offers,
        SemaphoreSlim updates,
        CancellationToken ct)
    {
        try
        {
            await updates.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (offers != broker.ConnectedOffers || ct.IsCancellationRequested)
                {
                    return;
                }

                if (_linkedPeer is { } peer)
                {
                    var scoped = store;
                    var removed = await LinkedVpn.IsRemovedAsync(scoped, config, peer.Id, ct).ConfigureAwait(false);
                    if (removed && !ct.IsCancellationRequested && offers == broker.ConnectedOffers
                        && ReferenceEquals(peer, _linkedPeer) && control.ActiveVpnNodeFor(config)?.Id == peer.Id)
                    {
                        var choices = VpnNodeSelections.For(scoped);
                        var selected = choices.Get(config);
                        if (selected is null || selected.Id == peer.Id)
                        {
                            choices.ClearManual(config, selected);
                            control.ApplyVpnSelection(true);
                        }
                    }

                    return;
                }

                var reply = RuntimeSnapshotPipe.Send(config, RuntimeSnapshotPipe.OpOffer, logger);
                if (reply == "ok" && !ct.IsCancellationRequested)
                {
                    var wanted = await SignalForAsync(config, ct).ConfigureAwait(false);
                    if (offers == broker.ConnectedOffers)
                    {
                        StartSignal(config, wanted, ct);
                    }
                }

                if (offers == broker.ConnectedOffers)
                {
                    await control.ConfirmOriginalAsync(config, ReadOriginalAsync, ct).ConfigureAwait(false);
                }
            }
            finally
            {
                updates.Release();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Config}: could not refresh live service addresses", config);
        }

        async Task<VpnPriorityEntry?> ReadOriginalAsync(CancellationToken token)
        {
            var scoped = store;
            var pid = _sessionPid;
            var transport = await RunningTransportState.ReadAsync(scoped, config, serviceManager, logger, token, pid).ConfigureAwait(false);
            if (transport is not { Reference: null })
            {
                return null;
            }

            var node = await LinkedVpn.ConfirmOriginalAsync(scoped, config, transport, token).ConfigureAwait(false);
            return node is not null && !token.IsCancellationRequested && offers == broker.ConnectedOffers
                && ReferenceEquals(scoped, store) && pid == _sessionPid && serviceManager.QueryPid(config) == pid
                ? node : null;
        }
    }

    private void StartSignal(string config, SignalPlace? place, CancellationToken ct)
    {
        lock (_signalGate)
        {
            if (ct.IsCancellationRequested || TunnelSignal.Same(_listening, place))
            {
                return;
            }

            StopSignal();
            if (place is null)
            {
                return;
            }

            _listening = place;
            Listen(config, place, ct);
        }
    }

    private void Listen(string config, SignalPlace place, CancellationToken ct)
    {
        var run = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var session = run.Token;
        _signalRun = run;
        _ = Task.Run(
            () => ServerSignal.ListenAsync(place, () => ServerAskedDownAsync(config, session),
                (message, ex) => OfferNote($"{config}: {message}", ex), session, () =>
                {
                    broker.RefreshConnectedOffer(config, session);
                    return Task.CompletedTask;
                }),
            CancellationToken.None);
    }

    // Ends the listener with the session it stood for.
    private void StopSignal()
    {
        _signalRun?.Cancel();
        _signalRun?.Dispose();
        _signalRun = null;
        _listening = null;
    }

    // Takes the machine off the tunnel on the signal of its server, the way its user does.
    private Task ServerAskedDownAsync(string config, CancellationToken session)
    {
        if (session.IsCancellationRequested || !control.Running)
        {
            return Task.CompletedTask;
        }

        var selections = VpnNodeSelections.For(store);
        selections.Clear(config);
        logger.LogInformation("{Config}: disconnecting on the signal of the server", config);
        if (!roster.ServerAskedDown(config))
        {
            control.SetRunning(false);
        }

        return Task.CompletedTask;
    }

    private void ReapForeignTunnels(IReadOnlyCollection<string> keep)
    {
        var reaped = InstallerMaintenance.ReapTransientServices(keep.Select(TunnelDevice.NameOf));
        if (reaped.Count > 0)
        {
            logger.LogInformation("removed {Count} tunnel(s) left over from an earlier run ({Names}), so they cannot fight over the routes", reaped.Count, string.Join(", ", reaped));
            reconciler.Reconcile(keep: keep);
        }
    }

    private void Stop(string member)
    {
        control.SetHandshakeAge(-1);
        _meter.Reset();
        _loss?.Reset();
        _churnLogged = false;
        control.SetLink(LinkReading.Empty);

        if (string.IsNullOrEmpty(member))
        {
            return;
        }

        StopService(member);
        serviceManager.DeleteService(member);
        AwaitCleanup(member);
        reconciler.Reconcile(member);
        if (string.Equals(_launched, member, StringComparison.Ordinal))
        {
            _launched = string.Empty;
        }
    }

    // Stops the tunnel and leaves the service installed for the next retry.
    private void Halt(string member)
    {
        if (string.IsNullOrEmpty(member))
        {
            return;
        }

        StopService(member);
        AwaitCleanup(member);
        reconciler.Reconcile(member);
    }

    // Waits until the tunnel process has taken down what its session changed.
    private void AwaitCleanup(string member)
    {
        var waited = TunnelTurn.WaitFree(TunnelPaths.TurnFile(member), _cleanupWait);
        if (waited is null)
        {
            logger.LogWarning("{Member}: the tunnel process has not taken its routes, firewall rules and DNS changes down in {Sec}s, so the agent takes them down alongside it", member, (int)_cleanupWait.TotalSeconds);
            return;
        }

        if (waited > TimeSpan.Zero)
        {
            logger.LogDebug("{Member}: the tunnel process took its routes, firewall rules and DNS changes down {Ms} ms after its service stopped", member, (int)waited.Value.TotalMilliseconds);
        }
    }

    private async Task<int> StartServiceAsync(string member, CancellationToken ct)
    {
        try
        {
            return await serviceManager.StartQuietAsync(member, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return 0;
        }
    }

    // Stops the tunnel service.
    private void StopService(string member)
    {
        var serviceName = TunnelPaths.ServiceName(member);
        using var service = new ServiceStatusWatch(serviceName);
        SendStop(service.Read());
        var watch = Stopwatch.StartNew();
        var nextStop = _stopRetry;
        while (watch.Elapsed < _stopTimeout)
        {
            var status = service.Read();
            if (Stopped(status))
            {
                return;
            }

            var now = watch.Elapsed;
            if (now >= nextStop)
            {
                SendStop(status);
                nextStop = now + _stopRetry;
            }

            var recheck = nextStop < _stopTimeout ? nextStop : _stopTimeout;
            var wait = recheck - watch.Elapsed;
            if (wait > TimeSpan.Zero)
            {
                service.Wait(wait);
            }
        }

        var finalStatus = service.Read();
        if (!Stopped(finalStatus))
        {
            KillService(member);
        }

        bool Stopped(ServiceStatusWatch.Snapshot? status)
        {
            return status is { State: ServiceStatusWatch.State.Stopped } ||
                status is null && serviceManager.QueryState(member) is ("STOPPED" or "ABSENT");
        }

        void SendStop(ServiceStatusWatch.Snapshot? status)
        {
            var starting = status is { State: ServiceStatusWatch.State.StartPending } ||
                status is null && serviceManager.IsStarting(member);
            if (starting)
            {
                RuntimeSnapshotPipe.CancelStartupAsync(member, logger).GetAwaiter().GetResult();
            }

            serviceManager.StopQuiet(member);
        }
    }

    private void KillService(string member)
    {
        var pid = serviceManager.QueryPid(member);
        if (pid == 0)
        {
            logger.LogWarning("{Member}: the tunnel did not stop in {Sec}s and its process is already gone; nothing left to end", member, (int)_stopTimeout.TotalSeconds);
            return;
        }

        try
        {
            using (var self = Process.GetCurrentProcess())
            using (var process = Process.GetProcessById((int)pid))
            {
                // The tunnel service runs our own image; a recycled pid must not have its tree killed.
                if (!string.Equals(process.MainModule?.FileName, self.MainModule?.FileName, StringComparison.OrdinalIgnoreCase))
                {
                    logger.LogWarning("{Member}: process {Pid} is now {Name}, not our tunnel, so it is left alone", member, pid, process.ProcessName);
                    return;
                }

                logger.LogWarning("{Member}: the tunnel did not stop in {Sec}s, ending process {Pid} by force; this also drops its firewall protection", member, (int)_stopTimeout.TotalSeconds, pid);
                serviceManager.KeepDown(member);
                process.Kill(entireProcessTree: true);
                process.WaitForExit(5000);
            }
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException)
        {
            logger.LogInformation("{Member}: process {Pid} ended on its own while it was being stopped", member, pid);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Member}: process {Pid} could not be ended; the next connect may find the old tunnel still there", member, pid);
        }
    }

    private static async Task DelayAsync(TimeSpan delay, CancellationToken ct)
    {
        try
        {
            await Task.Delay(delay, ct);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
