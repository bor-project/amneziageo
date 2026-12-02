using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Dials an ordered list of transport proxies.
/// </summary>
public static class ProxyFailover
{
    private static readonly TimeSpan AttemptTime = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan CycleTime = TimeSpan.FromSeconds(40);

    /// <summary>
    /// Runs one serial connection cycle.
    /// </summary>
    public static async Task<DialOutcome> RunAsync<T>(IReadOnlyList<T> candidates,
        Func<T, CancellationToken, Task<DialOutcome>> attempt, Action<T, DialOutcome> report, CancellationToken ct,
        TimeSpan? attemptTime = null, TimeSpan? cycleTime = null)
    {
        using var cycle = CancellationTokenSource.CreateLinkedTokenSource(ct);
        cycle.CancelAfter(cycleTime ?? CycleTime);
        var outcome = DialOutcome.Failed(ConnectFailureReason.TransportRejected, "proxy-missing");
        foreach (var candidate in candidates)
        {
            ct.ThrowIfCancellationRequested();
            if (cycle.IsCancellationRequested)
            {
                break;
            }

            using var deadline = CancellationTokenSource.CreateLinkedTokenSource(cycle.Token);
            deadline.CancelAfter(attemptTime ?? AttemptTime);
            try
            {
                outcome = await attempt(candidate, deadline.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (deadline.IsCancellationRequested && !ct.IsCancellationRequested)
            {
                outcome = DialOutcome.Failed(ConnectFailureReason.Timeout, "proxy-attempt-timeout");
            }
            catch (TransportProxyFault ex)
            {
                outcome = DialOutcome.Failed(TransportProxyProbes.FailureReason(ex.Code), ex.Code);
            }

            ct.ThrowIfCancellationRequested();
            if (outcome.Up)
            {
                return outcome;
            }

            if (deadline.IsCancellationRequested)
            {
                outcome = DialOutcome.Failed(ConnectFailureReason.Timeout, "proxy-attempt-timeout");
            }

            report(candidate, outcome);
            if (outcome.Reason is ConnectFailureReason.NoTargetSelected or ConnectFailureReason.ConfigMissing
                or ConnectFailureReason.ConfigInvalid or ConnectFailureReason.PermissionDenied or ConnectFailureReason.TooManyRoutes
                or ConnectFailureReason.EngineUnavailable or ConnectFailureReason.LoopbackBlocked)
            {
                return outcome;
            }
        }

        return outcome;
    }
}
