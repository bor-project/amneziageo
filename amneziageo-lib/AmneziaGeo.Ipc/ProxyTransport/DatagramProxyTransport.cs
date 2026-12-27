using System.Net;
using System.Net.Sockets;
using System.Runtime.Versioning;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

internal interface IProxyTransportSession : IAsyncDisposable
{
    int LocalPort { get; }
    Task<ProxyTransportExit>? Exit { get; }
}

internal sealed record ProxyTransportExit(int? Code, string Fault);

internal sealed record DatagramProxyStart(
    ResolvedTransportProxy Proxy,
    IPAddress Address,
    Action<string, Exception?> Warn,
    Action<string, Exception?> Debug);

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("windows")]
internal static class DatagramProxyTransport
{
    internal static Task<IProxyTransportSession> StartAsync(DatagramProxyStart start, CancellationToken ct)
    {
        var proxy = start.Proxy;
        if (proxy.Record.Legacy || proxy.TargetPort is < 1 or > 65535
            || ProxyTargetRules.NormalizeHost(proxy.TargetHost) is null)
        {
            throw new TransportProxyFault("bad-proxy");
        }

        return proxy.Record.Proxy.Transport switch
        {
            "http" or "xhttp" => HttpProxySession.StartAsync(start, ct),
            "quic" => QuicProxySession.StartAsync(start, ct),
            _ => throw new TransportProxyFault("proxy-platform-unsupported"),
        };
    }

    internal static async Task<TransportProxyProbeResult> ProbeQuicAsync(
        OfferedProxy proxy,
        IPAddress address,
        CancellationToken ct,
        ProxyDestination? target = null)
    {
        if (target is not null && (ProxyTargetRules.NormalizeHost(target.Host) is null || target.Port is < 1 or > 65535))
        {
            return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "bad-proxy-target");
        }

        try
        {
            var connection = await QuicProxyConnection.OpenAsync(proxy, address, ct).ConfigureAwait(false);
            await using (connection.ConfigureAwait(false))
            {
                if (target is not null)
                {
                    var stream = await connection.OpenDatagramsAsync(target.Host, target.Port, ct).ConfigureAwait(false);
                    // Confirm the UDP stream with an orderly close.
                    stream.CompleteWrites();
                    var confirmation = new byte[1];
                    var received = await stream.ReadAsync(confirmation, ct).ConfigureAwait(false);
                    if (received != 0)
                    {
                        return new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-bad-answer");
                    }
                }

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
