using AmneziaGeo.Routing;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// Captures destinations routed through the current tunnel.
/// </summary>
internal static class FleetHandoff
{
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
