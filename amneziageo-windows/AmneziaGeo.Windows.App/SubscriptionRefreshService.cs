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
    private readonly SemaphoreSlim _scheduleChanged = new(0, 1);
    private readonly Lock _scheduleGate = new();
    private readonly AsyncLocal<bool> _refreshing = new();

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

    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromHours(1);

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        var monitor = new LinkedChangeMonitor();
        _stores.SubscriptionSourcesChanged += Changed;
        _control.NetworkChanged += Changed;
        _broker.SubscriptionUpdateNeeded += monitor.SignalChange;
        using var signal = SettingChangeSignal.Listen(ChangeName, Changed, _logger);
        try
        {
            var changes = monitor.RunScheduledAsync(_broker.WatchLinkedChangesAsync,
                ex => _logger.LogWarning(ex, "subscription notifications could not be checked"), ct);
            var scheduled = RefreshScheduledAsync(ct);
            await Task.WhenAll(changes, scheduled).ConfigureAwait(false);
        }
        finally
        {
            _control.NetworkChanged -= Changed;
            _broker.SubscriptionUpdateNeeded -= monitor.SignalChange;
            _stores.SubscriptionSourcesChanged -= Changed;
        }

        void Changed()
        {
            monitor.SignalChange();
            if (!_refreshing.Value)
            {
                lock (_scheduleGate)
                {
                    if (_scheduleChanged.CurrentCount == 0)
                    {
                        _scheduleChanged.Release();
                    }
                }
            }
        }
    }

    private async Task RefreshScheduledAsync(CancellationToken ct)
    {
        var initial = true;
        while (!ct.IsCancellationRequested)
        {
            var delay = ReconcileInterval;
            _refreshing.Value = true;
            try
            {
                if (await _settingsStore.SubscriptionAutoRefreshAsync(ct).ConfigureAwait(false))
                {
                    var hours = await _settingsStore.SubscriptionRefreshIntervalAsync(ct).ConfigureAwait(false);
                    var next = await _broker.AutoRefreshConfigurationsAsync(hours, initial, ct).ConfigureAwait(false);
                    if (initial)
                    {
                        initial = false;
                        continue;
                    }

                    if (next is { } deadline)
                    {
                        var remaining = deadline - DateTimeOffset.UtcNow;
                        delay = TimeSpan.FromTicks(Math.Clamp(remaining.Ticks, 0, ReconcileInterval.Ticks));
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "the subscriptions could not be re-read; the configurations already there keep working");
            }
            finally
            {
                _refreshing.Value = false;
            }

            try
            {
                await _scheduleChanged.WaitAsync(delay, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
        }
    }
}
