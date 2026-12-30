using System.Net;
using AmneziaGeo.Decl;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// Captures destinations routed through the current tunnel.
/// </summary>
internal static class FleetHandoff
{
    internal static Task<IReadOnlyCollection<ulong>> ReadAdaptersAsync(
        FleetControl fleet,
        IReadOnlyCollection<string> changing,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAdaptersAsync(fleet, changing, ReadAsync, ct);

        Task<RuntimeSnapshotPipe.VpnPeer?> ReadAsync(string name, CancellationToken token) =>
            RuntimeSnapshotPipe.ReadStandbyAsync(name, logger, token);
    }

    internal static async Task<IReadOnlyCollection<ulong>> ReadAdaptersAsync(
        FleetControl fleet,
        IReadOnlyCollection<string> changing,
        Func<string, CancellationToken, Task<RuntimeSnapshotPipe.VpnPeer?>> read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var peers = fleet.Wanted.Except(changing, StringComparer.Ordinal)
            .Select(name => (Name: name, Member: fleet.ConnectedStandby(name)))
            .Where(item => item.Member is not null)
            .ToArray();
        var requests = peers.Select(item => read(item.Name, ct));
        var replies = await Task.WhenAll(requests).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        var adapters = new HashSet<ulong>();
        for (var index = 0; index < replies.Length; index++)
        {
            var (name, member) = peers[index];
            if (replies[index] is { Guarded: false, Split: true, StandbyAdapterLuid: > 0 } peer
                && fleet.ConnectedStandby(name) == member)
            {
                adapters.Add(peer.StandbyAdapterLuid);
            }
        }

        return adapters;
    }

    internal static async Task CollectKnownAsync(
        IStateStore store,
        string name,
        HashSet<IPAddress> addresses,
        ILogger logger,
        CancellationToken ct)
    {
        var config = await store.GetActiveTunnelGeoAsync(name, ct).ConfigureAwait(false);
        if (config is null || config.Domains.Count == 0)
        {
            return;
        }

        var owner = FleetLentOwner.From(config);
        var known = await RuntimeSnapshotPipe.ReadKnownNamesAsync(name, logger, ct).ConfigureAwait(false);
        if (known is not null)
        {
            FleetHostedService.CollectDestinations(addresses, owner.Rules, known.Answers);
        }

        var id = await store.GetActiveRoutingListIdAsync(name, ct).ConfigureAwait(false);
        if (id is not null)
        {
            var saved = await store.ListRoutingAnswersAsync(name, id.Value, ct).ConfigureAwait(false);
            FleetHostedService.CollectDestinations(addresses, owner.Rules, saved);
        }
    }

    internal static IReadOnlySet<string> Destinations(
        DomainTracker? tracker,
        IReadOnlyList<RoutingCache.Held> routes)
    {
        var addresses = new HashSet<string>(StringComparer.Ordinal);
        if (tracker is not null)
        {
            var names = tracker.Snapshot();
            foreach (var name in names)
            {
                addresses.UnionWith(name.Ips);
            }

            var apps = tracker.AppRoutes();
            addresses.UnionWith(apps.Keys);
        }

        foreach (var route in routes)
        {
            if (route is { Verdict: RouteVerdict.Proxy, Plan: RoutePlan.Tunnel, Routed: true })
            {
                var ip = route.Address.ToString();
                addresses.Add(ip);
            }
        }

        return addresses;
    }
}
