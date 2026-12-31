using System.Diagnostics;
using System.Net;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class ConfigRunner
{
    private CancellationTokenSource? _lossRun;
    private LinkedVpnNode? _dialNode;
    private RuntimeSnapshotPipe.VpnPeer? _linkedPeer;
    private VpnPriorityEntry? _activeVpnNode;
    private string? _failedNode;
    private WindowsFirewall? _handoff;
    private readonly Dictionary<string, IReadOnlyList<IPAddress>> _nodeAddresses = new(StringComparer.OrdinalIgnoreCase);

    private void EndHandoff()
    {
        _handoff?.Dispose();
        _handoff = null;
        _nodeAddresses.Clear();
    }

    private async Task<LinkedVpnNode[]> VpnNodesAsync(string name, CancellationToken ct)
    {
        var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) ?? string.Empty;
        return await LinkedVpn.DialNodesAsync(store, name, text, ct).ConfigureAwait(false);
    }

    private async Task<bool> HasAlternativeAsync(string name, CancellationToken ct)
    {
        var current = _linkedPeer?.Id ?? LinkedVpn.Original;
        var nodes = await VpnNodesAsync(name, ct).ConfigureAwait(false);
        return nodes.Any(node => node.Id != current);
    }

    private async Task<WindowsFirewall?> HoldNodeSwitchAsync(string name, CancellationToken ct)
    {
        await ResolveNodesBeforeHandoffAsync(name, ct).ConfigureAwait(false);
        if (roster is not Fleet.FleetControl)
        {
            return WindowsFirewall.HoldAcrossDial(guardLogger);
        }

        var duties = _duties;
        if (!duties.CarriesDefault)
        {
            return await HoldProxySwitchAsync(name, ct).ConfigureAwait(false);
        }

        var peers = roster.Standing(name).Where(peer => peer != name);
        var transports = await PeerTransports.ReadAsync(peers, ReadAsync, ct).ConfigureAwait(false);
        var guard = await HoldProxySwitchAsync(name, ct).ConfigureAwait(false)
            ?? await HoldOutboundAsync(name, ct).ConfigureAwait(false);
        try
        {
            guard?.PermitHandoffTransports(transports);
            return guard;
        }
        catch (InvalidOperationException ex)
        {
            guard?.Dispose();
            logger.LogWarning(ex, "{Config}: could not preserve the other VPN transports during a node switch", name);
            return null;
        }

        Task<PeerTransports?> ReadAsync(string peer, CancellationToken token) =>
            RuntimeSnapshotPipe.ReadPeerTransportsAsync(peer, logger, token);
    }

    private async Task ResolveNodesBeforeHandoffAsync(
        string name,
        CancellationToken ct)
    {
        _nodeAddresses.Clear();
        var nodes = await VpnNodesAsync(name, ct).ConfigureAwait(false);
        var hosts = nodes.Select(node => node.Host).Distinct(StringComparer.OrdinalIgnoreCase);
        var lookups = hosts.Select(ResolveAsync);
        var resolved = await Task.WhenAll(lookups).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        foreach (var (host, addresses) in resolved)
        {
            if (addresses.Count > 0)
            {
                _nodeAddresses.Add(host, addresses);
            }
        }

        async Task<(string Host, IReadOnlyList<IPAddress> Addresses)> ResolveAsync(string host)
        {
            var addresses = await TunnelEndpoint.ResolveAsync(host, ct).ConfigureAwait(false);
            if (addresses.Count == 0)
            {
                var physical = await AdapterDns.ResolveAsync(host, dns, logger, ct).ConfigureAwait(false);
                return (host, physical);
            }

            return (host, addresses);
        }
    }

    private async Task<ConnectOutcome> TryVpnNodesAsync(
        string name,
        LinkedVpnNode[] nodes,
        IStateStore cacheStore,
        long generation,
        VpnNodeSelection? selection,
        CancellationToken ct)
    {
        var choices = VpnNodeSelections.For(cacheStore);
        void FallBack()
        {
            choices.ClearManual(name, selection);
            control.SignalStatus();
        }

        var attempt = await LinkedVpnDial.RunAsync(nodes, async (node, token) =>
        {
            if (serviceManager.QueryState(name) is not ("STOPPED" or "ABSENT"))
            {
                Halt(name);
                if (serviceManager.QueryState(name) is not ("STOPPED" or "ABSENT"))
                {
                    return DialOutcome.Failed(ConnectFailureReason.ServiceLaunchFailed, "The previous VPN service is still running.");
                }
            }

            token.ThrowIfCancellationRequested();

            _dialNode = node.Original ? null : node;
            try
            {
                var outcome = node.Original
                    ? await TryOriginalAsync(name, cacheStore, generation, token).ConfigureAwait(false)
                    : await TryLinkedAsync(name, node, cacheStore, generation, token).ConfigureAwait(false);
                if (outcome.Ok)
                {
                    _activeVpnNode = new VpnPriorityEntry(node.Id, node.Host, node.Port);
                    return DialOutcome.Raised;
                }

                logger.LogInformation("{Config}: VPN node {Host}:{Port} did not connect ({Reason})",
                    name, node.Host, node.Port, outcome.Reason);
                return DialOutcome.Failed(outcome.Reason, outcome.Detail);
            }
            catch (Exception ex) when (node.Original && ex is TransportProxyFault or InvalidDataException or JsonException)
            {
                logger.LogWarning(ex, "{Config}: the transport proxy was rejected", name);
                return DialOutcome.Failed(ConnectFailureReason.TransportRejected);
            }
            finally
            {
                _dialNode = null;
                if (!node.Original)
                {
                    await cacheStore.RemoveSettingAsync(TunnelPaths.VpnNodeKey(name), CancellationToken.None).ConfigureAwait(false);
                }
            }
        }, ct, _failedNode, selection, FallBack).ConfigureAwait(false);

        _nodeAddresses.Clear();
        return new ConnectOutcome(attempt.Up, attempt.Reason, attempt.Detail);
    }

    private async Task<ConnectOutcome> TryOriginalAsync(string name, IStateStore cacheStore, long generation, CancellationToken ct)
    {
        var proxies = await TransportProxyCatalog.For(cacheStore).FailoverAsync(name, ct).ConfigureAwait(false);
        if (proxies is not null)
        {
            return await TryProxyCandidatesAsync(name, proxies, ct).ConfigureAwait(false);
        }

        var target = await ServerAddressAsync(name, ct).ConfigureAwait(false);
        return await TryAddressesAsync(name, target, cacheStore, generation, ct).ConfigureAwait(false);
    }

    private async Task<ConnectOutcome> TryLinkedAsync(string name, LinkedVpnNode node, IStateStore cacheStore,
        long generation, CancellationToken ct)
    {
        var addresses = TunnelEndpoint.Ordered(await ResolveDialAsync(node.Host, ct).ConfigureAwait(false));
        if (addresses.Count == 0)
        {
            return new ConnectOutcome(false, ConnectFailureReason.UnderlayUnreachable, string.Empty);
        }

        var target = new NetworkTarget(node.Host, addresses, false);
        return await TryAddressesAsync(name, target, cacheStore, generation, ct).ConfigureAwait(false);
    }

    private async Task<bool> AcceptVpnPeerAsync(
        string name,
        ServiceStatusWatch service,
        Process process,
        uint pid,
        CancellationToken ct)
    {
        var requireGuard = _handoff is not null;
        var peer = await RuntimeSnapshotPipe.ReadVpnPeerAsync(name, pid, requireGuard, logger, ct).ConfigureAwait(false);
        var duties = _duties;
        if (peer is null || !Matches(peer, _dialNode) || requireGuard && !ProtectionReady(peer, duties.CarriesDefault) ||
            process.HasExited || service.Read()?.RunningPid != pid)
        {
            return false;
        }

        _linkedPeer = _dialNode is null ? null : peer;
        return true;
    }

    internal static bool ProtectionReady(RuntimeSnapshotPipe.VpnPeer peer, bool carriesDefault) =>
        peer.Guarded || !carriesDefault && peer.RoutesReady;

    internal static bool Matches(RuntimeSnapshotPipe.VpnPeer peer, LinkedVpnNode? node) =>
        node is null ? peer.Id == string.Empty
            : peer.Id == node.Id && TunnelEndpoint.Parse(peer.Endpoint) is { } endpoint
                && endpoint.Port == node.Port && string.Equals(endpoint.Host, node.Host, StringComparison.OrdinalIgnoreCase)
                && !string.IsNullOrEmpty(peer.PublicKey) && peer.Addresses is { Count: > 0 } && peer.Dns is not null;

    internal static bool UseAdapterDns(
        string host,
        TunnelDutyRoster duties,
        bool localHandoff)
    {
        return (localHandoff || duties.HoldingTraffic) && !IPAddress.TryParse(host, out _);
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveDialAsync(string host, CancellationToken ct)
    {
        if (_handoff is not null && _nodeAddresses.TryGetValue(host, out var prepared))
        {
            return prepared;
        }

        var localHandoff = _handoff is not null || _serviceHold is not null;
        if (!UseAdapterDns(host, roster, localHandoff))
        {
            return await TunnelEndpoint.ResolveAsync(host, ct).ConfigureAwait(false);
        }

        return await AdapterDns.ResolveAsync(host, dns, logger, ct).ConfigureAwait(false);
    }
}
