using System.Net;
using System.Net.NetworkInformation;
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

    private void SetRangeOwners(
        RoutingCache routing,
        StandingRanges standing,
        IReadOnlyList<string> peers,
        Func<uint?> tunnelInterface)
    {
        var hosts = new HashSet<IPAddress>();
        foreach (var range in standing.Named)
        {
            if (TryHost(range, out var address))
            {
                hosts.Add(address);
            }
        }

        routing.SetRangeOwnerCheck(Owned);

        bool Owned(IPAddress address)
        {
            if (hosts.Contains(address))
            {
                return true;
            }

            if (peers.Count == 0)
            {
                return false;
            }

            var index = tunnelInterface();
            return HeldByPeer(address, index, peers);
        }
    }

    private static bool TryHost(
        string range,
        [System.Diagnostics.CodeAnalysis.NotNullWhen(true)] out IPAddress? address)
    {
        address = null;
        if (!range.EndsWith("/32", StringComparison.Ordinal))
        {
            return false;
        }

        var text = range[..^3];
        return IPAddress.TryParse(text, out address);
    }

    private bool HeldByPeer(
        IPAddress address,
        uint? index,
        IReadOnlyList<string> peers)
    {
        var holder = routes.HolderOf(address, index);
        return holder.HasValue && peers.Any(peer => routes.FindTunnelIndex(peer) == holder);
    }

    private async Task WaitForHandoffAsync(
        string tunnelName,
        StandingRanges standing,
        IReadOnlyList<string> peers,
        CancellationToken ct)
    {
        var added = standing.Named.Except(_standing.Named);
        var hosts = new HashSet<IPAddress>();
        var index = default(uint?);
        foreach (var range in added)
        {
            if (!TryHost(range, out var address))
            {
                continue;
            }

            index ??= routes.FindTunnelIndex(tunnelName);
            if (HeldByPeer(address, index, peers))
            {
                hosts.Add(address);
            }
        }

        if (hosts.Count == 0)
        {
            return;
        }

        try
        {
            var network = IPGlobalProperties.GetIPGlobalProperties();
            await DrainAsync(hosts, network.GetActiveTcpConnections, ct).ConfigureAwait(false);
        }
        catch (NetworkInformationException ex)
        {
            logger.LogWarning(ex, "Unable to inspect TCP sessions before the route change");
        }
    }

    internal static async Task DrainAsync(
        HashSet<IPAddress> hosts,
        Func<TcpConnectionInformation[]> connections,
        CancellationToken ct,
        bool local = false)
    {
        var until = Environment.TickCount64 + 2000;
        var pending = default(HashSet<(IPEndPoint Local, IPEndPoint Remote)>);
        while (Environment.TickCount64 < until)
        {
            ct.ThrowIfCancellationRequested();
            var active = connections();
            if (local && pending is null)
            {
                pending = active.Where(IsBusy).Select(row => (row.LocalEndPoint, row.RemoteEndPoint)).ToHashSet();
            }

            if (!active.Any(IsBusy))
            {
                return;
            }

            var remaining = until - Environment.TickCount64;
            if (remaining > 0)
            {
                var delay = (int)Math.Min(remaining, 50);
                await Task.Delay(delay, ct).ConfigureAwait(false);
            }
        }

        bool IsBusy(TcpConnectionInformation connection)
        {
            if (connection.State is not (TcpState.SynSent or TcpState.SynReceived or TcpState.Established))
            {
                return false;
            }

            if (!local)
            {
                return hosts.Contains(connection.RemoteEndPoint.Address);
            }

            var key = (connection.LocalEndPoint, connection.RemoteEndPoint);
            return pending?.Contains(key) ?? RouteManager.Own(connection.LocalEndPoint.Address, hosts);
        }
    }

    private sealed record PreparedRules(
        ActiveRoutingListMaterialization Current,
        RoutingList? Edited,
        IReadOnlyList<string> Peers,
        IReadOnlyList<string> Direct,
        StandingRanges? Standing,
        NameTransfer Names);

    internal static async Task<string> ConfirmServerRulesAsync(
        IStateStore store,
        string tunnelName,
        CancellationToken ct)
    {
        var listId = await store.GetActiveRoutingListIdAsync(tunnelName, ct).ConfigureAwait(false);
        return listId is null ? "ok" : "-";
    }

    private async Task<bool> ChangeRulesAsync(
        RoutingCache routing,
        string tunnelName,
        bool prepareOnly,
        Func<bool, bool> updateResolverRoutes,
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

                if (current.Domains.Count > 0 && !updateResolverRoutes(true))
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
            return current.Domains.Count > 0 || updateResolverRoutes(false);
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
        var assigned = AssignedRanges(current.Routes, _duties.CarriesDefault);
        var local = PrivateNetworks.AroundLocal(assigned, subnets);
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

        if (tracker is not null && peers.Length > 0 && standing is { Named.Count: > 0 })
        {
            await WaitForHandoffAsync(tunnelName, standing, peers, ct).ConfigureAwait(false);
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
        return new PreparedRules(updated, edited, peers, direct, standing, names);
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
        if (standing is not null)
        {
            var index = default(uint?);
            SetRangeOwners(routing, standing, pending.Peers, () => index ??= routes.FindTunnelIndex(tunnelName));
        }

        Restand(routing, tunnelName, standing);
        var tunneled = current.Routes;
        if (standing is { Networks.Count: > 0 })
        {
            tunneled = [.. current.Routes, .. standing.Networks];
        }

        RefreshAppNetworks(routes, routing, session.Tracker);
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
