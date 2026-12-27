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
