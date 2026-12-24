using AmneziaGeo.Decl;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Applies persisted logging settings in each Windows process.
/// </summary>
internal sealed class LogLevelWatcher
{
    internal const string SettingKey = "log-level";
    internal const string ChangeName = @"Global\AmneziaGeo.Logging.Changed";
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryInterval = TimeSpan.FromSeconds(5);

    private readonly IStateStore _store;
    private readonly LogLevelController _controller;
    private readonly ILogger<LogLevelWatcher> _logger;
    private readonly SemaphoreSlim _apply = new(1, 1);

    /// <summary>
    /// ctor
    /// </summary>
    public LogLevelWatcher(IStateStore store, LogLevelController controller, ILogger<LogLevelWatcher> logger)
    {
        _store = store;
        _controller = controller;
        _logger = logger;
    }

    internal static bool HandlesSetting(string key)
    {
        return key is SettingKey or RouteLog.SettingKey;
    }

    internal async Task<(bool Loaded, bool Changed)> ApplyAsync(CancellationToken ct = default)
    {
        await _apply.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var token = await _store.GetSettingAsync(SettingKey, ct).ConfigureAwait(false);
            var routeLog = await _store.GetSettingAsync(RouteLog.SettingKey, ct).ConfigureAwait(false);
            var levelChanged = token != _controller.Current && LogLevelController.IsValid(token);
            if (levelChanged)
            {
                _controller.Set(token);
            }

            var routingEnabled = routeLog?.Trim().ToLowerInvariant() is "true" or "on" or "1" or "yes";
            var routingChanged = routingEnabled != RouteLog.Enabled;
            RouteLog.Enabled = routingEnabled;
            return (true, levelChanged || routingChanged);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Could not read the saved logging settings");
            return (false, false);
        }
        finally
        {
            _apply.Release();
        }
    }

    internal async Task<string> ReplyAsync(CancellationToken ct)
    {
        var (loaded, _) = await ApplyAsync(ct).ConfigureAwait(false);
        return loaded ? "\"ok\"" : "null";
    }

    internal async Task WatchAgentAsync(string signalName, Action announce, CancellationToken ct)
    {
        var gate = new Lock();
        var wake = new SemaphoreSlim(0, 1);
        using var listener = SettingChangeSignal.Listen(signalName, Wake, _logger);
        try
        {
            var (loaded, _) = await ApplyAsync(ct).ConfigureAwait(false);
            if (loaded)
            {
                announce();
            }

            while (!ct.IsCancellationRequested)
            {
                var interval = loaded ? ReconcileInterval : RetryInterval;
                var signaled = await wake.WaitAsync(interval, ct).ConfigureAwait(false);
                var (read, changed) = await ApplyAsync(ct).ConfigureAwait(false);
                if (read && (changed || signaled || !loaded))
                {
                    announce();
                }

                loaded = read;
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }

        void Wake()
        {
            lock (gate)
            {
                if (wake.CurrentCount == 0)
                {
                    wake.Release();
                }
            }
        }
    }

    internal async Task ReconcileTunnelAsync(bool loaded, CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var interval = loaded ? ReconcileInterval : RetryInterval;
                await Task.Delay(interval, ct).ConfigureAwait(false);
                (loaded, _) = await ApplyAsync(ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}

/// <summary>
/// Watches the Windows agent's logging settings.
/// </summary>
internal sealed class LogLevelBackgroundWatcher : BackgroundService
{
    private readonly LogLevelWatcher _settings;
    private readonly AgentStatusBroker _broker;

    /// <summary>
    /// ctor
    /// </summary>
    public LogLevelBackgroundWatcher(LogLevelWatcher settings, AgentStatusBroker broker)
    {
        _settings = settings;
        _broker = broker;
    }

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        return _settings.WatchAgentAsync(LogLevelWatcher.ChangeName, _broker.AnnounceLogSettings, stoppingToken);
    }
}
