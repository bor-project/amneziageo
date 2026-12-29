using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Android.Engine;

public sealed partial class GeoVpnService
{
    private volatile AndroidXrayEngine? _xray;

    private async Task<DialOutcome> BringUpXrayAsync(
        GeoRoutingPlan plan,
        VpnRequest request,
        XrayClientProfile profile,
        CancellationToken ct)
    {
        if (!AndroidXrayEngine.Available)
        {
            return DialOutcome.Failed(ConnectFailureReason.EngineStartFailed, "Xray engine unavailable");
        }

        ct.ThrowIfCancellationRequested();
        var endpoints = new Dictionary<Uri, string>();
        foreach (var endpoint in profile.Servers)
        {
            ct.ThrowIfCancellationRequested();
            var addresses = ResolvePhysical(endpoint.IdnHost);
            var address = addresses.FirstOrDefault(value => value.AddressFamily == AddressFamily.InterNetwork)
                ?? addresses.FirstOrDefault();
            if (address is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.UnderlayUnreachable, "Xray server could not be resolved");
            }

            endpoints[endpoint] = address.ToString();
        }

        string[] localSubnets = request.LocalInTunnel ? [] : [.. LocalSubnets()];
        var config = AndroidXrayConfiguration.Build(request, profile, endpoints, plan, localSubnets);
        var current = AndroidNetworks.Read(this);
        var underlayAddress = request.XrayOptions?.BootstrapDns;
        if (string.IsNullOrEmpty(underlayAddress))
        {
            underlayAddress = current.UnderDns?.FirstOrDefault();
        }

        var underlayDns = string.Empty;
        if (IPAddress.TryParse(underlayAddress, out var underlayIp))
        {
            var resolver = new IPEndPoint(underlayIp, 53);
            underlayDns = resolver.ToString();
        }

        var assets = await AndroidXrayAssets.PrepareAsync(this, ct).ConfigureAwait(false);
        var addressesForTun = AndroidXrayConfiguration.Addresses(request.Ipv6);
        IReadOnlyList<string> routes = ["0.0.0.0/0"];
        IReadOnlyList<string> dns = [AndroidXrayConfiguration.DnsAddress];

        lock (_releaseGate)
        {
            ct.ThrowIfCancellationRequested();
            Release();
            var source = PreparedSource(request.SessionId);
            var error = default(string);
            using var tunnel = source is not null
                ? PreparedTunnel.Receive(source)
                : BuildTunnel(addressesForTun, request.Name, request.AppMode, request.AppList,
                    request.BypassApps, request.Mtu, request.Ipv6, routes, dns, [], out error);
            if (tunnel is null)
            {
                return DialOutcome.Failed(ConnectFailureReason.TunnelSetupFailed, error ?? "establish failed");
            }

            try
            {
                Keep(tunnel, "");
                _xray = AndroidXrayEngine.Start(config, assets, underlayDns, tunnel, ProtectUnderlaySocket, ResolveOwner);
                if (_xray is null)
                {
                    return DialOutcome.Failed(ConnectFailureReason.EngineStartFailed, "Xray configuration or TUN was rejected");
                }
            }
            finally
            {
                Close(tunnel);
            }
        }

        Report("Xray engine started on the Android tunnel");
        if (!await AndroidXrayEngine.ProbeAsync(ct).ConfigureAwait(false))
        {
            return DialOutcome.Failed(ConnectFailureReason.NoHandshake, "Xray probe did not receive a TLS response");
        }

        _underKey = current.UnderKey;
        if (!CompleteAcceptedSession(request.SessionId))
        {
            return DialOutcome.Failed(ConnectFailureReason.Unknown);
        }

        lock (_releaseGate)
        {
            ct.ThrowIfCancellationRequested();
            var outbound = new AndroidTunnelProxyOutbound(this, addressesForTun);
            StartProxy(outbound);

            var reports = new CancellationTokenSource();
            _reports = reports;
            _ = Task.Run(() => ReportShareAsync(null, reports.Token));
        }

        Report("Xray received a TLS response through the configured outbound");
        return DialOutcome.Raised;
    }
}
