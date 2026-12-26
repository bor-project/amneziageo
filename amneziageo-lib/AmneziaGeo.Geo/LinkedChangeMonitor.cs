namespace AmneziaGeo.Geo;

/// <summary>
/// Watches subscription replicas while the agent is active.
/// </summary>
public sealed class LinkedChangeMonitor
{
    internal static readonly TimeSpan NextRound = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AfterFailure = TimeSpan.FromMinutes(1);
    private static readonly TimeSpan ReconcileInterval = TimeSpan.FromMinutes(2);
    private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Wakes the monitor when the sources or their settings change.
    /// </summary>
    public void SignalChange()
    {
        Volatile.Read(ref _changed).TrySetResult();
    }

    /// <summary>
    /// Waits for changed inputs or the next source deadline.
    /// </summary>
    public async Task RunScheduledAsync(
        Func<CancellationToken, CancellationToken, Task<DateTimeOffset?>> watch,
        Action<Exception> report,
        CancellationToken ct,
        bool reconcileWhenIdle = true)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var change = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                Volatile.Write(ref _changed, change);
                var due = default(DateTimeOffset?);
                try
                {
                    using var interrupt = new CancellationTokenSource();
                    var round = watch(interrupt.Token, ct);
                    if (await Task.WhenAny(round, change.Task).ConfigureAwait(false) == change.Task)
                    {
                        await interrupt.CancelAsync().ConfigureAwait(false);
                    }

                    var planned = await round.ConfigureAwait(false);
                    due = planned;
                    if (due is null && reconcileWhenIdle)
                    {
                        due = DateTimeOffset.UtcNow + ReconcileInterval;
                    }
                }
                catch (Exception ex) when (!ct.IsCancellationRequested)
                {
                    report(ex);
                    due = DateTimeOffset.UtcNow + AfterFailure;
                }

                if (due is null)
                {
                    await change.Task.WaitAsync(ct).ConfigureAwait(false);
                    continue;
                }

                var remaining = due.Value - DateTimeOffset.UtcNow;
                if (remaining > TimeSpan.Zero && !change.Task.IsCompleted)
                {
                    using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
                    var timer = Task.Delay(remaining, wait.Token);
                    if (await Task.WhenAny(timer, change.Task).ConfigureAwait(false) == change.Task)
                    {
                        await wait.CancelAsync().ConfigureAwait(false);
                    }
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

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
