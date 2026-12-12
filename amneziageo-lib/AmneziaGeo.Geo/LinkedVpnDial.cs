using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class LinkedVpnDial
{
    public static async Task<DialOutcome> RunAsync(IReadOnlyList<LinkedVpnNode> nodes,
        Func<LinkedVpnNode, CancellationToken, Task<DialOutcome>> attempt, CancellationToken ct, string? failedId = null)
    {
        ArgumentNullException.ThrowIfNull(nodes);
        ArgumentNullException.ThrowIfNull(attempt);
        foreach (var node in nodes.DistinctBy(item => item.Id).OrderBy(item => item.Id == failedId))
        {
            ct.ThrowIfCancellationRequested();
            var result = await attempt(node, ct).ConfigureAwait(false);
            ct.ThrowIfCancellationRequested();
            if (result.Up || !DialPathProbe.IsNetworkFailure(result.Reason)
                && result.Reason is not (ConnectFailureReason.TransportRejected or ConnectFailureReason.EngineStopped))
            {
                return result;
            }
        }

        return DialOutcome.Failed(ConnectFailureReason.NoVpnNode);
    }
}
