using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class TunnelRunner
{
    private IReadOnlyList<string> _knownPeers = [];
    private PreparedRules? _prepared;

    private sealed record PreparedRules(
        ActiveRoutingListMaterialization Current,
        RoutingList? Edited,
        IReadOnlyList<string> Peers,
        IReadOnlyList<string> Direct,
        StandingRanges? Standing,
        IReadOnlyList<string> Kept,
        NameTransfer Names);

    private async Task<bool> ChangeRulesAsync(
        RoutingCache routing,
        string tunnelName,
        bool prepareOnly,
        CancellationToken ct)
    {
        try
        {
            var pending = _prepared;
            _prepared = null;
            var current = await store.GetActiveRoutingListMaterializationAsync(tunnelName, ct).ConfigureAwait(false);
            if (current is null)
            {
                return pending is null || prepareOnly;
            }

            if (prepareOnly || pending is null)
            {
                if (prepareOnly && session.Tracker is { } source && !source.WarmStartCompleted.IsCompleted)
                {
                    return false;
                }

                pending = await PrepareRulesAsync(routing, tunnelName, current, ct).ConfigureAwait(false);
                if (pending is null)
                {
                    return false;
                }

                if (prepareOnly)
                {
                    _prepared = pending;
                    return true;
                }
            }

            if (pending.Current.ListId != current.ListId || pending.Current.Generation != current.Generation
                || pending.Current.Share != current.Share)
            {
                return false;
            }

            if (session.Proxy is not null && (_lent is not null || pending.Peers.Count > 0)
                && !await AdoptLentAsync(tunnelName, ct).ConfigureAwait(false))
            {
                return false;
            }

            ApplyRules(routing, tunnelName, pending);
            _knownPeers = pending.Peers;
            return true;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "{Tunnel}: failed to apply the routing list", tunnelName);
            return false;
        }
    }

    private async Task<PreparedRules?> PrepareRulesAsync(
        RoutingCache routing,
        string tunnelName,
        ActiveRoutingListMaterialization current,
        CancellationToken ct)
    {
        var subnets = routes.LocalSubnets();
        var local = PrivateNetworks.AroundLocal(current.Routes, subnets);
        var carried = local.Carried;
        var direct = current.DirectRoutes.Concat(local.Kept).ToArray();
        var edited = await store.GetRoutingListAsync(current.ListId, ct).ConfigureAwait(false);
        if (edited is not null)
        {
            edited = await AppFinds.ExpandListAsync(store, edited, ct).ConfigureAwait(false);
        }

        var standing = default(StandingRanges);
        if (_standingBasis is { } basis)
        {
            var rules = edited?.Rules ?? [];
            var inbound = basis.InboundRoutes.Count > 0;
            standing = StandingRanges.Of(carried, rules, basis.Split, inbound, basis.OwnNetworks, basis.Infrastructure);
        }

        var key = TunnelPaths.PeersKey(tunnelName);
        var setting = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        var peers = TunnelPaths.Peers(setting).Where(name => name != tunnelName).ToArray();
        var tracker = session.Tracker;
        if (tracker is null && _standingBasis?.Split == true)
        {
            return null;
        }

        var fresh = Squared(carried, standing);
        if (tracker is not null && fresh is not null && !tracker.PrepareRanges(fresh))
        {
            return null;
        }

        var known = tracker?.SnapshotNames() ?? new KnownNames(current.ListId, []);
        var names = await FleetNameTransfer.ReadAsync(
            store, tunnelName, current, peers, _knownPeers, known, routing.TtlSeconds, logger, ct).ConfigureAwait(false);
        if (tracker is not null && !tracker.PrepareNames(current.ListId, names.Tunnel, direct, current.BlockRoutes))
        {
            return null;
        }

        foreach (var (address, verdict) in names.Decisions)
        {
            if (verdict == RouteVerdict.Block)
            {
                routing.Note(address, verdict);
            }
        }

        var updated = current with { Routes = carried };
        return new PreparedRules(updated, edited, peers, direct, standing, local.Kept, names);
    }

    private void ApplyRules(
        RoutingCache routing,
        string tunnelName,
        PreparedRules pending)
    {
        var current = pending.Current;
        var edited = pending.Edited;
        if (edited is not null)
        {
            session.SetListName(edited.Name);
        }

        var held = routing.Snapshot();
        var named = ApplyAppRules(routing, edited, tunnelName);
        var standing = pending.Standing;
        Restand(routing, tunnelName, standing);
        var tunneled = current.Routes;
        if (standing is { Networks.Count: > 0 })
        {
            tunneled = [.. current.Routes, .. standing.Networks];
        }

        routing.Stand(pending.Kept);
        routing.Rebuild(tunneled, pending.Direct, current.BlockRoutes, pending.Names.Verdict);
        var opened = Opens(tunneled);
        if (named || opened)
        {
            KeepOffTunnel(tunnelName);
        }

        var ranges = Squared(current.Routes, standing);
        session.Tracker?.ApplyList(current, ranges);
        session.Tracker?.RememberDecisions(pending.Names);
        if (session.Proxy is { } proxy)
        {
            var domains = _standingBasis?.Split == true || !_duties.CarriesDefault ? current.Domains : null;
            var changed = proxy.UpdateBuckets(current.BlockDomains, current.DirectDomains, domains);
            proxy.PruneDepartedDomains();
            if (changed && _duties.HoldsResolver)
            {
                dns.FlushCache();
            }
        }

        ApplyNameRules(routing, held);
        foreach (var (address, verdict) in pending.Names.Decisions)
        {
            routing.Note(address, verdict);
        }

        var role = _standingBasis?.Split == true ? RouteRole.Proxy : RouteRole.Direct;
        var apps = ApplicationRules(edited, role);
        var memory = new StoredRouteMemory(store, tunnelName, apps, current.Domains, current.DirectDomains, current.BlockDomains);
        routing.SetMemory(memory);
    }
}
