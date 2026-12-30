using System.Linq;
using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal interface ITunnelRoutes
{
    uint? FindTunnelIndex(string tunnelName);
    IReadOnlyList<string> LocalSubnets();
    bool AddTunnelRoute(IPAddress ip, uint tunnelInterfaceIndex);
    bool AddTunnelCidr(string cidr, uint tunnelInterfaceIndex);
    void RemoveTunnelCidr(string cidr, uint tunnelInterfaceIndex);
    void RemoveTunnelRoutes(IReadOnlyCollection<IPAddress> ips, uint tunnelInterfaceIndex);
}

/// <summary>
/// Manages tunnel route-table entries via iphlpapi.
/// </summary>
internal sealed partial class RouteManager(ILogger<RouteManager> logger) : ITunnelRoutes
{
    private const ushort AfInet = 2;
    private const ushort AfInet6 = 23;
    private const uint NoError = 0;
    private const uint ErrorObjectAlreadyExists = 5010;
    private const uint ErrorNotFound = 1168;
    private const uint MibIpProtoNetMgmt = 3; // RouteProtocolNetMgmt

    // What the route log says of a route that is not the client's to take back.
    private const string StoodBefore = "it stood there before the tunnel, so it stays when the tunnel goes";

    // Connected subnets change only with the host's network configuration, while the enumeration behind them costs
    // hundreds of milliseconds on an adapter- and route-heavy host - and the status snapshot asks every 2 seconds.
    // The TTL is a backstop for a missed change event, not the refresh path.
    private const long LocalSubnetsTtlMs = 60_000;
    private readonly Lock _subnetsLock = new();
    private IReadOnlyList<string>? _localSubnets;
    private long _localSubnetsStamp;
    private int _subnetsWatched;
    // Connected networks with the adapter each is on; dropped together with the local subnets.
    private IReadOnlyList<(string Cidr, uint Index)>? _localNetworks;
    private long _localNetworksStamp;

    // Interface indexes and whether each is an adapter of ours, read again when old or when an index is missing.
    private const long AdapterKindsTtlMs = 30_000;
    private const long AdapterKindsRetryMs = 2_000;
    private readonly Lock _adapterKindsLock = new();
    private Dictionary<uint, bool> _adapterKinds = [];
    private long _adapterKindsStamp;

    // Tunnel routes this instance installed, so a delete calls DeleteIpForwardEntry2 on the remembered row (O(1))
    // instead of reading and scanning the whole OS forwarding table. The scan stays the fallback for a route we
    // did not install this session (a previous run's) or one the OS has since altered. Guarded by _addedLock.
    private readonly Dictionary<RouteKey, MIB_IPFORWARD_ROW2> _added = [];
    private readonly object _addedLock = new();

    // The tunnel adapter's own addresses: Windows keeps the routes to them, so none is put or taken off here.
    private volatile IReadOnlyCollection<IPAddress> _own = [];

    private readonly record struct RouteKey(ushort Family, uint A0, uint A1, uint A2, uint A3, byte Prefix, uint IfIndex);

    private static RouteKey KeyOf(IPAddress ip, byte prefix, uint ifIndex)
    {
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var b = ip.GetAddressBytes();
            return new RouteKey(AfInet6, BitConverter.ToUInt32(b, 0), BitConverter.ToUInt32(b, 4), BitConverter.ToUInt32(b, 8), BitConverter.ToUInt32(b, 12), prefix, ifIndex);
        }

        return new RouteKey(AfInet, ToRouteAddress(ip), 0, 0, 0, prefix, ifIndex);
    }

    private void Remember(IPAddress ip, byte prefix, uint ifIndex, in MIB_IPFORWARD_ROW2 row)
    {
        lock (_addedLock)
        {
            _added[KeyOf(ip, prefix, ifIndex)] = row;
        }
    }

    // Deletes a recorded route.
    private bool TryDeleteRemembered(IPAddress ip, byte prefix, uint ifIndex)
    {
        var row = default(MIB_IPFORWARD_ROW2);
        lock (_addedLock)
        {
            if (!_added.Remove(KeyOf(ip, prefix, ifIndex), out row))
            {
                return false;
            }
        }

        return DeleteIpForwardEntry2(ref row) == NoError;
    }

    /// <summary>
    /// Adds a host route for the endpoint via the physical gateway.
    /// </summary>
    public bool AddEndpointExclusion(string name, IPAddress endpoint)
    {
        using var turn = TakeRoutesTurn();
        var (hop, interfaceIndex) = EndpointHop(endpoint);
        var six = endpoint.AddressFamily == AddressFamily.InterNetworkV6;
        var prefix = (byte)(six ? 128 : 32);
        var (reachable, gateway) = PlanEndpointRoute(endpoint, interfaceIndex, hop);
        if (!reachable)
        {
            RouteLog.Write("endpoint-excl", $"{endpoint}/{prefix}", "physical gw", ok: false, "no route found");
            return false;
        }

        if (gateway is null)
        {
            return true;
        }

        var row = six ? CreateV6() : NewRow(endpoint, prefix, interfaceIndex, gateway);
        MIB_IPFORWARD_ROW2 CreateV6()
        {
            var nextHop = ToHop(gateway);
            return NewRowV6(endpoint, prefix, interfaceIndex, nextHop);
        }

        var result = CreateIpForwardEntry2(ref row);
        var ok = result is NoError or ErrorObjectAlreadyExists;
        var record = RouteStateFile.Through(endpoint.ToString(), interfaceIndex, gateway.ToString());
        var ours = Ours(result, new Lazy<RouteStateFile.Held>(() => RouteStateFile.Recorded(TunnelPaths.RouteStateFiles())), record);
        RouteLog.Write("endpoint-excl", $"{endpoint}/{prefix}", $"{gateway} if{interfaceIndex}", ok, ok && !ours ? StoodBefore : null);
        if (ours)
        {
            PersistStateAdds(TunnelPaths.RouteStateFile(name), [record]);
        }

        return ok;
    }

    internal static (bool Reachable, IPAddress? Gateway) PlanEndpointRoute(
        IPAddress endpoint,
        uint interfaceIndex,
        IPAddress? hop)
    {
        if (interfaceIndex == 0 || hop is not null && hop.AddressFamily != endpoint.AddressFamily)
        {
            return (false, null);
        }

        if (IPAddress.IsLoopback(endpoint))
        {
            return (true, null);
        }

        var direct = endpoint.AddressFamily == AddressFamily.InterNetworkV6 ? IPAddress.IPv6Any : IPAddress.Any;
        return (true, hop ?? direct);
    }

    /// <summary>
    /// Removes the endpoint host route.
    /// </summary>
    public void RemoveEndpointExclusion(string name, IPAddress endpoint)
    {
        if (IPAddress.IsLoopback(endpoint))
        {
            return;
        }

        using var turn = TakeRoutesTurn();
        var path = TunnelPaths.RouteStateFile(name);
        var held = RouteStateFile.HeldElsewhere(path, TunnelPaths.RouteStateFiles());
        var entry = endpoint.ToString();
        var prefix = endpoint.AddressFamily == AddressFamily.InterNetworkV6 ? 128 : 32;
        foreach (var record in RouteStateFile.Read(path).Where(line => RouteStateFile.Entry(line) == entry))
        {
            if (held.Holds(record))
            {
                RouteLog.Write("keep endpoint", $"{endpoint}/{prefix}", HopOf(record), ok: true, "another tunnel stands on it");
            }
            else
            {
                var result = DeleteRecorded(record);
                RouteLog.Write("rm endpoint", $"{endpoint}/{prefix}", HopOf(record), result is NoError or ErrorNotFound, Said(result));
            }

            UpdateState(name, record, add: false);
        }
    }

    /// <summary>
    /// Removes the endpoint-exclusion routes the named tunnel left.
    /// </summary>
    public void RemoveEndpointExclusions(string name)
    {
        using var turn = TakeRoutesTurn();
        RestoreExclusionFile(TunnelPaths.RouteStateFile(name));
    }

    /// <summary>
    /// Removes endpoint-exclusion routes left by a previous run. <paramref name="abortIf"/> stands the cleanup
    /// down once a tunnel bring-up is requested, so a boot pass cannot remove a connect's live exclusion.
    /// <paramref name="keep"/> names the tunnels whose records the sweep leaves alone.
    /// </summary>
    public void RestoreSavedExclusions(Func<bool>? abortIf = null, IEnumerable<string>? keep = null)
    {
        using var turn = TakeRoutesTurn();
        var owned = TunnelPaths.Owned(keep, TunnelPaths.RouteStateFile);
        foreach (var file in TunnelPaths.RouteStateFiles())
        {
            if (abortIf?.Invoke() == true)
            {
                return;
            }

            if (owned.Contains(file))
            {
                continue;
            }

            RestoreExclusionFile(file);
        }
    }

    // Reverts one endpoint-exclusion record and drops it; a route another tunnel records stays.
    private static void RestoreExclusionFile(string path)
    {
        var held = RouteStateFile.HeldElsewhere(path, TunnelPaths.RouteStateFiles());
        foreach (var record in RouteStateFile.Read(path))
        {
            if (!held.Holds(record))
            {
                DeleteRecorded(record);
            }
        }

        TryDelete(path);
    }

    /// <summary>
    /// Pins LAN ranges to the physical gateway in full-tunnel mode; a range another VPN leads is pinned to its adapter.
    /// </summary>
    public bool AddLanExclusions(string name, bool dualStack, IReadOnlyList<string> extraCidrs, Func<uint, bool>? ledByOther = null)
    {
        using var turn = TakeRoutesTurn();
        var any = false;
        var added = new List<string>();
        var recorded = new Lazy<RouteStateFile.Held>(() => RouteStateFile.Recorded(TunnelPaths.LanStateFiles()));

        // IPv4 bypass CIDRs routed out the physical gateway.
        foreach (var cidr in extraCidrs)
        {
            var slash = cidr.IndexOf('/');
            if (slash < 0
                || !IPAddress.TryParse(cidr[..slash], out var dest)
                || dest.AddressFamily != AddressFamily.InterNetwork
                || !byte.TryParse(cidr[(slash + 1)..], out var prefix))
            {
                continue;
            }

            var (gateway, interfaceIndex) = FindPhysicalGateway(dest);
            if (gateway is null && ledByOther?.Invoke(interfaceIndex) != true)
            {
                continue;
            }

            var hop = gateway ?? IPAddress.Any;
            var row = NewRow(dest, prefix, interfaceIndex, gateway);
            var result = CreateIpForwardEntry2(ref row);
            var ok = result is NoError or ErrorObjectAlreadyExists;
            var record = RouteStateFile.Through($"{dest}/{prefix}", interfaceIndex, hop.ToString());
            var ours = Ours(result, recorded, record);
            RouteLog.Write("lan-excl", $"{dest}/{prefix}", $"{hop} if{interfaceIndex}", ok, ok && !ours ? StoodBefore : null);
            if (ours)
            {
                added.Add(record);
            }

            any |= ok;
        }

        // v6 LAN exclusion on a dual-stack tunnel: the unique-local subnets this host sits on, not the range
        // they come from - a range-wide pin also takes the addresses another VPN carries.
        if (dualStack)
        {
            foreach (var (dest, prefix) in ScanLocalV6Subnets())
            {
                if (FindBestV6Route(dest) is not { } best)
                {
                    continue;
                }

                var row = NewRowV6(dest, prefix, best.InterfaceIndex, best.NextHop);
                var result = CreateIpForwardEntry2(ref row);
                var ok = result is NoError or ErrorObjectAlreadyExists;
                var record = RouteStateFile.Through($"{dest}/{prefix}", best.InterfaceIndex, ToAddress(best.NextHop).ToString());
                var ours = Ours(result, recorded, record);
                RouteLog.Write("lan-excl6", $"{dest}/{prefix}", $"if{best.InterfaceIndex}", ok, ok && !ours ? StoodBefore : null);
                if (ours)
                {
                    added.Add(record);
                }

                any |= ok;
            }
        }

        PersistStateAdds(TunnelPaths.LanStateFile(name), added);
        return any;
    }

    /// <summary>
    /// Adds a host route for one address through the given physical hop.
    /// </summary>
    public bool AddDirectHost(string tunnel, IPAddress address, IPAddress? gateway, uint interfaceIndex)
    {
        return AddOwnedHostRoute(tunnel, address, gateway, interfaceIndex, metric: 1);
    }

    /// <summary>
    /// Removes a host route added by <see cref="AddDirectHost"/>.
    /// </summary>
    public void RemoveDirectHost(string tunnel, IPAddress address, uint interfaceIndex)
    {
        RemoveOwnedHostRoutes(tunnel, address, interfaceIndex, metric: 1);
    }

    /// <summary>
    /// Adds a host route for one address into the gateway adapter.
    /// </summary>
    public bool AddGatewayHost(string tunnel, IPAddress address, uint interfaceIndex, IPAddress hop)
    {
        var ok = AddOwnedHostRoute(tunnel, address, hop, interfaceIndex, metric: 0);
        RouteLog.Write("gateway +host", $"{address}/32", $"{hop} if{interfaceIndex}", ok);
        return ok;
    }

    /// <summary>
    /// Removes a host route added by <see cref="AddGatewayHost"/>.
    /// </summary>
    public void RemoveGatewayHost(string tunnel, IPAddress address, uint interfaceIndex)
    {
        RemoveOwnedHostRoutes(tunnel, address, interfaceIndex, metric: 0);
    }

    /// <summary>
    /// Adds a host route to the server of another VPN through the physical hop; true when the route is this session's
    /// to take back, false when it stood before or could not be put.
    /// </summary>
    public bool AddOtherServerRoute(IPAddress address, IPAddress? gateway, uint interfaceIndex)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || interfaceIndex == 0)
        {
            return false;
        }

        var row = NewRow(address, 32, interfaceIndex, gateway);
        var result = CreateIpForwardEntry2(ref row);
        if (result == NoError)
        {
            Remember(address, 32, interfaceIndex, row);
        }

        RouteLog.Write("other-vpn server", $"{address}/32", $"{gateway?.ToString() ?? "on-link"} if{interfaceIndex}", result is NoError or ErrorObjectAlreadyExists, result == ErrorObjectAlreadyExists ? StoodBefore : Said(result));
        return result == NoError;
    }

    /// <summary>
    /// Removes a host route <see cref="AddOtherServerRoute"/> put; one that stood before stays.
    /// </summary>
    public void RemoveOtherServerRoute(IPAddress address, uint interfaceIndex)
    {
        var gone = TryDeleteRemembered(address, 32, interfaceIndex);
        RouteLog.Write("rm other-vpn server", $"{address}/32", $"if{interfaceIndex}", gone);
    }

    /// <summary>
    /// Whether another program keeps this address on a host route of its own through an adapter other than the
    /// tunnel, the way a VPN pins its server to the physical path.
    /// </summary>
    public bool HeldByAnother(IPAddress address, uint? tunnelIndex)
    {
        return HolderOf(address, tunnelIndex) is not null;
    }

    /// <summary>
    /// The adapter of the host route another program keeps this address on; null when there is no such route.
    /// </summary>
    public uint? HolderOf(IPAddress address, uint? tunnelIndex)
    {
        var v6 = address.AddressFamily == AddressFamily.InterNetworkV6;
        var dest = new SOCKADDR_INET { si_family = v6 ? AfInet6 : AfInet };
        if (v6)
        {
            WriteV6(ref dest, address);
        }
        else
        {
            dest.sin_addr = ToRouteAddress(address);
        }

        var best = new MIB_IPFORWARD_ROW2();
        var bestSource = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref dest, 0, ref best, ref bestSource) != NoError)
        {
            return null;
        }

        var found = best.DestinationPrefix.Prefix;
        var same = v6
            ? found.si_family == AfInet6 && V6Equals(found, address)
            : found.si_family == AfInet && found.sin_addr == dest.sin_addr;
        var installed = Installed(address, best.DestinationPrefix.PrefixLength, best.InterfaceIndex);
        return ForeignHostRoute(v6, same, best.DestinationPrefix.PrefixLength, best.InterfaceIndex, tunnelIndex, installed)
            ? best.InterfaceIndex
            : null;
    }

    /// <summary>
    /// Whether a best route is a host route to the address itself that neither the tunnel nor this agent holds.
    /// </summary>
    internal static bool ForeignHostRoute(bool v6, bool sameAddress, byte prefixLength, uint interfaceIndex, uint? tunnelIndex, bool installedHere)
    {
        return sameAddress
            && prefixLength == (v6 ? 128 : 32)
            && interfaceIndex != tunnelIndex
            && !installedHere;
    }

    // Whether this agent installed the route for this exact destination, prefix and interface.
    private bool Installed(IPAddress ip, byte prefix, uint ifIndex)
    {
        lock (_addedLock)
        {
            return _added.ContainsKey(KeyOf(ip, prefix, ifIndex));
        }
    }

    /// <summary>
    /// Physical next hop toward a probe address. Probe with a destination that already routes off-tunnel (the
    /// endpoint), so the answer stays the underlay hop after the tunnel's default halves are installed.
    /// </summary>
    public static (IPAddress? Gateway, uint InterfaceIndex) UnderlayHop(IPAddress probe)
    {
        return FindPhysicalGateway(probe);
    }

    /// <summary>
    /// The gateway the adapter leads out through toward the address; null when it reaches the address on-link or not
    /// at all.
    /// </summary>
    public static IPAddress? GatewayOn(IPAddress address, uint interfaceIndex)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || interfaceIndex == 0)
        {
            return null;
        }

        var dest = ToSockaddr(address);
        var best = new MIB_IPFORWARD_ROW2();
        var source = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, interfaceIndex, IntPtr.Zero, ref dest, 0, ref best, ref source) != NoError
            || best.InterfaceIndex != interfaceIndex
            || best.NextHop.si_family != AfInet
            || best.NextHop.sin_addr == 0)
        {
            return null;
        }

        return new IPAddress(BitConverter.GetBytes(best.NextHop.sin_addr));
    }

    /// <summary>
    /// The path the machine keeps for an address beside the tunnel; null when only a default route or an adapter of
    /// ours leads there.
    /// </summary>
    public (IPAddress? Gateway, uint InterfaceIndex)? OwnPath(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        var dest = new SOCKADDR_INET { si_family = AfInet, sin_addr = ToRouteAddress(address) };
        var best = new MIB_IPFORWARD_ROW2();
        var bestSource = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref dest, 0, ref best, ref bestSource) != NoError
            || !KeepsOwnPath(best.DestinationPrefix.PrefixLength, IsOwnAdapter(best.InterfaceIndex)))
        {
            return null;
        }

        var gateway = best.NextHop.si_family != AfInet || best.NextHop.sin_addr == 0
            ? null
            : new IPAddress(BitConverter.GetBytes(best.NextHop.sin_addr));
        return (gateway, best.InterfaceIndex);
    }

    /// <summary>
    /// Whether a best route is a path of the machine's own: narrower than a default route and its halves, and not
    /// through an adapter of ours.
    /// </summary>
    internal static bool KeepsOwnPath(byte prefixLength, bool ownAdapter)
    {
        return prefixLength > 1 && !ownAdapter;
    }

    /// <summary>
    /// Whether an adapter that is not ours has a route to the address.
    /// </summary>
    public bool ReachesBeside(IPAddress address) => EndpointHop(address).InterfaceIndex != 0;

    /// <summary>
    /// Finds the route beside the client's adapters.
    /// </summary>
    public (IPAddress? Gateway, uint InterfaceIndex) EndpointHop(IPAddress address)
    {
        var best = FindPhysicalGateway(address);
        if (best.InterfaceIndex == 0 || !IsOwnAdapter(best.InterfaceIndex))
        {
            return best;
        }

        foreach (var nic in NetworkAdapters.All())
        {
            if (nic.OperationalStatus != OperationalStatus.Up
                || nic.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || IsTunnelAdapter(nic)
                || AdapterIndex(nic, address.AddressFamily) is not { } index)
            {
                continue;
            }

            var beside = FindPhysicalGateway(address, index);
            if (beside.InterfaceIndex == index)
            {
                return beside;
            }
        }

        return (null, 0);
    }

    // The address as the routing calls take it.
    private static SOCKADDR_INET ToSockaddr(IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetworkV6)
        {
            return new SOCKADDR_INET { si_family = AfInet, sin_addr = ToRouteAddress(address) };
        }

        var bytes = address.GetAddressBytes();
        return new SOCKADDR_INET
        {
            si_family = AfInet6,
            sin6_addr_0 = BitConverter.ToUInt32(bytes, 0),
            sin6_addr_1 = BitConverter.ToUInt32(bytes, 4),
            sin6_addr_2 = BitConverter.ToUInt32(bytes, 8),
            sin6_addr_3 = BitConverter.ToUInt32(bytes, 12),
            sin6_scope_id = (uint)address.ScopeId,
        };
    }

    // The adapter's interface index for the family.
    private static uint? AdapterIndex(NetworkInterface nic, AddressFamily family)
    {
        try
        {
            var properties = nic.GetIPProperties();
            var index = family == AddressFamily.InterNetworkV6 ? properties.GetIPv6Properties()?.Index : properties.GetIPv4Properties()?.Index;
            return index is { } found ? (uint)found : null;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    /// <summary>
    /// Drops what is known about the adapters, so the next look reads them anew.
    /// </summary>
    public void ForgetAdapterKinds()
    {
        lock (_adapterKindsLock)
        {
            _adapterKinds = [];
            _adapterKindsStamp = 0;
        }
    }

    /// <summary>
    /// Whether the adapter with this index is one of the client's; an index among no adapter counts as the client's.
    /// </summary>
    public bool IsOwnAdapter(uint interfaceIndex)
    {
        var now = Environment.TickCount64;
        lock (_adapterKindsLock)
        {
            var age = now - _adapterKindsStamp;
            var known = _adapterKinds.TryGetValue(interfaceIndex, out var own);
            if (_adapterKindsStamp != 0 && age < (known ? AdapterKindsTtlMs : AdapterKindsRetryMs))
            {
                return known && own;
            }
        }

        var kinds = new Dictionary<uint, bool>();
        foreach (var nic in NetworkAdapters.All())
        {
            if (Ipv4Index(nic) is { } index)
            {
                kinds[(uint)index] = IsTunnelAdapter(nic);
            }
        }

        lock (_adapterKindsLock)
        {
            _adapterKinds = kinds;
            _adapterKindsStamp = now;
        }

        return kinds.TryGetValue(interfaceIndex, out var fresh) && fresh;
    }

    /// <summary>
    /// Returns whether the adapter is one of ours.
    /// </summary>
    public static bool IsTunnelAdapter(NetworkInterface ni)
    {
        return IsTunnelAdapter(ni.Name, ni.Description);
    }

    /// <summary>
    /// Whether an adapter with this name and description is one of the client's.
    /// </summary>
    public static bool IsTunnelAdapter(string name, string description)
    {
        return name.StartsWith("AmneziaGeo", StringComparison.OrdinalIgnoreCase)
            || description.Contains("WireGuard", StringComparison.OrdinalIgnoreCase)
            || description.Contains("AmneziaWG", StringComparison.OrdinalIgnoreCase)
            || description.Contains("Wintun", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Lists connected local IPv4 subnets.
    /// </summary>
    public IReadOnlyList<string> LocalSubnets()
    {
        WatchAddressChanges();
        lock (_subnetsLock)
        {
            if (_localSubnets is not null && Environment.TickCount64 - _localSubnetsStamp < LocalSubnetsTtlMs)
            {
                return _localSubnets;
            }
        }

        // Scanned outside the lock: a concurrent caller repeats the work instead of stalling behind it.
        var scanned = ScanLocalSubnets();
        lock (_subnetsLock)
        {
            _localSubnets = scanned;
            _localSubnetsStamp = Environment.TickCount64;
        }

        return scanned;
    }

    /// <summary>
    /// Whether the address falls inside any of the IPv4 CIDRs.
    /// </summary>
    public static bool IsWithinSubnets(IPAddress address, IReadOnlyList<string> cidrs)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        foreach (var cidr in cidrs)
        {
            var slash = cidr.IndexOf('/');
            if (slash <= 0
                || !IPAddress.TryParse(cidr[..slash], out var network)
                || network.AddressFamily != AddressFamily.InterNetwork
                || !int.TryParse(cidr[(slash + 1)..], out var prefix)
                || prefix is < 0 or > 32)
            {
                continue;
            }

            if (InRange(address, network, prefix))
            {
                return true;
            }
        }

        return false;
    }

    // Drops the cached subnets on any address or availability change.
    private void WatchAddressChanges()
    {
        if (Interlocked.Exchange(ref _subnetsWatched, 1) == 1)
        {
            return;
        }

        try
        {
            NetworkChange.NetworkAddressChanged += (_, _) => InvalidateLocalSubnets();
            NetworkChange.NetworkAvailabilityChanged += (_, _) => InvalidateLocalSubnets();
        }
        catch (NetworkInformationException)
        {
            // No change notifications: the TTL alone keeps the cache fresh.
        }
    }

    private void InvalidateLocalSubnets()
    {
        lock (_subnetsLock)
        {
            _localSubnets = null;
            _localNetworks = null;
        }
    }

    /// <summary>
    /// The adapter whose connected network holds the address; null when no connected network does.
    /// </summary>
    public uint? OnLinkIndex(IPAddress address)
    {
        WatchAddressChanges();
        foreach (var (cidr, index) in CachedNetworks() ?? RefreshNetworks())
        {
            if (IsWithinSubnets(address, [cidr]))
            {
                return index;
            }
        }

        return null;
    }

    // The connected networks read before, while they are fresh.
    private IReadOnlyList<(string Cidr, uint Index)>? CachedNetworks()
    {
        lock (_subnetsLock)
        {
            return _localNetworks is not null && Environment.TickCount64 - _localNetworksStamp < LocalSubnetsTtlMs
                ? _localNetworks
                : null;
        }
    }

    // Reads the connected networks again and keeps them.
    private IReadOnlyList<(string Cidr, uint Index)> RefreshNetworks()
    {
        var scanned = ScanLocalNetworks();
        lock (_subnetsLock)
        {
            _localNetworks = scanned;
            _localNetworksStamp = Environment.TickCount64;
        }

        return scanned;
    }

    // Connected IPv4 networks of the adapters that are not ours, each with its adapter.
    private static IReadOnlyList<(string Cidr, uint Index)> ScanLocalNetworks()
    {
        var result = new List<(string Cidr, uint Index)>();
        foreach (var ni in NetworkAdapters.All())
        {
            if (ni.OperationalStatus != OperationalStatus.Up
                || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || IsTunnelAdapter(ni)
                || Ipv4Index(ni) is not { } index)
            {
                continue;
            }

            foreach (var ua in UnicastAddresses(ni))
            {
                var prefix = ua.PrefixLength;
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork || prefix is <= 0 or >= 31)
                {
                    continue;
                }

                var network = NetworkAddress(ua.Address, prefix);
                if (!IsLinkLocal(network, prefix))
                {
                    result.Add(($"{network}/{prefix}", (uint)index));
                }
            }
        }

        return result;
    }

    private static IReadOnlyList<string> ScanLocalSubnets()
    {
        var result = new List<string>();
        foreach (var ni in NetworkAdapters.All())
        {
            if (ni.OperationalStatus != OperationalStatus.Up
                || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || IsTunnelAdapter(ni))
            {
                continue;
            }

            foreach (var ua in UnicastAddresses(ni))
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetwork)
                {
                    continue;
                }

                var prefix = ua.PrefixLength;
                if (prefix is <= 0 or >= 31)
                {
                    continue; // /31-/32 is host, /0 is default - neither is a LAN
                }

                var network = NetworkAddress(ua.Address, prefix);
                if (IsLinkLocal(network, prefix))
                {
                    continue; // APIPA link-local, no real LAN
                }

                var cidr = $"{network}/{prefix}";
                if (!result.Contains(cidr))
                {
                    result.Add(cidr);
                }
            }
        }

        return result;
    }

    // Connected unique-local IPv6 subnets: the v6 counterpart of the connected IPv4 subnets, and the only v6
    // addresses a LAN bypass has any business pinning to the physical link.
    private static IReadOnlyList<(IPAddress Network, byte Prefix)> ScanLocalV6Subnets()
    {
        var result = new List<(IPAddress Network, byte Prefix)>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var ni in NetworkAdapters.All())
        {
            if (ni.OperationalStatus != OperationalStatus.Up
                || ni.NetworkInterfaceType is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || IsTunnelAdapter(ni))
            {
                continue;
            }

            foreach (var ua in UnicastAddresses(ni))
            {
                if (ua.Address.AddressFamily != AddressFamily.InterNetworkV6 || !IsUniqueLocal(ua.Address))
                {
                    continue;
                }

                var prefix = ua.PrefixLength;
                if (prefix is <= 0 or >= 127)
                {
                    continue; // /127-/128 is host, /0 is default - neither is a LAN
                }

                var network = NetworkAddress(ua.Address, prefix);
                if (seen.Add($"{network}/{prefix}"))
                {
                    result.Add((network, (byte)prefix));
                }
            }
        }

        return result;
    }

    // fc00::/7, the IPv6 range that answers to RFC1918.
    private static bool IsUniqueLocal(IPAddress address)
    {
        return (address.GetAddressBytes()[0] & 0xFE) == 0xFC;
    }

    /// <summary>
    /// Default bypass set: the subnets this host is connected to. A whole private range is never pinned - it
    /// would outrank the default route of another VPN and take its traffic off it, and it would send every
    /// address inside it past the tunnel in the clear.
    /// </summary>
    public IReadOnlyList<string> DefaultExclusionEntries()
    {
        return LocalSubnets();
    }

    // APIPA link-local 169.254/16 has no real LAN.
    private static bool IsLinkLocal(IPAddress network, int prefix)
        => prefix >= 16 && InRange(network, IPAddress.Parse("169.254.0.0"), 16);

    private static IPAddress NetworkAddress(IPAddress ip, int prefix)
    {
        var bytes = ip.GetAddressBytes();
        var mask = PrefixToMask(prefix, bytes.Length);
        for (var i = 0; i < bytes.Length; i++)
        {
            bytes[i] &= mask[i];
        }

        return new IPAddress(bytes);
    }

    private static bool InRange(IPAddress addr, IPAddress network, int prefix)
    {
        var a = addr.GetAddressBytes();
        var n = network.GetAddressBytes();
        var mask = PrefixToMask(prefix);
        for (var i = 0; i < 4; i++)
        {
            if ((a[i] & mask[i]) != (n[i] & mask[i]))
            {
                return false;
            }
        }

        return true;
    }

    private static byte[] PrefixToMask(int prefix)
    {
        return PrefixToMask(prefix, 4);
    }

    private static byte[] PrefixToMask(int prefix, int length)
    {
        var mask = new byte[length];
        for (var i = 0; i < prefix && i < length * 8; i++)
        {
            mask[i / 8] |= (byte)(0x80 >> (i % 8));
        }

        return mask;
    }

    /// <summary>
    /// Removes the LAN-bypass exclusion routes installed for a tunnel.
    /// </summary>
    public void RemoveLanExclusions(string name)
    {
        using var turn = TakeRoutesTurn();
        RestoreLanFile(TunnelPaths.LanStateFile(name));
    }

    /// <summary>
    /// Takes back the ranges kept out of the tunnel that an adapter of another VPN leads itself; returns how many went.
    /// </summary>
    public int ReleaseLanExclusions(string name, IReadOnlyCollection<uint> others)
    {
        if (others.Count == 0)
        {
            return 0;
        }

        using var turn = TakeRoutesTurn();
        var path = TunnelPaths.LanStateFile(name);
        var held = RouteStateFile.HeldElsewhere(path, TunnelPaths.LanStateFiles());
        var released = 0;
        foreach (var record in RouteStateFile.Read(path))
        {
            var entry = RouteStateFile.Entry(record);
            if (held.Holds(record)
                || RouteStateFile.Hop(record) is not { } through
                || others.Contains(through.Interface)
                || !LedByAnother(entry, others))
            {
                continue;
            }

            var result = DeleteRecorded(record);
            RouteLog.Write("rm lan-excl", entry, HopOf(record), result is NoError or ErrorNotFound, "another VPN leads it");
            RouteStateFile.Update(path, record, add: false);
            released++;
        }

        return released;
    }

    // Whether one of the adapters has a route of its own that covers the range, narrower than a default route.
    private static bool LedByAnother(string cidr, IReadOnlyCollection<uint> others)
    {
        var slash = cidr.IndexOf('/');
        if (slash < 0
            || !IPAddress.TryParse(cidr[..slash], out var dest)
            || dest.AddressFamily != AddressFamily.InterNetwork
            || !byte.TryParse(cidr[(slash + 1)..], out var prefix))
        {
            return false;
        }

        return others.Any(index => LeadsRange(index, dest, prefix));
    }

    /// <summary>
    /// Whether the adapter leads the range by a route of its own, narrower than a default route and its halves.
    /// </summary>
    public static bool LeadsRange(uint interfaceIndex, IPAddress network, byte prefix)
    {
        return BestOn(interfaceIndex, network) is { } best
            && best.DestinationPrefix.PrefixLength > 1
            && best.DestinationPrefix.PrefixLength <= prefix;
    }

    /// <summary>
    /// Whether the adapter leads a default route of its own.
    /// </summary>
    public static bool HoldsDefault(uint interfaceIndex)
    {
        return BestOn(interfaceIndex, IPAddress.Parse("192.0.2.1")) is { } best && best.DestinationPrefix.PrefixLength == 0;
    }

    public static bool ReachesOn(uint interfaceIndex, IPAddress address)
    {
        if (interfaceIndex == 0)
        {
            return false;
        }

        var destination = new SOCKADDR_INET { si_family = address.AddressFamily == AddressFamily.InterNetworkV6 ? AfInet6 : AfInet };
        if (address.AddressFamily == AddressFamily.InterNetworkV6)
        {
            WriteV6(ref destination, address);
        }
        else
        {
            destination.sin_addr = ToRouteAddress(address);
        }

        var route = new MIB_IPFORWARD_ROW2();
        var source = new SOCKADDR_INET();
        return GetBestRoute2(IntPtr.Zero, interfaceIndex, IntPtr.Zero, ref destination, 0, ref route, ref source) == NoError
            && route.InterfaceIndex == interfaceIndex;
    }

    // The best route the adapter has toward the address, null when it has none.
    private static MIB_IPFORWARD_ROW2? BestOn(uint interfaceIndex, IPAddress address)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || interfaceIndex == 0)
        {
            return null;
        }

        var dest = ToSockaddr(address);
        var best = new MIB_IPFORWARD_ROW2();
        var source = new SOCKADDR_INET();
        return GetBestRoute2(IntPtr.Zero, interfaceIndex, IntPtr.Zero, ref dest, 0, ref best, ref source) == NoError && best.InterfaceIndex == interfaceIndex
            ? best
            : null;
    }

    /// <summary>
    /// Adds a route for the range on the adapter without a gateway; true when the route is this session's to take back,
    /// false when it stood before or could not be put.
    /// </summary>
    public bool AddOnLinkRange(IPAddress network, byte prefix, uint interfaceIndex)
    {
        if (network.AddressFamily != AddressFamily.InterNetwork || interfaceIndex == 0)
        {
            return false;
        }

        var row = NewRow(network, prefix, interfaceIndex, null);
        var result = CreateIpForwardEntry2(ref row);
        if (result == NoError)
        {
            Remember(network, prefix, interfaceIndex, row);
        }

        RouteLog.Write("other-vpn range", $"{network}/{prefix}", $"on-link if{interfaceIndex}", result is NoError or ErrorObjectAlreadyExists, result == ErrorObjectAlreadyExists ? StoodBefore : Said(result));
        return result == NoError;
    }

    /// <summary>
    /// Removes a route <see cref="AddOnLinkRange"/> put; one that stood before stays.
    /// </summary>
    public void RemoveOnLinkRange(IPAddress network, byte prefix, uint interfaceIndex)
    {
        var gone = TryDeleteRemembered(network, prefix, interfaceIndex);
        RouteLog.Write("rm other-vpn range", $"{network}/{prefix}", $"if{interfaceIndex}", gone);
    }

    /// <summary>
    /// Removes LAN-bypass exclusion routes left by a previous run. <paramref name="abortIf"/> stands the cleanup
    /// down once a tunnel bring-up is requested, so a boot pass cannot remove a connect's live exclusions.
    /// <paramref name="keep"/> names the tunnels whose records the sweep leaves alone.
    /// </summary>
    public void RestoreSavedLanExclusions(Func<bool>? abortIf = null, IEnumerable<string>? keep = null)
    {
        using var turn = TakeRoutesTurn();
        var owned = TunnelPaths.Owned(keep, TunnelPaths.LanStateFile);
        foreach (var file in TunnelPaths.LanStateFiles())
        {
            if (abortIf?.Invoke() == true)
            {
                return;
            }

            if (owned.Contains(file))
            {
                continue;
            }

            RestoreLanFile(file);
        }
    }

    // Reverts one LAN-bypass record and drops it; a route another tunnel records stays.
    private static void RestoreLanFile(string path)
    {
        var held = RouteStateFile.HeldElsewhere(path, TunnelPaths.LanStateFiles());
        var kept = 0;
        foreach (var record in RouteStateFile.Read(path))
        {
            if (held.Holds(record))
            {
                kept++;
                continue;
            }

            var result = DeleteRecorded(record);
            RouteLog.Write("rm lan-excl", RouteStateFile.Entry(record), HopOf(record), result is NoError or ErrorNotFound, Said(result));
        }

        if (kept > 0)
        {
            RouteLog.Write("keep lan-excl", $"{kept} route(s)", "physical", ok: true, "another tunnel stands on them");
        }

        TryDelete(path);
    }

    /// <summary>
    /// Whether a route asked for is the client's to take back: one it put, or one already there that a tunnel of
    /// the client records.
    /// </summary>
    internal static bool Ours(uint result, Lazy<RouteStateFile.Held> recorded, string record)
    {
        return result == NoError || (result == ErrorObjectAlreadyExists && recorded.Value.Holds(record));
    }

    // Takes back the route a record names.
    private static uint DeleteRecorded(string record)
    {
        var entry = RouteStateFile.Entry(record);
        if (RouteStateFile.Hop(record) is not { } through || !IPAddress.TryParse(through.Hop, out var hop))
        {
            DeleteCidrRoute(entry);
            return NoError;
        }

        var slash = entry.IndexOf('/');
        if (!IPAddress.TryParse(slash >= 0 ? entry[..slash] : entry, out var ip) || ip.AddressFamily != hop.AddressFamily)
        {
            return ErrorNotFound;
        }

        var v6 = ip.AddressFamily == AddressFamily.InterNetworkV6;
        var prefix = slash >= 0 && byte.TryParse(entry[(slash + 1)..], out var p) ? p : (byte)(v6 ? 128 : 32);
        var row = v6 ? NewRowV6(ip, prefix, through.Interface, ToHop(hop)) : NewRow(ip, prefix, through.Interface, hop);
        return DeleteIpForwardEntry2(ref row);
    }

    // The hop of a record as the route log words it.
    private static string HopOf(string record)
    {
        return RouteStateFile.Hop(record) is { } through ? $"{through.Hop} if{through.Interface}" : "physical";
    }

    // What the route log adds about a route that was not taken back.
    private static string? Said(uint result)
    {
        return result switch
        {
            NoError => null,
            ErrorNotFound => "it was gone already",
            _ => $"error {result}",
        };
    }

    // The hop of a record as the routing calls take it.
    private static SOCKADDR_INET ToHop(IPAddress hop)
    {
        var address = ToSockaddr(hop);
        address.sin6_scope_id = (uint)hop.ScopeId;
        return address;
    }

    // The address the routing calls gave.
    private static IPAddress ToAddress(SOCKADDR_INET address)
    {
        if (address.si_family == AfInet)
        {
            return new IPAddress(BitConverter.GetBytes(address.sin_addr));
        }

        var bytes = new byte[16];
        BitConverter.TryWriteBytes(bytes.AsSpan(0), address.sin6_addr_0);
        BitConverter.TryWriteBytes(bytes.AsSpan(4), address.sin6_addr_1);
        BitConverter.TryWriteBytes(bytes.AsSpan(8), address.sin6_addr_2);
        BitConverter.TryWriteBytes(bytes.AsSpan(12), address.sin6_addr_3);
        return new IPAddress(bytes, address.sin6_scope_id);
    }

    private static void DeleteCidrRoute(string cidr)
    {
        var slash = cidr.IndexOf('/');
        var network = slash >= 0 ? cidr[..slash] : cidr;
        if (!IPAddress.TryParse(network, out var ip))
        {
            return;
        }

        // Match prefix length to avoid over-deleting a same-network route at a different prefix.
        byte? prefix = slash >= 0 && byte.TryParse(cidr[(slash + 1)..], out var p) ? p : null;
        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            DeleteManagedV6Routes(ip, prefix ?? 128);
        }
        else if (ip.AddressFamily == AddressFamily.InterNetwork)
        {
            DeleteManagedRoutes(ip, ifIndex: null, prefixLength: prefix);
        }
    }

    /// <summary>
    /// Names the tunnel adapter's own addresses, whose routes are left to Windows.
    /// </summary>
    public void LeaveToSystem(IReadOnlyCollection<IPAddress> addresses)
    {
        _own = [.. addresses];
    }

    /// <summary>
    /// Whether the address is one of the tunnel adapter's own.
    /// </summary>
    internal static bool Own(IPAddress address, IReadOnlyCollection<IPAddress> own)
    {
        var plain = address.IsIPv4MappedToIPv6 ? address.MapToIPv4() : address;
        return own.Contains(plain);
    }

    /// <summary>
    /// Whether a route that was already there is one a client put, not one Windows keeps to an address of its own.
    /// </summary>
    internal static bool Managed(uint protocol)
    {
        return protocol == MibIpProtoNetMgmt;
    }

    internal static bool MatchesTunnelPrefix(
        uint adapter,
        byte prefix,
        uint actualAdapter,
        byte actualPrefix)
    {
        return adapter == actualAdapter && prefix == actualPrefix;
    }

    internal (bool Available, Action? Release) AcquireProbeRoute(IPAddress address, uint index)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || index == 0
            || ConvertInterfaceIndexToLuid(index, out var luid) != NoError)
        {
            return default;
        }

        var row = NewRow(address, 32, index, null);
        row.InterfaceLuid = luid;
        var owner = new HostRoute(row.DestinationPrefix.Prefix.sin_addr, 0, index, luid, row.Metric, Environment.TickCount64);
        var key = KeyOf(address, 32, index);
        var result = CreateIpForwardEntry2(ref row);
        return ProbeRouteResult(result, Exists, Release);

        bool Exists()
        {
            return GetIpForwardEntry2(ref row) == NoError
                && row.InterfaceLuid == luid && row.InterfaceIndex == index
                && row.DestinationPrefix.PrefixLength == 32
                && row.DestinationPrefix.Prefix.sin_addr == owner.Address && row.NextHop.sin_addr == 0;
        }

        void Release()
        {
            lock (_addedLock)
            {
                if (_added.ContainsKey(key))
                {
                    return;
                }

                var status = DeleteOwnedHostRoute(owner);
                if (status is not (NoError or ErrorNotFound))
                {
                    logger.LogWarning("Could not remove the probe route to {Address} on adapter {Index}, error {Status}", address, index, status);
                }
            }
        }
    }

    internal static (bool Available, Action? Release) ProbeRouteResult(
        uint status,
        Func<bool> exists,
        Action release)
    {
        return status switch
        {
            NoError => (true, release),
            ErrorObjectAlreadyExists when exists() => (true, null),
            _ => default,
        };
    }

    private bool ConfirmTunnelRoute(
        IPAddress ip,
        byte prefix,
        uint adapter,
        MIB_IPFORWARD_ROW2 row,
        uint result)
    {
        if (result == NoError)
        {
            Remember(ip, prefix, adapter, row);
            return true;
        }

        var requested = row.Metric;
        if (result != ErrorObjectAlreadyExists || GetIpForwardEntry2(ref row) != NoError
            || !MatchesTunnelPrefix(adapter, prefix, row.InterfaceIndex, row.DestinationPrefix.PrefixLength))
        {
            return false;
        }

        if (Managed(row.Protocol))
        {
            var promote = PromoteHostMetric(ip.AddressFamily, prefix, row.Metric, requested);
            if (promote)
            {
                row.Metric = NameMetric;
                if (SetIpForwardEntry2(ref row) != NoError)
                {
                    return false;
                }
            }

            Remember(ip, prefix, adapter, row);
        }

        return true;
    }

    private void RemoveTunnelPrefix(IPAddress ip, byte prefix, uint adapter)
    {
        if (TryDeleteRemembered(ip, prefix, adapter))
        {
            return;
        }

        var row = ip.AddressFamily == AddressFamily.InterNetworkV6
            ? NewRowV6(ip, prefix, adapter, null)
            : NewRow(ip, prefix, adapter, null);
        if (GetIpForwardEntry2(ref row) == NoError && Managed(row.Protocol)
            && MatchesTunnelPrefix(adapter, prefix, row.InterfaceIndex, row.DestinationPrefix.PrefixLength))
        {
            DeleteIpForwardEntry2(ref row);
        }
    }

    /// <summary>
    /// Adds an on-link host route for an IP through the tunnel interface.
    /// </summary>
    public bool AddTunnelRoute(
        IPAddress ip,
        uint tunnelInterfaceIndex)
    {
        return AddHostRoute(ip, tunnelInterfaceIndex, NameMetric);
    }

    internal const uint NameMetric = 1;
    internal const uint RangeMetric = 2;

    internal static bool PromoteHostMetric(
        AddressFamily family,
        byte prefix,
        uint existing,
        uint requested)
    {
        var host = family == AddressFamily.InterNetworkV6 ? 128 : 32;
        return prefix == host && existing == RangeMetric && requested == NameMetric;
    }

    internal bool AddRangeRoute(
        IPAddress ip,
        uint tunnelInterfaceIndex)
    {
        return AddHostRoute(ip, tunnelInterfaceIndex, RangeMetric);
    }

    private bool AddHostRoute(
        IPAddress ip,
        uint tunnelInterfaceIndex,
        uint metric)
    {
        if (Own(ip, _own))
        {
            return true;
        }

        var prefix = ip.AddressFamily == AddressFamily.InterNetworkV6 ? (byte)128 : (byte)32;
        var row = ip.AddressFamily == AddressFamily.InterNetworkV6
            ? NewRowV6(ip, 128, tunnelInterfaceIndex, nextHop: null) // on-link (no gateway)
            : NewRow(ip, 32, tunnelInterfaceIndex, nextHop: null);
        row.Metric = metric;
        var result = CreateIpForwardEntry2(ref row);
        var ok = ConfirmTunnelRoute(ip, prefix, tunnelInterfaceIndex, row, result);

        RouteLog.Write("tunnel +host", $"{ip}/{prefix}", $"if{tunnelInterfaceIndex}", ok);
        return ok;
    }

    /// <summary>
    /// Adds an on-link prefix route for a CIDR through the tunnel interface.
    /// </summary>
    public bool AddTunnelCidr(string cidr, uint tunnelInterfaceIndex)
    {
        var slash = cidr.IndexOf('/');
        var network = slash >= 0 ? cidr[..slash] : cidr;
        if (!IPAddress.TryParse(network, out var ip))
        {
            return false;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var prefixV6 = slash >= 0 && byte.TryParse(cidr[(slash + 1)..], out var pv6) ? pv6 : (byte)128;
            var rowV6 = NewRowV6(ip, prefixV6, tunnelInterfaceIndex, nextHop: null);
            var resultV6 = CreateIpForwardEntry2(ref rowV6);
            var okV6 = ConfirmTunnelRoute(ip, prefixV6, tunnelInterfaceIndex, rowV6, resultV6);

            RouteLog.Write("tunnel +cidr", $"{ip}/{prefixV6}", $"if{tunnelInterfaceIndex}", okV6);
            return okV6;
        }

        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return false;
        }

        var prefix = slash >= 0 && byte.TryParse(cidr[(slash + 1)..], out var p) ? p : (byte)32;
        var row = NewRow(ip, prefix, tunnelInterfaceIndex, nextHop: null);
        var result = CreateIpForwardEntry2(ref row);
        var ok = ConfirmTunnelRoute(ip, prefix, tunnelInterfaceIndex, row, result);

        RouteLog.Write("tunnel +cidr", $"{ip}/{prefix}", $"if{tunnelInterfaceIndex}", ok);
        return ok;
    }

    /// <summary>
    /// Adds a default route through an adapter at a metric nothing on this machine takes. Sharing looks for a way
    /// out only on the connection the access point was raised over, so without one it drops what its clients send
    /// anywhere but the addresses routed into that connection.
    /// </summary>
    public bool AddCarriedDefault(uint interfaceIndex, IPAddress nextHop, uint metric)
    {
        var row = NewRow(IPAddress.Any, 0, interfaceIndex, nextHop);
        row.Metric = metric;
        var result = CreateIpForwardEntry2(ref row);
        var ok = result is NoError or ErrorObjectAlreadyExists;
        if (ok)
        {
            Remember(IPAddress.Any, 0, interfaceIndex, row);
        }

        RouteLog.Write("carried +default", $"0.0.0.0/0 metric {metric}", $"if{interfaceIndex}", ok);
        return ok;
    }

    /// <summary>
    /// Removes the default route that carried the clients of the access point.
    /// </summary>
    public void RemoveCarriedDefault(uint interfaceIndex)
    {
        if (!TryDeleteRemembered(IPAddress.Any, 0, interfaceIndex))
        {
            DeleteManagedRoutes(IPAddress.Any, interfaceIndex, 0);
        }

        RouteLog.Write("carried -default", "0.0.0.0/0", $"if{interfaceIndex}", ok: true);
    }

    /// <summary>
    /// Removes a host route for an IP from the tunnel interface (v4 /32 or v6 /128).
    /// </summary>
    public void RemoveTunnelRoute(IPAddress ip, uint tunnelInterfaceIndex)
    {
        if (Own(ip, _own))
        {
            return;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            RemoveTunnelPrefix(ip, 128, tunnelInterfaceIndex);

            RouteLog.Write("tunnel -host", $"{ip}/128", $"if{tunnelInterfaceIndex}", ok: true);
            return;
        }

        RemoveTunnelPrefix(ip, 32, tunnelInterfaceIndex);

        RouteLog.Write("tunnel -host", $"{ip}/32", $"if{tunnelInterfaceIndex}", ok: true);
    }

    /// <summary>
    /// Removes host routes for many IPs.
    /// </summary>
    public void RemoveTunnelRoutes(IReadOnlyCollection<IPAddress> ips, uint tunnelInterfaceIndex)
    {
        if (ips.Count == 0)
        {
            return;
        }

        RouteLog.Write("tunnel -hosts", $"{ips.Count} route(s)", $"if{tunnelInterfaceIndex}", ok: true);

        // Fast-path each remembered route; routes we did not install this session fall through to a targeted lookup.
        foreach (var ip in ips)
        {
            if (Own(ip, _own))
            {
                continue;
            }

            if (ip.AddressFamily == AddressFamily.InterNetworkV6)
            {
                RemoveTunnelPrefix(ip, 128, tunnelInterfaceIndex);
            }
            else if (ip.AddressFamily == AddressFamily.InterNetwork)
            {
                RemoveTunnelPrefix(ip, 32, tunnelInterfaceIndex);
            }
        }
    }

    /// <summary>
    /// Removes the on-link prefix route for a CIDR from the tunnel interface (only our managed route with the
    /// exact destination + prefix on this interface is deleted).
    /// </summary>
    public void RemoveTunnelCidr(string cidr, uint tunnelInterfaceIndex)
    {
        var slash = cidr.IndexOf('/');
        var network = slash >= 0 ? cidr[..slash] : cidr;
        if (!IPAddress.TryParse(network, out var ip))
        {
            return;
        }

        if (ip.AddressFamily == AddressFamily.InterNetworkV6)
        {
            var prefixV6 = slash >= 0 && byte.TryParse(cidr[(slash + 1)..], out var pv6) ? pv6 : (byte)128;
            RemoveTunnelPrefix(ip, prefixV6, tunnelInterfaceIndex);

            RouteLog.Write("tunnel -cidr", $"{ip}/{prefixV6}", $"if{tunnelInterfaceIndex}", ok: true);
            return;
        }

        if (ip.AddressFamily != AddressFamily.InterNetwork)
        {
            return;
        }

        var prefix = slash >= 0 && byte.TryParse(cidr[(slash + 1)..], out var p) ? p : (byte)32;
        RemoveTunnelPrefix(ip, prefix, tunnelInterfaceIndex);

        RouteLog.Write("tunnel -cidr", $"{ip}/{prefix}", $"if{tunnelInterfaceIndex}", ok: true);
    }

    /// <summary>
    /// Whether the adapter carries on what it receives for another one. Windows turns this on per adapter
    /// and the managed reading answers the machine-wide switch instead, which is off here.
    /// </summary>
    public bool Forwards(uint interfaceIndex)
    {
        var row = new MIB_IPINTERFACE_ROW
        {
            Family = AfInet,
            InterfaceIndex = interfaceIndex,
        };
        return GetIpInterfaceEntry(ref row) == NoError && row.ForwardingEnabled != 0;
    }

    /// <summary>
    /// Returns the IPv4 interface index of a tunnel, by the name of its configuration.
    /// </summary>
    public uint? FindTunnelIndex(string tunnelName)
    {
        return FindInterfaceIndex(TunnelDevice.NameOf(tunnelName));
    }

    public uint? FindTunnelIndex(string tunnelName, AddressFamily family) =>
        FindInterfaceIndex(TunnelDevice.NameOf(tunnelName), family);

    /// <summary>
    /// Returns whether the tunnel adapter has addresses and none of them is still in duplicate address detection.
    /// </summary>
    public bool TunnelAddressesSettled(string tunnelName)
    {
        var adapterName = TunnelDevice.NameOf(tunnelName);
        foreach (var nic in NetworkAdapters.All())
        {
            if (nic.Name != adapterName)
            {
                continue;
            }

            var addresses = UnicastAddresses(nic);
            foreach (var address in addresses)
            {
                if (address.DuplicateAddressDetectionState == DuplicateAddressDetectionState.Tentative)
                {
                    return false;
                }
            }

            return addresses.Count > 0;
        }

        return false;
    }

    /// <summary>
    /// Returns the IPv4 interface index of a network adapter by name.
    /// </summary>
    public uint? FindInterfaceIndex(string adapterName) => FindInterfaceIndex(adapterName, AddressFamily.InterNetwork);

    public uint? FindInterfaceIndex(string adapterName, AddressFamily family)
    {
        foreach (var nic in NetworkAdapters.All())
        {
            if (nic.Name != adapterName)
            {
                continue;
            }

            return FamilyIndex(family, Ipv4Index(nic), Ipv6Index(nic));
        }

        return null;
    }

    internal static uint? FamilyIndex(AddressFamily family, int? ipv4, int? ipv6)
    {
        var index = family switch
        {
            AddressFamily.InterNetwork => ipv4,
            AddressFamily.InterNetworkV6 => ipv6,
            _ => null,
        };
        return index is > 0 ? (uint)index.Value : null;
    }

    private static MIB_IPFORWARD_ROW2 NewRow(IPAddress destination, byte prefixLength, uint interfaceIndex, IPAddress? nextHop)
    {
        var row = new MIB_IPFORWARD_ROW2();
        InitializeIpForwardEntry(ref row);
        row.InterfaceIndex = interfaceIndex;
        row.DestinationPrefix.Prefix.si_family = AfInet;
        row.DestinationPrefix.Prefix.sin_addr = ToRouteAddress(destination);
        row.DestinationPrefix.PrefixLength = prefixLength;
        row.NextHop.si_family = AfInet;
        row.NextHop.sin_addr = nextHop is null ? 0 : ToRouteAddress(nextHop);
        row.Protocol = MibIpProtoNetMgmt;
        row.Metric = 1;
        return row;
    }

    private static uint ToRouteAddress(IPAddress ip)
    {
        return BitConverter.ToUInt32(ip.GetAddressBytes(), 0);
    }

    private static MIB_IPFORWARD_ROW2 NewRowV6(IPAddress destination, byte prefixLength, uint interfaceIndex, SOCKADDR_INET? nextHop)
    {
        var row = new MIB_IPFORWARD_ROW2();
        InitializeIpForwardEntry(ref row);
        row.InterfaceIndex = interfaceIndex;
        row.DestinationPrefix.Prefix.si_family = AfInet6;
        WriteV6(ref row.DestinationPrefix.Prefix, destination);
        row.DestinationPrefix.PrefixLength = prefixLength;
        if (nextHop is { } hop)
        {
            row.NextHop = hop;
        }
        else
        {
            row.NextHop.si_family = AfInet6; // :: (on-link)
        }

        row.Protocol = MibIpProtoNetMgmt;
        row.Metric = 1;
        return row;
    }

    private static void WriteV6(ref SOCKADDR_INET sa, IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        sa.sin6_addr_0 = BitConverter.ToUInt32(b, 0);
        sa.sin6_addr_1 = BitConverter.ToUInt32(b, 4);
        sa.sin6_addr_2 = BitConverter.ToUInt32(b, 8);
        sa.sin6_addr_3 = BitConverter.ToUInt32(b, 12);
    }

    private static bool V6Equals(SOCKADDR_INET sa, IPAddress ip)
    {
        var b = ip.GetAddressBytes();
        return sa.sin6_addr_0 == BitConverter.ToUInt32(b, 0)
            && sa.sin6_addr_1 == BitConverter.ToUInt32(b, 4)
            && sa.sin6_addr_2 == BitConverter.ToUInt32(b, 8)
            && sa.sin6_addr_3 == BitConverter.ToUInt32(b, 12);
    }

    private static (uint InterfaceIndex, SOCKADDR_INET NextHop)? FindBestV6Route(IPAddress destination)
    {
        var dest = new SOCKADDR_INET { si_family = AfInet6 };
        WriteV6(ref dest, destination);
        var best = new MIB_IPFORWARD_ROW2();
        var bestSource = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref dest, 0, ref best, ref bestSource) != NoError)
        {
            return null;
        }

        return (best.InterfaceIndex, best.NextHop);
    }

    private static void DeleteManagedV6Routes(IPAddress destination, byte prefixLength)
    {
        var dest = new SOCKADDR_INET { si_family = AfInet6 };
        WriteV6(ref dest, destination);
        var best = new MIB_IPFORWARD_ROW2();
        var bestSource = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref dest, 0, ref best, ref bestSource) != NoError)
        {
            return;
        }

        if (best.DestinationPrefix.Prefix.si_family != AfInet6
            || best.Protocol != MibIpProtoNetMgmt
            || best.DestinationPrefix.PrefixLength != prefixLength
            || !V6Equals(best.DestinationPrefix.Prefix, destination))
        {
            return;
        }

        DeleteIpForwardEntry2(ref best);
    }

    // Deletes our managed route to a destination via one GetBestRoute2 lookup, avoiding the GetIpForwardTable2 table
    // read that stalls in session 0. The Protocol==NetMgmt and destination match keep it off non-managed routes.
    private static void DeleteManagedRoutes(IPAddress destination, uint? ifIndex, byte? prefixLength = null)
    {
        var target = ToRouteAddress(destination);
        var dest = new SOCKADDR_INET { si_family = AfInet, sin_addr = target };
        var best = new MIB_IPFORWARD_ROW2();
        var bestSource = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, 0, IntPtr.Zero, ref dest, 0, ref best, ref bestSource) != NoError)
        {
            return;
        }

        if (best.DestinationPrefix.Prefix.si_family != AfInet
            || best.DestinationPrefix.Prefix.sin_addr != target
            || best.Protocol != MibIpProtoNetMgmt)
        {
            return;
        }

        if (ifIndex is not null && best.InterfaceIndex != ifIndex.Value)
        {
            return;
        }

        if (prefixLength is not null && best.DestinationPrefix.PrefixLength != prefixLength.Value)
        {
            return;
        }

        DeleteIpForwardEntry2(ref best);
    }

    private static int? Ipv4Index(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().GetIPv4Properties()?.Index;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    private static int? Ipv6Index(NetworkInterface nic)
    {
        try
        {
            return nic.GetIPProperties().GetIPv6Properties()?.Index;
        }
        catch (NetworkInformationException)
        {
            return null;
        }
    }

    // Adapter unicast addresses, empty when the adapter can't be queried.
    private static IReadOnlyList<UnicastIPAddressInformation> UnicastAddresses(NetworkInterface nic)
    {
        try
        {
            return [.. nic.GetIPProperties().UnicastAddresses];
        }
        catch (NetworkInformationException)
        {
            return [];
        }
    }

    // Physical next hop for a destination read straight from the OS routing table in one native lookup, skipping
    // the GetAllNetworkInterfaces + per-adapter GetIPProperties enumeration that stalls on adapter-heavy hosts.
    private static (IPAddress? Gateway, uint InterfaceIndex) FindPhysicalGateway(IPAddress endpoint, uint interfaceIndex = 0)
    {
        var dest = ToSockaddr(endpoint);
        var best = new MIB_IPFORWARD_ROW2();
        var bestSource = new SOCKADDR_INET();
        if (GetBestRoute2(IntPtr.Zero, interfaceIndex, IntPtr.Zero, ref dest, 0, ref best, ref bestSource) != NoError)
        {
            return (null, 0);
        }

        if (best.NextHop.si_family != dest.si_family)
        {
            return (null, best.InterfaceIndex);
        }

        var hop = ToAddress(best.NextHop);
        if (hop.IsIPv6LinkLocal && hop.ScopeId == 0)
        {
            hop.ScopeId = best.InterfaceIndex;
        }

        return (hop.Equals(IPAddress.Any) || hop.Equals(IPAddress.IPv6Any) ? null : hop, best.InterfaceIndex);
    }

    private static void UpdateState(string name, string endpoint, bool add)
    {
        RouteStateFile.Update(TunnelPaths.RouteStateFile(name), endpoint, add);
    }

    // How long a tunnel waits for another one to finish with the routes they share.
    private static readonly TimeSpan RoutesTurnBudget = TimeSpan.FromSeconds(15);

    // Takes the turn at the routes the tunnels of the machine share.
    private static TunnelTurn TakeRoutesTurn()
    {
        var path = TunnelPaths.RoutesTurnFile();
        var turn = TunnelTurn.TakeAsync(path, RoutesTurnBudget).GetAwaiter().GetResult();
        if (!turn.Held)
        {
            RouteLog.Write("routes-turn", path, "not waited for", ok: false, "another tunnel has held the shared routes too long");
        }

        return turn;
    }

    private const int StateWriteBudgetMs = 2000;

    // Persists added exclusions to the state file off the connect thread, blocking it only a short bound.
    private static void PersistStateAdds(string path, IReadOnlyCollection<string> entries)
    {
        RouteStateFile.Add(path, entries, StateWriteBudgetMs, late => RouteLog.Write("state-add", path, "deferred persist", ok: false, late.Message));
    }

    // Removes a state file.
    private static void TryDelete(string path)
    {
        if (!RouteStateFile.Delete(path))
        {
            RouteLog.Write("state-del", path, "held by another process", ok: false, "left to the next cleanup");
        }
    }

    // v6 address as four uints (4-aligned) to match the native struct layout; ulong fields would misalign the row.
    [StructLayout(LayoutKind.Explicit, Size = 28)]
    private struct SOCKADDR_INET
    {
        [FieldOffset(0)] public ushort si_family;
        [FieldOffset(2)] public ushort sin_port;
        [FieldOffset(4)] public uint sin_addr;        // sockaddr_in.sin_addr (IPv4)
        [FieldOffset(8)] public uint sin6_addr_0;     // sockaddr_in6.sin6_addr bytes 0..3
        [FieldOffset(12)] public uint sin6_addr_1;    // bytes 4..7
        [FieldOffset(16)] public uint sin6_addr_2;    // bytes 8..11
        [FieldOffset(20)] public uint sin6_addr_3;    // bytes 12..15
        [FieldOffset(24)] public uint sin6_scope_id;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct IP_ADDRESS_PREFIX
    {
        public SOCKADDR_INET Prefix;
        public byte PrefixLength;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MIB_IPFORWARD_ROW2
    {
        public ulong InterfaceLuid;
        public uint InterfaceIndex;
        public IP_ADDRESS_PREFIX DestinationPrefix;
        public SOCKADDR_INET NextHop;
        public byte SitePrefixLength;
        public uint ValidLifetime;
        public uint PreferredLifetime;
        public uint Metric;
        public uint Protocol;
        public byte Loopback;
        public byte AutoconfigureAddress;
        public byte Publish;
        public byte Immortal;
        public uint Age;
        public uint Origin;
    }

    // Only the fields this reads are named, at the offsets the row has always carried them; the room to spare
    // takes a longer row from a newer Windows without touching what is around it.
    [StructLayout(LayoutKind.Explicit, Size = 256)]
    private struct MIB_IPINTERFACE_ROW
    {
        [FieldOffset(0)] public ushort Family;
        [FieldOffset(8)] public ulong InterfaceLuid;
        [FieldOffset(16)] public uint InterfaceIndex;
        [FieldOffset(41)] public byte ForwardingEnabled;
        [FieldOffset(148)] public uint Metric;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIpInterfaceEntry(ref MIB_IPINTERFACE_ROW row);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetBestRoute2(IntPtr interfaceLuid, uint interfaceIndex, IntPtr sourceAddress, ref SOCKADDR_INET destinationAddress, uint addressSortOptions, ref MIB_IPFORWARD_ROW2 bestRoute, ref SOCKADDR_INET bestSourceAddress);

    [LibraryImport("iphlpapi.dll")]
    private static partial void InitializeIpForwardEntry(ref MIB_IPFORWARD_ROW2 row);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint CreateIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint SetIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint DeleteIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);

    [LibraryImport("iphlpapi.dll")]
    private static partial uint GetIpForwardEntry2(ref MIB_IPFORWARD_ROW2 row);
}
