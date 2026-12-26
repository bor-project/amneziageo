using System.Net;
using System.Net.NetworkInformation;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Manages Windows tethering and reports availability to open client windows.
/// </summary>
internal sealed class WindowsHotspotService : BackgroundService
{
    private readonly SettingsStore _settings;
    private readonly RouteManager _routes;
    private readonly ServiceManager _services;
    private readonly ResolverHolder _resolver;
    private readonly AgentControl _control;
    private readonly ILogger<WindowsHotspotService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public WindowsHotspotService(
        SettingsStore settings,
        RouteManager routes,
        ServiceManager services,
        ResolverHolder resolver,
        AgentControl control,
        ILogger<WindowsHotspotService> logger)
    {
        _settings = settings;
        _routes = routes;
        _services = services;
        _resolver = resolver;
        _control = control;
        _logger = logger;
    }

    internal const string ChangeName = @"Global\AmneziaGeo.Hotspot.Changed";
    private const int HealthIntervalMs = 5_000;
    private const int RetryIntervalMs = 30_000;
    private const int ReconcileIntervalMs = 120_000;
    private const int SettingsBatchMs = 350;

    [Flags]
    private enum Refresh
    {
        None = 0,
        Settings = 1,
        Availability = 2,
    }

    // Polls the sharing is given to settle on the connection asked for before the point is raised again. The
    // gateway of a tunnel swap is gone for a few seconds and back, and a point raised again on every such blink
    // drops its clients and wears the sharing stack down, so only a carrier that stays wrong this long moves it.
    private const int StaleTicks = 6;

    // Times the point is raised again over a sharing that will not move, before it is only reported.
    private const int StaleRepairs = 3;

    // Polls a sharing with no resolver of its own is given before it is put through a stop and a start.
    private const int WedgeTicks = 4;

    // Times a sharing with no resolver is put through a stop and a start, before it is only reported.
    private const int WedgeRepairs = 3;

    // Service the sharing runs as, and the port its resolver answers on.
    private const string SharingService = "SharedAccess";

    // Polls between two askings of the sharing, so a sharing that is slow to answer is not asked every tick, and
    // polls a sharing that has just been raised is given before it is asked at all.
    private const int ResolveTicks = 6;
    private const int SettleTicks = 3;

    private static readonly HotspotOptions Disabled = new();
    private static readonly bool PlatformSupported = OperatingSystem.IsWindowsVersionAtLeast(10, 0, 19041);
    private readonly Lock _refreshLock = new();
    private readonly SemaphoreSlim _wake = new(0, 1);
    private Refresh _pending;
    private HotspotOptions _wanted = Disabled;
    private HotspotOptions _applied = Disabled;
    private int _windows;

    internal static bool HandlesSetting(string key)
    {
        return key is SettingKeys.ShareMode or SettingKeys.HotspotSsid or SettingKeys.HotspotPassword or SettingKeys.HotspotBand;
    }

    internal void AttachUi()
    {
        if (Interlocked.Increment(ref _windows) == 1)
        {
            Request(Refresh.Settings | Refresh.Availability);
        }
    }

    internal void DetachUi()
    {
        if (Interlocked.Decrement(ref _windows) == 0)
        {
            Request(Refresh.None);
        }
    }

    internal void RequestSettingsRefresh()
    {
        Request(Refresh.Settings);
    }

    private void Request(Refresh reason)
    {
        lock (_refreshLock)
        {
            _pending |= reason;
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
    }

    private Refresh TakeRequests()
    {
        lock (_refreshLock)
        {
            var pending = _pending;
            _pending = Refresh.None;
            return pending;
        }
    }

    private void OnNetworkChanged()
    {
        if (!Running)
        {
            Request(Refresh.Availability);
        }
    }

    private int _stale;
    private int _repairs;
    private int _wedge;
    private int _recycles;
    private int _resolveTicks;
    private bool _wasRunning;

    // Name the point of this agent carries. A point under any other name was raised by the user through Windows
    // itself and is never touched here.
    private string _raisedSsid = string.Empty;

    // Connection the point was raised over. It moves onto the gateway when that comes up and back off it when
    // it goes, and a point standing over the wrong one carries its clients out past the rules of this machine.
    private string _carrier = string.Empty;

    /// <summary>
    /// Whether the access point is up.
    /// </summary>
    public bool Running { get; private set; }

    /// <summary>
    /// Why the access point is down; empty while it holds.
    /// </summary>
    public string Error { get; private set; } = string.Empty;

    /// <summary>
    /// Whether this machine can raise an access point.
    /// </summary>
    public bool Supported { get; private set; }

    /// <summary>
    /// What stands in the way; empty while nothing does.
    /// </summary>
    public string Reason { get; private set; } = PlatformSupported ? HotspotReasons.Ready : HotspotReasons.NoPlatform;

    /// <summary>
    /// Band the access point took.
    /// </summary>
    public string BandActual { get; private set; } = string.Empty;

    /// <summary>
    /// Devices on the access point right now.
    /// </summary>
    public int Clients { get; private set; }

    /// <summary>
    /// How many devices the access point admits.
    /// </summary>
    public int MaxClients { get; private set; }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        if (!PlatformSupported)
        {
            return;
        }

        using var listener = SettingChangeSignal.Listen(ChangeName, RequestSettingsRefresh, _logger);
        _control.NetworkChanged += OnNetworkChanged;
        try
        {
            await RunAsync(stoppingToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }
        finally
        {
            _control.NetworkChanged -= OnNetworkChanged;
            await StopOnShutdownAsync().ConfigureAwait(false);
        }
    }

    private async Task RunAsync(CancellationToken ct)
    {
        var nextSettings = 0L;
        var nextStatus = 0L;
        var nextNetworkRetry = 0L;
        while (!ct.IsCancellationRequested)
        {
            var requests = TakeRequests();
            if (Running && (requests & Refresh.Settings) != 0)
            {
                await Task.Delay(SettingsBatchMs, ct).ConfigureAwait(false);
                requests |= TakeRequests();
            }

            var now = Environment.TickCount64;
            var previous = Status();
            var optionsChanged = false;
            if ((requests & Refresh.Settings) != 0 || now >= nextSettings)
            {
                var (loaded, changed) = await ReloadSettingsAsync(ct).ConfigureAwait(false);
                var interval = loaded ? ReconcileIntervalMs : HealthIntervalMs;
                nextSettings = now + interval;
                optionsChanged = changed;
            }

            var visible = Volatile.Read(ref _windows) > 0;
            var availabilityChanged = (requests & Refresh.Availability) != 0;
            var healthDue = now >= nextStatus;
            if (Managing())
            {
                var networkRetry = availabilityChanged && !Running && now >= nextNetworkRetry;
                if (optionsChanged || healthDue || networkRetry)
                {
                    await RefreshStatusAsync(healthDue, ct).ConfigureAwait(false);
                    var refreshed = Environment.TickCount64;
                    var interval = StatusInterval();
                    nextStatus = refreshed + interval;
                    nextNetworkRetry = refreshed + HealthIntervalMs;
                }
            }
            else
            {
                Error = string.Empty;
                if (visible && (availabilityChanged || healthDue))
                {
                    await RefreshStatusAsync(false, ct).ConfigureAwait(false);
                    nextStatus = Environment.TickCount64 + ReconcileIntervalMs;
                }
            }

            if (previous != Status() || (requests & Refresh.Settings) != 0)
            {
                _control.SignalStatus();
            }

            var deadline = Managing() || visible ? Math.Min(nextSettings, nextStatus) : nextSettings;
            var remaining = (int)Math.Max(0, deadline - Environment.TickCount64);
            await _wake.WaitAsync(remaining, ct).ConfigureAwait(false);
        }
    }

    private bool Managing()
    {
        return _wanted.Wanted || _raisedSsid.Length > 0;
    }

    private int StatusInterval()
    {
        if (Running || Error == HotspotReasons.GatewayPending)
        {
            return HealthIntervalMs;
        }

        return Managing() ? RetryIntervalMs : ReconcileIntervalMs;
    }

    private (bool Supported, string Reason, bool Running, string Error, string Band, int Clients, int MaxClients) Status()
    {
        return (Supported, Reason, Running, Error, BandActual, Clients, MaxClients);
    }

    private async Task<(bool Loaded, bool Changed)> ReloadSettingsAsync(CancellationToken ct)
    {
        try
        {
            var wanted = Disabled;
            if (await _settings.HotspotEnabledAsync(ct).ConfigureAwait(false))
            {
                var current = await _settings.LoadAsync(ct).ConfigureAwait(false);
                wanted = current.Hotspot();
            }

            var changed = wanted != _wanted;
            _wanted = wanted;
            return (true, changed);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not read the access point settings");
            return (false, false);
        }
    }

    private async Task RefreshStatusAsync(bool checkHealth, CancellationToken ct)
    {
        try
        {
            if (Managing())
            {
                await ApplyAsync(_wanted, checkHealth, ct).ConfigureAwait(false);
            }
            else
            {
                await ProbeAsync().ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _logger.LogWarning(ex, "Could not refresh the access point status");
            Error = ex.Message;
        }
    }

    private async Task ApplyAsync(HotspotOptions wanted, bool checkHealth, CancellationToken ct)
    {
        if (!wanted.Wanted)
        {
            await MoveAsync(wanted, ct).ConfigureAwait(false);
            _applied = Disabled;
            _stale = 0;
            _repairs = 0;
            _wedge = 0;
            _recycles = 0;
            _wasRunning = false;
            Idle();
            return;
        }

        if (!Wireless())
        {
            Supported = false;
            Reason = HotspotReasons.NoAdapter;
            Idle();
            return;
        }

        var state = await WindowsTethering.ReadAsync(_raisedSsid).ConfigureAwait(false);
        Take(state);
        if (!Running && Supported)
        {
            _raisedSsid = string.Empty;
            _carrier = string.Empty;
        }

        if (state.ManagedByWindows)
        {
            Error = HotspotReasons.WindowsActive;
            return;
        }

        var carrier = WindowsTethering.Carrier();
        var moved = Running && _raisedSsid.Length > 0 && !string.Equals(carrier, _carrier, StringComparison.Ordinal);
        if (moved)
        {
            _logger.LogDebug("the sharing stands over '{Carrier}' while '{Wanted}' is away; a gateway that comes back takes it over without the point being touched", carrier, _carrier);
        }

        if (Running && !_wasRunning)
        {
            _resolveTicks = SettleTicks;
        }

        if (checkHealth || !Running)
        {
            if (!Running || _raisedSsid.Length == 0 || (Carried(carrier) && !moved))
            {
                _stale = 0;
                _repairs = 0;
            }
            else
            {
                _stale++;
            }

            var resolves = await ResolvesAsync(ct).ConfigureAwait(false);
            if (!Running || _raisedSsid.Length == 0 || resolves is true)
            {
                _wedge = 0;
                if (resolves is true)
                {
                    _recycles = 0;
                }
            }
            else if (resolves is false)
            {
                _wedge++;
            }
        }

        _wasRunning = Running;
        var stuck = _stale >= StaleTicks && _repairs < StaleRepairs;
        var wedged = _wedge >= WedgeTicks && _recycles < WedgeRepairs;
        if (wanted != _applied || Running != wanted.Wanted || stuck || wedged)
        {
            if (stuck)
            {
                _stale = 0;
                _repairs++;
                _logger.LogWarning("the sharing has stood over '{Carrier}' instead of '{Wanted}' for too long, so its clients leave past the rules of this machine; the point is raised again over the gateway", carrier, _carrier);
            }

            if (wedged)
            {
                await RecycleAsync(ct).ConfigureAwait(false);
            }

            await MoveAsync(wanted, ct).ConfigureAwait(false);
            if (Error.Length == 0)
            {
                _applied = wanted;
            }

            var refreshed = await WindowsTethering.ReadAsync(_raisedSsid).ConfigureAwait(false);
            Take(refreshed);
        }
    }

    // Takes the point down and puts the sharing through a stop and a start, leaving the point to be raised
    // again on the settings that follow.
    private async Task RecycleAsync(CancellationToken ct)
    {
        _wedge = 0;
        _stale = 0;
        _repairs = 0;
        _recycles++;
        _logger.LogWarning("the sharing hands its clients no resolver, so the names they look up go nowhere while bare addresses still travel; the sharing is put through a stop and a start");
        var stopped = await WindowsTethering.StopAsync(_raisedSsid, ct).ConfigureAwait(false);
        _raisedSsid = string.Empty;
        _carrier = string.Empty;
        if (stopped && !await Task.Run(() => _services.Recycle(SharingService), ct).ConfigureAwait(false))
        {
            _logger.LogWarning("the sharing did not come back up after a stop and a start");
        }
    }

    // Raises the point or takes it down, whichever the settings now ask for.
    private async Task MoveAsync(HotspotOptions options, CancellationToken ct)
    {
        if (!options.Wanted)
        {
            if (_raisedSsid.Length > 0)
            {
                await WindowsTethering.StopAsync(_raisedSsid, ct).ConfigureAwait(false);
                _logger.LogInformation("the access point is down");
            }

            _raisedSsid = string.Empty;
            _carrier = string.Empty;
            Error = string.Empty;
            return;
        }

        var required = await PrepareGatewayAsync(ct).ConfigureAwait(false);
        var fault = await WindowsTethering.StartAsync(options.Ssid, options.Password, options.Band, _raisedSsid, required, ct).ConfigureAwait(false);
        if (fault == HotspotReasons.GatewayPending)
        {
            Error = fault;
            _logger.LogWarning("Waiting for the VPN gateway before sharing the connection");
            return;
        }

        if (fault.Length == 0)
        {
            _raisedSsid = options.Ssid;
            _carrier = WindowsTethering.Carrier();
            Error = string.Empty;
            _logger.LogInformation("the access point '{Ssid}' is up, shared over '{Carrier}'", options.Ssid, _carrier);
            return;
        }

        Error = fault;
        _logger.LogWarning("the access point did not come up: {Fault}", fault);
    }

    private async Task<bool> PrepareGatewayAsync(CancellationToken ct)
    {
        var carrier = _resolver.Current;
        var name = carrier?.RunningTarget ?? carrier?.Target;
        if (string.IsNullOrEmpty(name))
        {
            return false;
        }

        var requested = await RuntimeSnapshotPipe.PrepareHotspotAsync(name, _logger, ct).ConfigureAwait(false);
        if (!requested)
        {
            return false;
        }

        for (var attempt = 0; attempt < 30; attempt++)
        {
            if (WindowsTethering.Carrier() == WindowsTethering.GatewayProfile)
            {
                break;
            }

            await Task.Delay(100, ct).ConfigureAwait(false);
        }

        return true;
    }

    private void Take(TetheringState state)
    {
        Supported = state.Supported;
        Reason = state.Reason;
        Running = state.Running;
        Clients = state.Clients;
        MaxClients = state.MaxClients;
        BandActual = state.Band;
    }

    private void Idle()
    {
        Running = false;
        Clients = 0;
        BandActual = string.Empty;
    }

    // Reads whether this machine raises a point at all while none is asked for, so the switch that asks for one
    // is not locked by an answer nothing ever filled in.
    private async Task ProbeAsync()
    {
        if (!Wireless())
        {
            Supported = false;
            Reason = HotspotReasons.NoAdapter;
            return;
        }

        var state = await WindowsTethering.ReadAsync(string.Empty).ConfigureAwait(false);
        Supported = state.Supported;
        Reason = state.Reason;
    }

    // The cheapest of the three checks, and the only one that does not reach into Windows.
    private static bool Wireless()
    {
        return NetworkInterface.GetAllNetworkInterfaces()
            .Any(nic => nic.NetworkInterfaceType == NetworkInterfaceType.Wireless80211);
    }

    // Whether the clients of the point are handed a resolver. It is told by the sharing itself: asked for a lease,
    // the sharing answers with the offer its clients get, and that offer names the resolver. Wedged, it answers
    // nothing while the point stands, and the clients keep their addresses without a resolver - bare addresses
    // still travel, names go nowhere.
    private async Task<bool?> ResolvesAsync(CancellationToken ct)
    {
        if (!Running || _raisedSsid.Length == 0)
        {
            _resolveTicks = 0;
            return true;
        }

        if (_resolveTicks > 0)
        {
            _resolveTicks--;
            return null;
        }

        _resolveTicks = ResolveTicks;
        var resolves = !IPAddress.TryParse(HotspotGateway.Scope(), out var scope)
            || await HotspotDhcpProbe.OffersResolverAsync(scope, ct).ConfigureAwait(false);
        if (!resolves)
        {
            _logger.LogWarning("the sharing offers the clients of the point no resolver, so their names go nowhere while bare addresses still travel");
        }

        return resolves;
    }

    // Whether the sharing carries the point out over the connection named. Raising the point over a
    // connection is asked for and not answered: the sharing can keep the one it stood on before and say
    // nothing. What it took shows in forwarding, which it turns on for the pair it bridges and nothing
    // else on this machine does. A name no adapter carries - the Wi-Fi profile is named after its
    // network - is taken as carried, so only the gateway is ever put back.
    private bool Carried(string carrier)
    {
        var index = _routes.FindInterfaceIndex(carrier);
        return index is null || _routes.Forwards(index.Value);
    }

    // The point does not outlive the agent: a machine left tethering after the service stopped would carry its
    // clients out with no tunnel behind them.
    private async Task StopOnShutdownAsync()
    {
        if (_raisedSsid.Length == 0)
        {
            return;
        }

        try
        {
            await WindowsTethering.StopAsync(_raisedSsid, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "the access point did not come down cleanly");
        }
        finally
        {
            Running = false;
        }
    }
}
