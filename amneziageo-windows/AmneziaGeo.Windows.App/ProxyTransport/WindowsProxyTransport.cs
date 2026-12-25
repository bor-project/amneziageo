using System.Net;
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

    Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct);
}

internal interface IWindowsProxySession : IAsyncDisposable
{
    int LocalPort { get; }
    Task<ProxyTransportExit>? Exit { get; }
}

internal sealed record ProxyTransportStart(
    ResolvedTransportProxy Proxy,
    IPAddress Address,
    string Name,
    string Config,
    IStateStore Store,
    ILogger Logger)
{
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

internal sealed record ProxyTransportExit(int? Code, string Fault);

internal static class WindowsProxyTransport
{
    private static readonly WebSocketProxyTransport WebSocket = new();
    private static readonly HttpProxyTransport Http = new();
    private static readonly QuicProxyTransport Quic = new();
    private static readonly ProcessProxyTransport QuicFallback = new();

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
        "quic" => QuicProxyRuntime.IsAvailable ? Quic : QuicFallback,
        _ => null,
    };
}
