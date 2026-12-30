using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class LinkedVpnDial
{
    public static async Task<DialOutcome> RunAsync(
        IReadOnlyList<LinkedVpnNode> nodes,
        Func<LinkedVpnNode, CancellationToken, Task<DialOutcome>> attempt,
        CancellationToken ct,
        string? failedId = null,
        VpnNodeSelection? selection = null,
        Action? onFallback = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(attempt);
        ct.ThrowIfCancellationRequested();

        var candidates = nodes.DistinctBy(item => item.Id);
        var requested = selection?.Id;
        if (requested is not null && (requested == failedId || !nodes.Any(node => node.Id == requested)))
        {
            onFallback?.Invoke();
            requested = null;
        }

        var ordered = candidates.OrderByDescending(item => item.Id == requested)
            .ThenBy(item => item.Id == failedId);
        foreach (var node in ordered)
        {
            ct.ThrowIfCancellationRequested();
            var result = await attempt(node, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.Up || !DialPathProbe.IsNetworkFailure(result.Reason)
                && result.Reason is not (ConnectFailureReason.TransportRejected or ConnectFailureReason.EngineStopped))
            {
                return result;
            }

            if (node.Id == requested)
            {
                onFallback?.Invoke();
            }
        }

        return DialOutcome.Failed(ConnectFailureReason.NoVpnNode);
    }
}
