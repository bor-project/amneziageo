using System.Net;
using System.Net.Sockets;
using Android.Content;
using Network = Android.Net.Network;
using ParcelFileDescriptor = Android.OS.ParcelFileDescriptor;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;

namespace AmneziaGeo.Android.Engine;

internal sealed class AndroidTunnelProxyOutbound : IProxyOutbound
{
    private readonly Context _context;
    private readonly IPAddress[] _addresses;

    /// <summary>
    /// ctor
    /// </summary>
    public AndroidTunnelProxyOutbound(Context context, IReadOnlyList<string> addresses)
    {
        _context = context;
        _addresses = [.. TunnelInbound.Hosts(addresses).Select(IPAddress.Parse)];
    }

    public async Task<(IProxyLink? Link, ProxyOutcome Outcome)> ConnectAsync(
        string host,
        int port,
        CancellationToken ct)
    {
        var network = AndroidNetworks.Tunnel(_context, _addresses);
        if (network is null)
        {
            return (null, ProxyOutcome.Failed);
        }

        try
        {
            var addresses = IPAddress.TryParse(host, out var address)
                ? [address]
                : await Task.Run(() => Resolve(network, host), ct).ConfigureAwait(false);
            using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));

            foreach (var target in addresses)
            {
                if (AndroidNetworks.Carries(_context, network, target) != true)
                {
                    continue;
                }

                var endpoint = new IPEndPoint(target, port);
                var link = await OpenAsync(network, endpoint, timeout.Token).ConfigureAwait(false);
                if (link is not null)
                {
                    return (link, ProxyOutcome.Ok);
                }
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
        catch (Java.Lang.Exception ex)
        {
            global::Android.Util.Log.Warn("AndroidTunnelProxy", ex, "Opening a route through the VPN failed");
        }

        return (null, ProxyOutcome.Failed);
    }

    private static IPAddress[] Resolve(Network network, string host)
    {
        var answers = network.GetAllByName(host) ?? [];
        return [.. answers.Select(answer => answer.HostAddress)
            .Select(address => IPAddress.TryParse(address, out var ip) ? ip : null).OfType<IPAddress>()];
    }

    private static async Task<IProxyLink?> OpenAsync(Network network, IPEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(endpoint.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var retained = false;
        try
        {
            var fd = socket.Handle.ToInt32();
            using var duplicate = ParcelFileDescriptor.FromFd(fd);
            try
            {
                if (duplicate?.FileDescriptor is not { } descriptor)
                {
                    return null;
                }

                network.BindSocket(descriptor);
            }
            finally
            {
                duplicate?.Close();
            }

            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            var link = new Link(socket);
            retained = true;
            return link;
        }
        catch (SocketException ex)
        {
            using var error = global::Java.Lang.Throwable.FromException(ex);
            global::Android.Util.Log.Debug("AndroidTunnelProxy", error, "Connecting a proxied socket failed");
            return null;
        }
        finally
        {
            if (!retained)
            {
                socket.Dispose();
            }
        }
    }

    private sealed class Link : IProxyLink
    {
        /// <summary>
        /// ctor
        /// </summary>
        public Link(Socket socket)
        {
            Socket = socket;
        }

        public Socket Socket { get; }

        public void Count(int bytes)
        {
        }

        public void Dispose()
        {
            Socket.Dispose();
        }
    }
}
