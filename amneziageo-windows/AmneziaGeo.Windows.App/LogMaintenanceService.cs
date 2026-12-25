using System.Threading.Channels;
using AmneziaGeo.Dal;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Prunes accumulated journal entries.
/// </summary>
internal sealed class LogMaintenanceService : BackgroundService
{
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(10);

    private readonly SqliteLogStore _store;
    private readonly LogSettings _settings;
    private readonly LogRetentionSignal _writes;
    private readonly ILogger<LogMaintenanceService> _logger;
    private readonly TimeProvider _clock;

    /// <summary>
    /// ctor
    /// </summary>
    public LogMaintenanceService(
        SqliteLogStore store,
        LogSettings settings,
        LogRetentionSignal writes,
        ILogger<LogMaintenanceService> logger,
        TimeProvider? clock = null)
    {
        _store = store;
        _settings = settings;
        _writes = writes;
        _logger = logger;
        _clock = clock ?? TimeProvider.System;
    }

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var changes = Channel.CreateBounded<byte>(1);
        using var listener = SettingChangeSignal.Listen(_writes.Name, Wake, _logger);
        try
        {
            while (!stoppingToken.IsCancellationRequested)
            {
                changes.Reader.TryRead(out _);
                var succeeded = await PruneAsync(stoppingToken).ConfigureAwait(false);
                var interval = succeeded ? ReconcileInterval : LogRetention.Interval;
                await WaitForNextPassAsync(changes.Reader, interval, stoppingToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (stoppingToken.IsCancellationRequested)
        {
        }

        void Wake()
        {
            changes.Writer.TryWrite(0);
        }
    }

    private async Task WaitForNextPassAsync(
        ChannelReader<byte> changes,
        TimeSpan interval,
        CancellationToken ct)
    {
        var completed = _clock.GetTimestamp();
        using var timeout = new CancellationTokenSource(interval, _clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
        try
        {
            await changes.WaitToReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return;
        }

        var remaining = LogRetention.Interval - _clock.GetElapsedTime(completed);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, _clock, ct).ConfigureAwait(false);
        }
    }

    private async Task<bool> PruneAsync(CancellationToken ct)
    {
        try
        {
            var pruned = await LogRetention.PruneAsync(_store, _settings.MaxRowsPerTable, ct).ConfigureAwait(false);
            if (pruned.Total > 0)
            {
                _logger.LogDebug("dropped the oldest {Agent} log entries, {Dns} resolver entries and {Routes} routing entries past the retention limit", pruned.Agent, pruned.Dns, pruned.Routes);
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            _logger.LogWarning(ex, "old log entries could not be removed; the log file keeps growing until this succeeds");
            return false;
        }
    }
}
