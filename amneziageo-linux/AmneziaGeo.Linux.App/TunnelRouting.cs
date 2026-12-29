using AmneziaGeo.Decl;
using AmneziaGeo.Geo;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// The routing rules a connection runs under: the proxy bucket goes through the tunnel, the direct bucket stays
/// off it, the block bucket is refused. Split tunnels only the proxy bucket; otherwise everything but direct goes.
/// </summary>
internal sealed record TunnelRouting(
    bool Split,
    string ListName,
    IReadOnlyList<GeoRule> Rules,
    IReadOnlyList<string> ProxyRoutes,
    IReadOnlyList<GeoDomain> ProxyDomains,
    IReadOnlyList<string> DirectRoutes,
    IReadOnlyList<GeoDomain> DirectDomains,
    IReadOnlyList<string> BlockRoutes,
    IReadOnlyList<GeoDomain> BlockDomains,
    IReadOnlyList<string> TunnelApps,
    bool AllUdp = false)
{
    /// <summary>
    /// No list selected: a full tunnel by the config's own AllowedIPs.
    /// </summary>
    public static TunnelRouting None { get; } = new(false, string.Empty, [], [], [], [], [], [], [], []);

    public ServerRoutePlan? ServerPlan { get; init; }

    internal TunnelRouting Apply(ServerRoutePlan? plan)
    {
        if (plan is not { UseRoutes: true })
        {
            return this with { ServerPlan = plan };
        }

        return None with
        {
            Split = !plan.Addresses.Contains("0.0.0.0/0"),
            ProxyRoutes = plan.Addresses,
            ServerPlan = plan,
        };
    }

    /// <summary>
    /// The applications the list keeps past a tunnel that carries everything.
    /// </summary>
    public IReadOnlyList<string> DirectApps { get; init; } = [];

    /// <summary>
    /// Whether any bucket carries a rule.
    /// </summary>
    public bool HasRules =>
        ProxyRoutes.Count > 0 || ProxyDomains.Count > 0
        || DirectRoutes.Count > 0 || DirectDomains.Count > 0
        || BlockRoutes.Count > 0 || BlockDomains.Count > 0
        || TunnelApps.Count > 0 || DirectApps.Count > 0;

    /// <summary>
    /// Reads the configuration's selected list and routing mode.
    /// </summary>
    public static async Task<TunnelRouting> LoadAsync(IStateStore store, string? name, CancellationToken ct)
    {
        if (name is not null && !await ConfigRouting.AllowedAsync(store, name, ct).ConfigureAwait(false))
        {
            return None;
        }

        var listId = await ConfigRouting.SelectedListAsync(store, name, ct).ConfigureAwait(false);
        if (listId is null)
        {
            return None;
        }

        var stored = await store.GetRoutingListAsync(listId.Value, ct).ConfigureAwait(false);
        if (stored is null)
        {
            return None;
        }

        // A program the list names stands for what this machine found for it last.
        var list = await AppFinds.ExpandListAsync(store, stored, ct).ConfigureAwait(false);

        var settings = await store.GetRoutingSettingsAsync(listId.Value, ct).ConfigureAwait(false);
        var split = !(settings?.UseGlobalProxy ?? false);
        return new TunnelRouting(
            split,
            list.Name,
            list.Rules,
            list.Routes,
            list.Domains,
            list.DirectRoutes,
            list.DirectDomains,
            list.BlockRoutes,
            list.BlockDomains,
            list.Apps,
            settings?.AllUdp ?? false)
        {
            DirectApps = list.DirectApps,
        };
    }
}
