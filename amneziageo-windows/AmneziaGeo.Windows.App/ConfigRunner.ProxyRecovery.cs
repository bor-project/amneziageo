using System.Net;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class ConfigRunner
{
    private async Task<bool> HasReserveProxyAsync(string config, CancellationToken ct)
    {
        if (_proxyRecovery.Active is null || _linkedPeer is not null)
        {
            return false;
        }

        try
        {
            var catalog = TransportProxyCatalog.For(store);
            var candidates = await catalog.FailoverAsync(config, ct).ConfigureAwait(false);
            return _proxyRecovery.HasReserve(candidates);
        }
        catch (Exception ex) when (ex is TransportProxyFault or InvalidDataException or JsonException)
        {
            logger.LogWarning(ex, "{Config}: could not read the transport proxy order", config);
            return false;
        }
    }

    private async Task<WindowsFirewall?> HoldOutboundAsync(string name, CancellationToken ct)
    {
        var adapters = await StandbyAdaptersAsync(name, ct).ConfigureAwait(false);
        return WindowsFirewall.HoldAcrossDial(guardLogger, adapters);
    }

    private Task<IReadOnlyCollection<ulong>> StandbyAdaptersAsync(
        string name,
        CancellationToken ct)
    {
        if (roster is not FleetControl fleet)
        {
            return Task.FromResult<IReadOnlyCollection<ulong>>([]);
        }

        var changing = new[] { name };
        return FleetHandoff.ReadAdaptersAsync(fleet, changing, logger, ct);
    }

    private async Task<WindowsFirewall?> HoldProxySwitchAsync(string name, CancellationToken ct)
    {
        try
        {
            var pid = serviceManager.QueryPid(name);
            if (pid == 0)
            {
                return null;
            }

            var peer = await RuntimeSnapshotPipe.ReadVpnPeerAsync(name, pid, false, logger, ct).ConfigureAwait(false);
            if (peer is null)
            {
                return null;
            }

            if (!peer.Split)
            {
                return await HoldOutboundAsync(name, ct).ConfigureAwait(false);
            }

            var destinations = await RuntimeSnapshotPipe.ReadHandoffAsync(name, logger, ct).ConfigureAwait(false);
            if (destinations is null)
            {
                return null;
            }

            var addresses = new HashSet<IPAddress>();
            foreach (var destination in destinations)
            {
                var ip = IPAddress.Parse(destination);
                addresses.Add(ip);
            }

            await FleetHandoff.CollectKnownAsync(store, name, addresses, logger, ct).ConfigureAwait(false);
            var network = XrayTunConfiguration.AdapterNetwork;
            var adapters = await StandbyAdaptersAsync(name, ct).ConfigureAwait(false);
            return WindowsFirewall.HoldDestinations(guardLogger, addresses, network, XrayTunnelEngine.ProbePort, adapters);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Config}: could not hold traffic while switching transport proxies", name);
            return null;
        }
    }
}
