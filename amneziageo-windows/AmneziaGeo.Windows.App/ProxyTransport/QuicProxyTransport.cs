using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal sealed class QuicProxyTransport : IWindowsProxyTransport
{
    private static readonly TimeSpan ProbeTimeout = TimeSpan.FromSeconds(10);

    public string? UnderlayExecutable => Environment.ProcessPath;
    public ProtectedComponent Component => ProtectedComponent.Tunnel;

    public async Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ProbeTimeout);
        try
        {
            var addresses = await Dns.GetHostAddressesAsync(record.Proxy.Host, budget.Token).ConfigureAwait(false);
            if (addresses.Length == 0)
            {
                return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-no-address");
            }

            var connection = await QuicProxyConnection.OpenAsync(record.Proxy, addresses[0], budget.Token).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                return new TransportProxyProbeResult(TransportProxyAvailability.Available, ProtocolVersion: 1);
            }
        }
        catch (TransportProxyFault ex)
        {
            return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, ex.Code, Diagnostic: ex.Diagnostic);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException)
        {
            var code = QuicProxyConnection.FailureCode(ex);
            return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, code);
        }
    }

    public Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        if (start.Proxy.Record.Legacy || start.Proxy.TargetPort is < 1 or > 65535
            || ProxyTargetRules.NormalizeHost(start.Proxy.TargetHost) is null)
        {
            throw new TransportProxyFault("bad-proxy");
        }

        return QuicProxySession.StartAsync(start, ct);
    }
}
