using System.Net;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Installs bypass routes and their kill-switch permits for the routing cache.
/// </summary>
internal sealed class RouteApplier(
    RouteManager routes,
    WindowsFirewall firewall,
    ITunnelAllowedIps allowedIps,
    string tunnelName,
    string? peerPublicKey,
    Func<(IPAddress? Gateway, uint InterfaceIndex)> hopProvider,
    bool killSwitch,
    SynSentReset synReset) : IRouteApplier
{
    private const long HopTtlMs = 30_000;

    private sealed record Hop(IPAddress? Gateway, uint InterfaceIndex, long Stamp);

    private volatile bool _killSwitch = killSwitch;
    private Hop? _hop;
    private uint? _tunnelIndex;

    /// <summary>
    /// Updates host permits for the default tunnel.
    /// </summary>
    public void SetCarrier(bool carriesDefault)
    {
        _killSwitch = carriesDefault;
    }

    /// <summary>
    /// Filter-set generation; 0 without a kill-switch, so entries never look stale.
    /// </summary>
    public int Generation => _killSwitch ? firewall.Generation : 0;

    /// <summary>
    /// Permits one host address through the physical path; a no-op without a kill-switch.
    /// </summary>
    public bool TryPermit(uint address, out ulong outId, out ulong inId, out int generation)
    {
        if (!_killSwitch)
        {
            outId = 0;
            inId = 0;
            generation = 0;
            return true;
        }

        return firewall.TryPermitHost(address, out outId, out inId, out generation);
    }

    /// <summary>
    /// Permits one host address through the physical path for everything but datagrams; a no-op without a kill-switch.
    /// </summary>
    public bool TryPermitStreams(uint address, out ulong outId, out ulong inId, out int generation)
    {
        if (!_killSwitch)
        {
            outId = 0;
            inId = 0;
            generation = 0;
            return true;
        }

        return firewall.TryPermitHost(address, out outId, out inId, out generation, datagrams: false);
    }

    /// <summary>
    /// Drops one host address at the highest weight, so a blocked destination loses to no permit.
    /// </summary>
    public bool TryDrop(uint address, out ulong outId, out ulong inId, out int generation)
    {
        return firewall.TryDropHost(address, out outId, out inId, out generation);
    }

    /// <summary>
    /// Adds a host route out the physical path: the machine's own path to the address when it has one, on-link through
    /// the adapter of a connected network the address is on, through the gateway of the adapter toward the server
    /// otherwise.
    /// </summary>
    public bool TryAddRoute(IPAddress address, out uint interfaceIndex)
    {
        if (routes.OwnPath(address) is { } own)
        {
            interfaceIndex = own.InterfaceIndex;
            return Routed(address, routes.AddDirectHost(tunnelName, address, own.Gateway, interfaceIndex));
        }

        // An address on a network of this machine is reached on-link through the adapter that network is on.
        if (routes.OnLinkIndex(address) is { } onLink)
        {
            interfaceIndex = onLink;
            return Routed(address, routes.AddDirectHost(tunnelName, address, null, interfaceIndex));
        }

        var hop = ResolveHop();
        interfaceIndex = hop.InterfaceIndex;
        if (interfaceIndex == 0)
        {
            return false;
        }

        var gateway = BypassGateway(hop.Gateway, () => RouteManager.GatewayOn(address, hop.InterfaceIndex));
        return Routed(address, routes.AddDirectHost(tunnelName, address, gateway, interfaceIndex));
    }

    // Aborts the attempts to the address that set out through the tunnel before its route existed.
    private bool Routed(IPAddress address, bool added)
    {
        if (added)
        {
            synReset.AbortThroughTunnel([address]);
        }

        return added;
    }

    /// <summary>
    /// Removes a host route.
    /// </summary>
    public void RemoveRoute(IPAddress address, uint interfaceIndex)
    {
        routes.RemoveDirectHost(tunnelName, address, interfaceIndex);
    }

    /// <summary>
    /// Routes one address into the tunnel and advertises it to the peer. The route goes in first: an advertised
    /// address with no route accepts inbound packets the host cannot answer.
    /// </summary>
    public bool TryTunnel(IPAddress address)
    {
        var index = TunnelIndex();
        if (index is null || peerPublicKey is null)
        {
            return false;
        }

        if (!routes.AddRangeRoute(address, index.Value))
        {
            return false;
        }

        allowedIps.AddAllowedIps(tunnelName, peerPublicKey, [Cidr(address)]);
        // The attempt that discovered this address is still waiting, carrying the source address it was given
        // before the route existed. A route cannot move it, so it is aborted and the app opens a new one.
        synReset.Abort([address]);
        return true;
    }

    /// <summary>
    /// Routes addresses into the tunnel in one batch: the routes go in one at a time, the advertisement as a single
    /// request, and no half-open connection is reset - these destinations are taken back before any traffic to them.
    /// </summary>
    public IReadOnlyList<IPAddress> AddTunnel(IReadOnlyList<IPAddress> addresses)
    {
        var index = TunnelIndex();
        if (addresses.Count == 0 || index is null || peerPublicKey is null)
        {
            return [];
        }

        var taken = new List<IPAddress>(addresses.Count);
        var cidrs = new List<string>(addresses.Count);
        foreach (var address in addresses)
        {
            if (routes.AddRangeRoute(address, index.Value))
            {
                taken.Add(address);
                cidrs.Add(Cidr(address));
            }
        }

        if (!allowedIps.AddAllowedIps(tunnelName, peerPublicKey, cidrs))
        {
            routes.RemoveTunnelRoutes(taken, index.Value);
            return [];
        }

        return taken;
    }

    /// <summary>
    /// Withdraws tunnelled addresses: their routes go now, so the traffic falls back to the physical path, and the
    /// advertisements leave with the next batched request.
    /// </summary>
    public void RemoveTunnel(IReadOnlyCollection<IPAddress> addresses)
    {
        var index = TunnelIndex();
        if (addresses.Count == 0 || index is null)
        {
            return;
        }

        routes.RemoveTunnelRoutes(addresses, index.Value);
        if (peerPublicKey is null)
        {
            return;
        }

        var cidrs = new List<string>(addresses.Count);
        foreach (var address in addresses)
        {
            cidrs.Add(Cidr(address));
        }

        allowedIps.QueueRemoveAllowedIps(tunnelName, peerPublicKey, cidrs);
    }

    private static string Cidr(IPAddress address)
    {
        return address.AddressFamily == System.Net.Sockets.AddressFamily.InterNetworkV6 ? $"{address}/128" : $"{address}/32";
    }

    private uint? TunnelIndex()
    {
        _tunnelIndex ??= routes.FindTunnelIndex(tunnelName);
        return _tunnelIndex;
    }

    /// <summary>
    /// Deletes host filters in one batch.
    /// </summary>
    public void DeleteFilters(IReadOnlyList<(ulong Out, ulong In)> filters, int generation)
    {
        if (!_killSwitch || filters.Count == 0)
        {
            return;
        }

        firewall.DeleteHostFilters(filters, generation);
    }

    /// <summary>
    /// Gateway of a route out the physical path: the hop toward the server, or, for a server on a network of this
    /// machine, the gateway its adapter leads out through.
    /// </summary>
    internal static IPAddress? BypassGateway(IPAddress? hop, Func<IPAddress?> adapterGateway)
    {
        return hop ?? adapterGateway();
    }

    private Hop ResolveHop()
    {
        var now = Environment.TickCount64;
        var cached = _hop;
        if (cached is not null && cached.InterfaceIndex != 0 && now - cached.Stamp < HopTtlMs)
        {
            return cached;
        }

        var (gateway, interfaceIndex) = hopProvider();
        var fresh = new Hop(gateway, interfaceIndex, now);
        if (interfaceIndex != 0)
        {
            _hop = fresh;
        }

        return fresh;
    }
}
