using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Linux.App;

internal sealed partial class TunnelController
{
    private const string XrayLocalAddress = "198.19.0.1";
    private const string XrayProbeAddress = "198.19.0.4";
    private const string XrayProbeTarget = "1.0.0.1";
    private const int XrayProbePort = 443;
    private const string XrayDnsAddress = "198.19.0.2";
    private LinuxXrayProcess? _xray;

    public bool XrayReady => _xray is { Running: true };

    private async Task<TunnelFailure?> UpXrayAsync(
        XrayClientProfile profile,
        TunnelRouting routing,
        TunnelOptions options,
        CancellationToken ct)
    {
        if (!LinuxXrayProcess.Available)
        {
            return new TunnelFailure(ConnectFailureReason.EngineUnavailable, "Xray core is missing");
        }

        await DownAsync().ConfigureAwait(false);
        var hop = await PhysicalHopAsync(ct, allowOnLink: true).ConfigureAwait(false);
        if (hop.Dev is not { Length: > 0 } device)
        {
            return new TunnelFailure(ConnectFailureReason.UnderlayUnreachable, "No physical network for Xray");
        }

        var endpoints = new Dictionary<Uri, string>();
        foreach (var endpoint in profile.Servers)
        {
            var resolved = await Dns.GetHostAddressesAsync(endpoint.IdnHost, ct).ConfigureAwait(false);
            var address = resolved.FirstOrDefault(answer => answer.AddressFamily == AddressFamily.InterNetwork)
                ?? resolved.FirstOrDefault();
            if (address is null)
            {
                return new TunnelFailure(ConnectFailureReason.UnderlayUnreachable, "Xray server could not be resolved");
            }

            endpoints[endpoint] = address.ToString();
        }

        var defaults = XrayTunSettings.Resolve(options.Transport);
        IReadOnlyList<string> addresses = defaults.Ipv6
            ? [$"{XrayLocalAddress}/30", $"{XrayProbeAddress}/32", "fd6f:fc4b:d976::1/64"]
            : [$"{XrayLocalAddress}/30", $"{XrayProbeAddress}/32"];
        IReadOnlyList<string> routes = defaults.Ipv6
            ? ["0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1"] : ["0.0.0.0/1", "128.0.0.0/1"];
        var tunnel = new XrayTunInput(_iface, "AmneziaGeo Linux", defaults.Mtu, addresses, routes, device);
        var xray = options.Transport?.XrayTun ?? XrayTunOptions.Default;
        if (xray.Sniffing == XraySniffingMode.Default
            && routing.ProxyDomains.Count + routing.DirectDomains.Count + routing.BlockDomains.Count > 0)
        {
            xray = xray with { Sniffing = XraySniffingMode.On };
        }

        var vpnDns = VpnDns.Pick(options.Dns, options.Offer?.Dns(), []);
        var resolver = vpnDns.Servers.FirstOrDefault() ?? "1.1.1.1";
        var fakePool = xray.FakeDns == XrayFakeDnsMode.Client ? "198.18.0.0/16" : null;
        var dns = new XrayDnsInput(53, resolver, fakePool, TunAddress: XrayDnsAddress);
        var json = BuildXrayConfiguration(tunnel, profile, endpoints, xray, dns);
        var local = AroundLocal(routing);
        var proxy = new XrayRoutingBucket(local.ProxyRoutes, local.ProxyDomains, local.TunnelApps);
        var direct = new XrayRoutingBucket(local.DirectRoutes, local.DirectDomains, local.DirectApps);
        var block = new XrayRoutingBucket(local.BlockRoutes, local.BlockDomains);
        var filters = TrafficFilter.ReadBlocked(local.Rules);
        var split = local.Split && (local.HasRules || filters.Count > 0);
        var check = new XrayRouteProbe(XrayProbeAddress, XrayProbeTarget, XrayProbePort);
        var rules = new XrayRoutingInput(proxy, direct, block, !split, local.AllUdp, check)
        {
            BlockedTraffic = filters,
            DnsOptions = xray,
        };
        var config = XrayRoutingBuilder.Build(json, rules);
        var core = await LinuxXrayProcess.StartAsync(config, ct).ConfigureAwait(false);
        var retained = false;
        try
        {
            if (!await WaitForXrayAsync(core, ct).ConfigureAwait(false))
            {
                return new TunnelFailure(ConnectFailureReason.NoHandshake, "Xray did not carry the TLS check");
            }

            var listen = IPAddress.Parse(XrayDnsAddress);
            _resolverApplied = await ResolvConf.ApplyAsync(listen, _iface, _log).ConfigureAwait(false);
            if (!_resolverApplied)
            {
                return new TunnelFailure(ConnectFailureReason.TunnelSetupFailed, "Could not install the tunnel DNS");
            }

            EndpointAddress = endpoints[profile.Endpoint];
            Advertised = routes;
            _split = split;
            RoutingMode = Token(split, local.HasRules);
            Mode = split ? $"split ({local.ListName})" : "full";
            ListName = local.ListName;
            _xray = core;
            retained = true;
            _log.Info("tunnel", $"Xray connected on {_iface}");
            return null;
        }
        finally
        {
            if (!retained)
            {
                await core.DisposeAsync().ConfigureAwait(false);
            }
        }
    }

    private static string BuildXrayConfiguration(
        XrayTunInput input,
        XrayClientProfile profile,
        IReadOnlyDictionary<Uri, string> endpoints,
        XrayTunOptions options,
        XrayDnsInput dns)
    {
        if (profile.Json is { } config)
        {
            return XrayConfigBuilder.BuildImported(input, config, endpoints, options, dns);
        }

        var endpoint = endpoints[profile.Endpoint];
        var outbound = profile.Outbound(endpoint);
        return XrayConfigBuilder.Build(input, outbound, options, dns);
    }

    private async Task<bool> WaitForXrayAsync(LinuxXrayProcess core, CancellationToken ct)
    {
        var local = IPAddress.Parse(XrayProbeAddress);
        var source = new IPEndPoint(local, 0);
        var target = IPAddress.Parse(XrayProbeTarget);
        var endpoint = new IPEndPoint(target, XrayProbePort);
        var started = System.Diagnostics.Stopwatch.StartNew();
        while (core.Running && started.Elapsed < TimeSpan.FromSeconds(10))
        {
            ct.ThrowIfCancellationRequested();
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(3));
            var token = timeout.Token;
            try
            {
                using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
                socket.Bind(source);
                await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
                using var network = new NetworkStream(socket);
                using var tls = new SslStream(network);
                var settings = new SslClientAuthenticationOptions { TargetHost = "cloudflare-dns.com" };
                await tls.AuthenticateAsClientAsync(settings, token).ConfigureAwait(false);
                return true;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested &&
                ex is SocketException or IOException or OperationCanceledException or System.Security.Authentication.AuthenticationException)
            {
                if (ex is not SocketException { SocketErrorCode: SocketError.AddressNotAvailable })
                {
                    _log.Error("tunnel", "Xray TLS probe failed", ex);
                }
                await Task.Delay(250, ct).ConfigureAwait(false);
            }
        }

        return false;
    }
}
