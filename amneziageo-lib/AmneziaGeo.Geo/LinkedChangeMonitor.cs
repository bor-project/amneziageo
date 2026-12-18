namespace AmneziaGeo.Geo;

/// <summary>
/// Watches subscription replicas while the agent is active.
/// </summary>
public static class LinkedChangeMonitor
{
    private static readonly TimeSpan NextRound = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);

    /// <summary>
    /// Waits for subscription changes independently of scheduled refreshes.
    /// </summary>
    public static async Task RunAsync(
        Func<CancellationToken, Task> watch,
        Action<Exception> report,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var delay = NextRound;
                try
                {
                    await watch(ct).ConfigureAwait(false);
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    report(ex);
                    delay = AfterFailure;
                }

                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }
}
