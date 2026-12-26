using System.Threading.Channels;

namespace AmneziaGeo.Dal;

/// <summary>
/// How many rows one pass dropped from the agent, resolver and routing logs.
/// </summary>
public readonly record struct LogPruned(int Agent, int Dns, int Routes)
{
    /// <summary>
    /// Rows dropped from the three logs together.
    /// </summary>
    public int Total => Agent + Dns + Routes;
}

/// <summary>
/// Keeps the log tables within their row caps.
/// </summary>
public static class LogRetention
{
    /// <summary>
    /// Rows kept in each of the agent, resolver and routing logs.
    /// </summary>
    public const int MaxRows = 50_000;

    /// <summary>
    /// Diagnostic runs and target probes kept.
    /// </summary>
    public const int RunsKept = 50;

    /// <summary>
    /// The pause between two passes of a running agent.
    /// </summary>
    public static readonly TimeSpan Interval = TimeSpan.FromMinutes(2);

    private static readonly TimeSpan _reconcileInterval = TimeSpan.FromMinutes(10);

    /// <summary>
    /// Runs journal maintenance after accumulated writes or a reconciliation deadline.
    /// </summary>
    public static async Task RunAsync(
        ChannelReader<byte> changes,
        Func<CancellationToken, Task<bool>> prune,
        TimeProvider clock,
        CancellationToken ct)
    {
        try
        {
            while (!ct.IsCancellationRequested)
            {
                changes.TryRead(out _);
                var succeeded = await prune(ct).ConfigureAwait(false);
                var interval = succeeded ? _reconcileInterval : Interval;
                if (!await WaitForNextPassAsync(changes, interval, clock, ct).ConfigureAwait(false))
                {
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private static async Task<bool> WaitForNextPassAsync(
        ChannelReader<byte> changes,
        TimeSpan interval,
        TimeProvider clock,
        CancellationToken ct)
    {
        var completed = clock.GetTimestamp();
        using var timeout = new CancellationTokenSource(interval, clock);
        using var wait = CancellationTokenSource.CreateLinkedTokenSource(timeout.Token, ct);
        try
        {
            if (!await changes.WaitToReadAsync(wait.Token).ConfigureAwait(false))
            {
                return false;
            }
        }
        catch (OperationCanceledException) when (timeout.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            return true;
        }

        var remaining = Interval - clock.GetElapsedTime(completed);
        if (remaining > TimeSpan.Zero)
        {
            await Task.Delay(remaining, clock, ct).ConfigureAwait(false);
        }

        return true;
    }

    /// <summary>
    /// Drops the oldest rows of every log table past its cap.
    /// </summary>
    public static async Task<LogPruned> PruneAsync(SqliteLogStore store, int maxRows = MaxRows, CancellationToken ct = default)
    {
        var agent = await store.PruneAsync(SqliteLogStore.AgentTable, maxRows, ct).ConfigureAwait(false);
        var dns = await store.PruneAsync(SqliteLogStore.DnsTable, maxRows, ct).ConfigureAwait(false);
        var routes = await store.PruneAsync(SqliteLogStore.RoutesTable, maxRows, ct).ConfigureAwait(false);
        await store.PruneAsync(SqliteLogStore.ChecksTable, RunsKept, ct).ConfigureAwait(false);
        await store.PruneAsync(SqliteLogStore.ProbeTable, RunsKept, ct).ConfigureAwait(false);
        return new LogPruned(agent, dns, routes);
    }
}
