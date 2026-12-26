using System.Threading.Channels;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Schedules automatic updates of the rule databases.
/// </summary>
internal sealed class GeoUpdateCheckService : BackgroundService
{
    internal const string ChangeName = @"Global\AmneziaGeo.GeoUpdateSchedule.Changed";
    private static readonly TimeSpan InitialDelay = TimeSpan.FromMinutes(2);
    private static readonly TimeSpan RetryDelay = TimeSpan.FromHours(1);
    private static readonly TimeSpan ReconcileDelay = TimeSpan.FromMinutes(30);
    private const int MinIntervalHours = 1;
    private const int MaxIntervalHours = 24 * 7;

    private readonly SettingsStore _settingsStore;
    private readonly AgentStatusBroker _broker;
    private readonly AgentControl _control;
    private readonly ILogger<GeoUpdateCheckService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public GeoUpdateCheckService(
        SettingsStore settingsStore,
        AgentStatusBroker broker,
        AgentControl control,
        ILogger<GeoUpdateCheckService> logger)
    {
        _settingsStore = settingsStore;
        _broker = broker;
        _control = control;
        _logger = logger;
    }

    protected override Task ExecuteAsync(CancellationToken ct) =>
        RefreshScheduledAsync(_broker.UpdateAllSourcesAsync, TimeProvider.System, ChangeName, ct);

    internal async Task RefreshScheduledAsync(
        Func<CancellationToken, Task<int>> updateSources,
        TimeProvider clock,
        string changeName,
        CancellationToken ct)
    {
        var changes = Channel.CreateBounded<byte>(1);
        using var signal = SettingChangeSignal.Listen(changeName, Changed, _logger);
        var firstCheck = clock.GetUtcNow() + InitialDelay;
        var lastCheck = default(DateTimeOffset?);
        var retryAt = default(DateTimeOffset?);
        while (!ct.IsCancellationRequested)
        {
            var vpnChange = _control.ChangeToken;
            using var registration = vpnChange.UnsafeRegister(_ => Changed(), null);
            var delay = Timeout.InfiniteTimeSpan;
            try
            {
                var (enabled, hours) = await _settingsStore.GeoScheduleAsync(ct).ConfigureAwait(false);
                if (enabled && _control.Running)
                {
                    var intervalHours = Math.Clamp(hours, MinIntervalHours, MaxIntervalHours);
                    var interval = TimeSpan.FromHours(intervalHours);
                    var deadline = retryAt ?? (lastCheck + interval) ?? firstCheck;
                    if (deadline <= clock.GetUtcNow())
                    {
                        if (changes.Reader.TryRead(out _))
                        {
                            continue;
                        }

                        var total = await updateSources(ct).ConfigureAwait(false);
                        _logger.LogInformation("checking {Total} rule database(s) for a newer version; anything downloaded takes effect without reconnecting", total);
                        MemoryReclaim.Trim();
                        lastCheck = clock.GetUtcNow();
                        retryAt = null;
                        deadline = lastCheck.Value + interval;
                    }

                    delay = deadline - clock.GetUtcNow();
                    if (delay < TimeSpan.Zero)
                    {
                        delay = TimeSpan.Zero;
                    }
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "the rule databases could not be checked for updates; the ones already downloaded keep working, next attempt in an hour");
                delay = RetryDelay;
                retryAt = clock.GetUtcNow() + delay;
            }

            if (signal is null && (delay == Timeout.InfiniteTimeSpan || delay > ReconcileDelay))
            {
                delay = ReconcileDelay;
            }

            using var timeout = new CancellationTokenSource(delay, clock);
            using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct, timeout.Token);
            try
            {
                await changes.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (wait.IsCancellationRequested)
            {
            }
        }

        void Changed()
        {
            changes.Writer.TryWrite(0);
        }
    }
}
