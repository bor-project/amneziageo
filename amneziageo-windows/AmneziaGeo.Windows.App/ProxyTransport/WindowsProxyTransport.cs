using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal interface IWindowsProxyTransport
{
    string? UnderlayExecutable { get; }
    ProtectedComponent Component { get; }

    Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct);

    Task<IProxyTransportSession> StartAsync(ProxyTransportStart start, CancellationToken ct);
}

internal sealed record ProxyTransportStart(
    ResolvedTransportProxy Proxy,
    IPAddress Address,
    string Name,
    string Config,
    IStateStore Store,
    ILogger Logger,
    Action<SocketError>? WebSocketAccessChanged = null)
{
    internal DatagramProxyStart Datagram() =>
        new(Proxy, Address,
            (message, error) => Logger.LogWarning(error, "{Name}: {Message}", Name, message),
            (message, error) => Logger.LogDebug(error, "{Name}: {Message}", Name, message));

    internal void Note(string message, Exception? error)
    {
        if (error is not null)
        {
            Logger.LogWarning(error, "{Name}: {Message}", Name, message);
        }
        else
        {
            Logger.LogDebug("{Name}: {Message}", Name, message);
        }
    }
}

internal static class WindowsProxyTransport
{
    private static readonly WebSocketProxyTransport WebSocket = new();
    private static readonly HttpProxyTransport Http = new();
    private static readonly QuicProxyTransport Quic = new();

    internal static Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct)
    {
        var transport = For(record.Proxy.Transport);
        return transport is not null
            ? transport.ProbeAsync(record, store, ct)
            : TransportProxyProbes.CheckAsync(record, ct);
    }

    internal static IWindowsProxyTransport? For(string transport) => transport switch
    {
        "websocket" => WebSocket,
        "http" or "xhttp" => Http,
        "quic" => Quic,
        _ => null,
    };
}
