using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Periodically checks the source of the releases for a new version.
/// </summary>
internal sealed class UpdateCheckService : BackgroundService
{
    private static readonly TimeSpan _initialDelay = TimeSpan.FromSeconds(30);
    private readonly AgentStatusBroker _broker;
    private readonly ILogger<UpdateCheckService> _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public UpdateCheckService(AgentStatusBroker broker, ILogger<UpdateCheckService> logger)
    {
        _broker = broker;
        _logger = logger;
    }


    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await _broker.WaitForUpdateCheckAsync(_initialDelay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            var next = UpdateCheckSchedule.Interval;
            try
            {
                next = await _broker.CheckScheduledUpdateAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "could not check for a newer version of the app");
            }

            try
            {
                await _broker.WaitForUpdateCheckAsync(next, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }
}
