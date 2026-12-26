using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Where the gateway opens a session. A name the rules send through the tunnel is looked up behind the tunnel and
/// opened there, whatever the system was answered for it; an address the system got in place of a real one is
/// reached on the physical adapter, so a session never comes back into the gateway; anything else is opened as any
/// other socket of this machine and the routing table carries it.
/// </summary>
internal sealed class NamedProxyOutbound : IProxyOutbound
{
    private const int ConnectTimeoutMs = 8000;
    private readonly DnsProxy _names;
    private readonly SubstitutedAddresses _substituted;
    private readonly Func<uint?> _tunnelInterface;
    private readonly Func<uint> _physicalInterface;
    private readonly ILogger _logger;
    private readonly GatewayLoopGuard? _guard;

    /// <summary>
    /// ctor
    /// </summary>
    public NamedProxyOutbound(
        DnsProxy names,
        SubstitutedAddresses substituted,
        Func<uint?> tunnelInterface,
        Func<uint> physicalInterface,
        ILogger logger,
        GatewayLoopGuard? guard = null)
    {
        _names = names;
        _substituted = substituted;
        _tunnelInterface = tunnelInterface;
        _physicalInterface = physicalInterface;
        _logger = logger;
        _guard = guard;
    }

    /// <inheritdoc/>
    public async Task<(IProxyLink? Link, ProxyOutcome Outcome)> ConnectAsync(
        string host,
        int port,
        CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            var single = new[] { literal };
            return await OpenAsync(single, port, null, ct).ConfigureAwait(false);
        }

        var verdict = _names.NameVerdict(host);
        if (verdict == RouteVerdict.Block)
        {
            return (null, ProxyOutcome.Blocked);
        }

        if (verdict == RouteVerdict.Proxy)
        {
            var carried = await _names.TunnelAddressesAsync(host).ConfigureAwait(false);
            var tunnel = _tunnelInterface();
            return await OpenAsync(carried, port, tunnel, ct).ConfigureAwait(false);
        }

        var resolved = await ResolveAsync(host, ct).ConfigureAwait(false);
        return await OpenAsync(resolved, port, null, ct).ConfigureAwait(false);
    }

    private async Task<(IProxyLink? Link, ProxyOutcome Outcome)> OpenAsync(
        IReadOnlyList<IPAddress> addresses,
        int port,
        uint? pinned,
        CancellationToken ct)
    {
        var failure = ProxyOutcome.Failed;
        foreach (var address in addresses)
        {
            var ipv4 = address.AddressFamily == AddressFamily.InterNetwork;
            var index = ipv4 ? pinned ?? (_substituted.Contains(address) ? _physicalInterface() : 0u) : 0u;
            if (_guard?.CanOpen(address, index) == false)
            {
                failure = ProxyOutcome.Blocked;
                continue;
            }

            var target = new IPEndPoint(address, port);
            var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
            var registration = default(IDisposable);
            try
            {
                if (index > 0)
                {
                    UnicastInterface.Pin(socket, index);
                }

                if (_guard is not null && ipv4)
                {
                    var local = new IPEndPoint(IPAddress.Any, 0);
                    socket.Bind(local);
                    registration = _guard.Track(socket, target.Equals);
                }

                using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
                timeout.CancelAfter(ConnectTimeoutMs);
                await socket.ConnectAsync(target, timeout.Token).ConfigureAwait(false);
                var link = new NamedProxyLink(socket, registration);
                return (link, ProxyOutcome.Ok);
            }
            catch (Exception ex)
            {
                registration?.Dispose();
                socket.Dispose();
                _logger.LogDebug(ex, "the session to {Address}:{Port} did not open on interface {Index}", address, port, index);
            }
        }

        return (null, failure);
    }

    private async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        try
        {
            return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "{Host} was not looked up, so the session to it did not open", host);
            return [];
        }
    }

    /// <summary>
    /// Socket the session runs on; the proxy counts what it carries on its own.
    /// </summary>
    private sealed class NamedProxyLink : IProxyLink
    {
        private readonly IDisposable? _registration;

        /// <summary>
        /// ctor
        /// </summary>
        public NamedProxyLink(Socket socket, IDisposable? registration)
        {
            Socket = socket;
            _registration = registration;
        }

        /// <inheritdoc/>
        public Socket Socket { get; }

        /// <inheritdoc/>
        public void Count(int bytes)
        {
        }

        /// <inheritdoc/>
        public void Dispose()
        {
            _registration?.Dispose();
            Socket.Dispose();
        }
    }
}
