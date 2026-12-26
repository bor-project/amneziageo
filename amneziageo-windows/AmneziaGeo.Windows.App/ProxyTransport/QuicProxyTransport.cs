using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal sealed class QuicProxyTransport : IWindowsProxyTransport
{
    public string? UnderlayExecutable => Environment.ProcessPath;
    public ProtectedComponent Component => ProtectedComponent.Tunnel;

    public Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct) => TransportProxyProbes.CheckAsync(record, ct);

    public Task<IProxyTransportSession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        var request = start.Datagram();
        return DatagramProxyTransport.StartAsync(request, ct);
    }
}
