using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayLinkHealth
{
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan _retry = TimeSpan.FromSeconds(4);
    private int _failures;
    private volatile bool _stalled;

    internal bool Stalled => _stalled;

    internal async Task MonitorAsync(
        Func<CancellationToken, Task<bool?>> confirm,
        Func<CancellationToken, Task<bool>> recover,
        ILogger logger,
        CancellationToken ct)
    {
        while (true)
        {
            var delay = _failures == 1 ? _retry : _interval;
            await Task.Delay(delay, ct).ConfigureAwait(false);
            try
            {
                await CheckAsync(confirm, recover, ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (!ct.IsCancellationRequested)
            {
                logger.LogWarning(ex, "Could not check the Xray path");
            }
        }
    }

    internal async Task CheckAsync(
        Func<CancellationToken, Task<bool?>> confirm,
        Func<CancellationToken, Task<bool>> recover,
        CancellationToken ct)
    {
        var result = await confirm(ct).ConfigureAwait(false);
        if (result is null && Stalled)
        {
            result = await recover(ct).ConfigureAwait(false);
        }

        Observe(result);
    }

    internal void Observe(bool? available)
    {
        if (available.HasValue)
        {
            _failures = available.Value ? 0 : Math.Min(2, _failures + 1);
            _stalled = _failures == 2;
        }
    }
}
