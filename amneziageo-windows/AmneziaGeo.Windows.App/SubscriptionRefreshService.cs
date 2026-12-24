using AmneziaGeo.Geo;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Re-reads the subscriptions whose interval has run out. A subscription lives on the open internet,
/// so this runs whether or not a tunnel is up.
/// </summary>
internal sealed class SubscriptionRefreshService : BackgroundService
{
    internal const string ChangeName = @"Global\AmneziaGeo.SubscriptionSources.Changed";
    private readonly SettingsStore _settingsStore;
    private readonly AgentStatusBroker _broker;
    private readonly ScopedStoreFactory _stores;
    private readonly AgentControl _control;
    private readonly ILogger<SubscriptionRefreshService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public SubscriptionRefreshService(
        SettingsStore settingsStore,
        AgentStatusBroker broker,
        ScopedStoreFactory stores,
        AgentControl control,
        ILogger<SubscriptionRefreshService> logger)
    {
        _settingsStore = settingsStore;
        _broker = broker;
        _stores = stores;
        _control = control;
        _logger = logger;
    }

    // The timer only asks whose interval has run out; the interval itself is the panel's or the setting's.
    private static readonly TimeSpan _tick = TimeSpan.FromMinutes(15);
    private static readonly TimeSpan _afterFailure = TimeSpan.FromHours(1);

    protected override Task ExecuteAsync(CancellationToken ct)
    {
        var changes = WatchChangesAsync(ct);
        var scheduled = RefreshScheduledAsync(ct);
        return Task.WhenAll(changes, scheduled);
    }

    private async Task WatchChangesAsync(CancellationToken ct)
    {
        var monitor = new LinkedChangeMonitor();
        _stores.SubscriptionSourcesChanged += monitor.SignalChange;
        _control.NetworkChanged += monitor.SignalChange;
        using var settings = SettingChangeSignal.Listen(ChangeName, monitor.SignalChange, _logger);
        try
        {
            await monitor.RunScheduledAsync(_broker.WatchLinkedChangesAsync,
                ex => _logger.LogWarning(ex, "subscription notifications could not be checked"), ct).ConfigureAwait(false);
        }
        finally
        {
            _control.NetworkChanged -= monitor.SignalChange;
            _stores.SubscriptionSourcesChanged -= monitor.SignalChange;
        }
    }

    private async Task RefreshScheduledAsync(CancellationToken ct)
    {
        var initial = true;
        while (!ct.IsCancellationRequested)
        {
            var delay = _tick;
            try
            {
                var settings = await _settingsStore.LoadAsync(ct).ConfigureAwait(false);
                if (settings.SubscriptionAutoRefresh)
                {
                    await _broker.AutoRefreshConfigurationsAsync(settings.SubscriptionRefreshIntervalHours, initial, ct).ConfigureAwait(false);
                    initial = false;
                }
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "the subscriptions could not be re-read; the configurations already there keep working, next attempt in an hour");
                delay = _afterFailure;
            }

            try
            {
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
