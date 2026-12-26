using System.ServiceProcess;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class ManagedTunnelService : ServiceBase
{
    private readonly Func<CancellationToken, Task> _run;
    private readonly ILogger _logger;
    private readonly CancellationTokenSource _stop = new();
    private Task _execution = Task.CompletedTask;

    /// <summary>
    /// ctor
    /// </summary>
    public ManagedTunnelService(string serviceName, Func<CancellationToken, Task> run, ILogger logger)
    {
        ServiceName = serviceName;
        AutoLog = false;
        _run = run;
        _logger = logger;
    }

    protected override void OnStart(string[] args)
    {
        var token = _stop.Token;
        _execution = Task.Run(() => RunAsync(token));
        _ = StopWhenFinishedAsync(_execution, token);
    }

    protected override void OnStop()
    {
        _stop.Cancel();
        try
        {
            var timeout = TimeSpan.FromSeconds(10);
            _execution.WaitAsync(timeout).GetAwaiter().GetResult();
        }
        catch (System.TimeoutException ex)
        {
            _logger.LogWarning(ex, "{Service}: tunnel cleanup timed out", ServiceName);
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _stop.Dispose();
        }

        base.Dispose(disposing);
    }

    private async Task RunAsync(CancellationToken ct)
    {
        try
        {
            await _run(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            _logger.LogDebug(ex, "{Service}: tunnel stopped", ServiceName);
        }
        catch (Exception ex)
        {
            ExitCode = 31;
            _logger.LogError(ex, "{Service}: tunnel failed", ServiceName);
        }
    }

    private async Task StopWhenFinishedAsync(Task execution, CancellationToken ct)
    {
        await execution.ConfigureAwait(false);
        if (!ct.IsCancellationRequested)
        {
            try
            {
                Stop();
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "{Service}: failed to report tunnel shutdown", ServiceName);
            }
        }
    }
}
