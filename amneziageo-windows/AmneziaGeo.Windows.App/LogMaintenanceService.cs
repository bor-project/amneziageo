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
        await LogRetention.RunAsync(changes.Reader, PruneAsync, _clock, stoppingToken).ConfigureAwait(false);

        void Wake()
        {
            changes.Writer.TryWrite(0);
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
