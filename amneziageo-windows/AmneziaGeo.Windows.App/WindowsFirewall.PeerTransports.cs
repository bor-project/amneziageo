using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class WindowsFirewall
{
    private readonly Dictionary<(IPAddress Address, int Port, PeerEngine Engine), List<ulong>> _peerTransports = [];

    /// <summary>
    /// Согласует исходящие соединения соседних туннелей.
    /// </summary>
    internal void PermitPeerTransports(IReadOnlyCollection<PeerTransport> endpoints)
    {
        UpdatePeerTransports(endpoints, handoff: false);
    }

    internal void PermitHandoffTransports(IReadOnlyCollection<PeerTransport> endpoints)
    {
        var xray = endpoints.Where(peer => peer.Engine == PeerEngine.Xray).ToArray();
        UpdatePeerTransports(xray, handoff: true);
    }

    private void UpdatePeerTransports(IReadOnlyCollection<PeerTransport> endpoints, bool handoff)
    {
        ArgumentNullException.ThrowIfNull(endpoints);
        lock (_gate)
        {
            if (_engine == IntPtr.Zero || (_tunnelLuid == 0) != handoff)
            {
                return;
            }

            var requested = new HashSet<(IPAddress Address, int Port, PeerEngine Engine)>();
            foreach (var (engine, endpoint) in endpoints)
            {
                var address = endpoint.Address;
                if (address.IsIPv4MappedToIPv6)
                {
                    address = address.MapToIPv4();
                }

                if (endpoint.Port == 0 || IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any)
                    || address.Equals(IPAddress.IPv6Any) || address.Equals(IPAddress.Broadcast)
                    || address.IsIPv6Multicast || address.IsIPv6LinkLocal)
                {
                    continue;
                }

                var target = (address, endpoint.Port, engine);
                requested.Add(target);
            }

            var removed = _peerTransports.Keys.Except(requested).ToArray();
            if (removed.Length > 0)
            {
                ChangeFilters(() =>
                {
                    foreach (var endpoint in removed)
                    {
                        foreach (var id in _peerTransports[endpoint])
                        {
                            if (!DeleteByIdLocked(id))
                            {
                                throw new InvalidOperationException("Failed to remove a peer transport filter.");
                            }
                        }
                    }
                });

                foreach (var endpoint in removed)
                {
                    _peerTransports.Remove(endpoint);
                }
            }

            var added = requested.Except(_peerTransports.Keys).ToArray();
            if (added.Length > 0)
            {
                var pending = new Dictionary<(IPAddress Address, int Port, PeerEngine Engine), List<ulong>>();
                ChangeFilters(() =>
                {
                    foreach (var endpoint in added)
                    {
                        var ids = AddPeerTransport(endpoint.Address, endpoint.Port, endpoint.Engine);
                        pending.Add(endpoint, ids);
                    }
                });

                foreach (var entry in pending)
                {
                    _peerTransports.Add(entry.Key, entry.Value);
                }
            }

            if (removed.Length > 0 || added.Length > 0)
            {
                logger.LogInformation("Peer transport endpoints added {Added}, removed {Removed}", added.Length, removed.Length);
            }
        }
    }

    private void ChangeFilters(Action change)
    {
        var result = FwpmTransactionBegin0(_engine, 0);
        if (result != 0)
        {
            throw new InvalidOperationException($"Filter transaction failed to start: 0x{result:X8}");
        }

        var committed = false;
        try
        {
            change();
            result = FwpmTransactionCommit0(_engine);
            committed = result == 0;
            if (!committed)
            {
                throw new InvalidOperationException($"Filter transaction failed to commit: 0x{result:X8}");
            }
        }
        finally
        {
            if (!committed)
            {
                FwpmTransactionAbort0(_engine);
            }
        }
    }

    private List<ulong> AddPeerTransport(
        IPAddress address,
        int port,
        PeerEngine engine)
    {
        var six = address.AddressFamily == AddressFamily.InterNetworkV6;
        var layer = six ? LayerAleAuthConnectV6 : LayerAleAuthConnectV4;
        var transport = !six && _outboundV4 == LayerOutboundTransportV4;
        var prefix = six ? 128 : 32;
        var network = new IPNetwork(address, prefix);
        var path = engine == PeerEngine.Xray
            ? XrayProcess.Executable
            : Environment.ProcessPath ?? throw new InvalidOperationException("Missing tunnel executable path");
        var target = new ApplicationFilterTarget(path, Directory: false);
        var allocations = new List<IntPtr>();
        var ids = new List<ulong>();
        try
        {
            var remote = NetworkCondition(network, allocations);
            var app = ApplicationCondition(target, allocations);
            var number = (ushort)port;
            var destination = Condition(CondIpRemotePort, MatchEqual, FwpUint16, number);
            var protocols = engine == PeerEngine.Xray ? new[] { ProtocolTcp, ProtocolUdp } : [ProtocolUdp];
            foreach (var protocol in protocols)
            {
                var kind = Condition(CondIpProtocol, MatchEqual, FwpUint8, protocol);
                var scoped = new[] { app, remote, destination, kind };
                Install(layer, WeightLan, ActionPermit, scoped);
                if (transport)
                {
                    var socket = new[] { remote, destination, kind };
                    Install(layer, WeightBlock, ActionBlock, socket);
                    Install(_outboundV4, WeightLan, ActionPermit, socket);
                }
            }

            return ids;
        }
        finally
        {
            foreach (var pointer in allocations)
            {
                Marshal.FreeHGlobal(pointer);
            }
        }

        void Install(
            Guid filterLayer,
            byte weight,
            uint action,
            FWPM_FILTER_CONDITION0[] conditions)
        {
            var result = AddRaw(_engine, filterLayer, weight, action, 0, conditions, "Peer VPN transport", out var id);
            if (result != 0)
            {
                throw new InvalidOperationException($"Peer transport filter failed: 0x{result:X8}");
            }

            ids.Add(id);
        }
    }
}
