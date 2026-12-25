using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal sealed class HttpProxyTransport : IWindowsProxyTransport
{
    public string? UnderlayExecutable => Environment.ProcessPath;
    public ProtectedComponent Component => ProtectedComponent.Tunnel;

    public Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct) => TransportProxyProbes.CheckAsync(record, ct);

    public Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        if (start.Proxy.Record.Legacy || start.Proxy.TargetPort is < 1 or > 65535
            || ProxyTargetRules.NormalizeHost(start.Proxy.TargetHost) is null)
        {
            throw new TransportProxyFault("bad-proxy");
        }

        return HttpProxySession.StartAsync(start, ct);
    }

    internal static async ValueTask<Stream> ConnectAsync(IPAddress address, int port, CancellationToken ct)
    {
        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            var endpoint = new IPEndPoint(address, port);
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }
}
