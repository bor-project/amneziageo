using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class WebSocketProxyTransport : IWindowsProxyTransport
{
    public string? UnderlayExecutable => Environment.ProcessPath;
    public ProtectedComponent Component => ProtectedComponent.WebSocket;

    public async Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct)
    {
        if (record.Legacy)
        {
            var config = await store.GetConfigTextAsync(record.LegacyPublisher, ct).ConfigureAwait(false);
            return await TransportProxyProbes.CheckAsync(record, ct, legacyConfig: config).ConfigureAwait(false);
        }

        var target = await SelectedDestinationAsync(record, store, ct).ConfigureAwait(false);
        return await TransportProxyProbes.CheckAsync(record, ct, target: target).ConfigureAwait(false);
    }

    private static async Task<ProxyDestination?> SelectedDestinationAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct)
    {
        var state = await store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        foreach (var selection in state.Selections.Where(one => one.Reference == record.Reference))
        {
            var text = await store.GetConfigTextAsync(selection.Config, ct).ConfigureAwait(false);
            var target = ConfigServices.Target(text);
            var port = ConfigServices.EndpointPort(text);
            if (target is not null && port is > 0 and <= 65535)
            {
                return new(target.Host, port);
            }
        }

        return null;
    }

    public async Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        var front = WsEndpoint.From(start.Proxy);
        var token = front.Offered ? ServiceToken.HeaderOf(start.Config) : null;
        var port = start.Proxy.TargetPort;
        var probe = await WsCarrier.ProbeAsync(front, start.Address, port, token, null, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();

        Func<WsEndpoint, CancellationToken, Task<WsEndpoint?>>? refresh = front.Legacy && front.Offered ? RefreshAsync : null;
        if (refresh is not null && probe.Outcome is WsFrontOutcome.Refused or WsFrontOutcome.NoAnswer)
        {
            var moved = await RefreshAsync(front, ct).ConfigureAwait(false);
            if (moved is { } updated)
            {
                front = updated;
                probe = await WsCarrier.ProbeAsync(front, start.Address, port, token, null, ct).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }

        if (probe.Outcome != WsFrontOutcome.Ok)
        {
            var fault = probe.Outcome switch
            {
                WsFrontOutcome.Tls => "proxy-tls",
                WsFrontOutcome.Refused => WsCarrier.RefusalFault(probe.Detail),
                _ => "proxy-no-answer",
            };
            var diagnostic = probe.Outcome == WsFrontOutcome.AccessDenied
                ? new TransportProxyDiagnostic("connect", "access-denied")
                : null;
            throw new TransportProxyFault(fault, diagnostic);
        }

        var carrier = WsCarrier.Start(front, start.Address, port, token, null, start.Note, refreshLegacy: refresh,
            networkAccessChanged: start.WebSocketAccessChanged);
        return new Session(carrier);

        async Task<WsEndpoint?> RefreshAsync(WsEndpoint dialled, CancellationToken stop)
        {
            try
            {
                var offers = new ServerOffers(start.Store);
                var latest = await offers.FrontAsync(start.Name, start.Config, stop).ConfigureAwait(false);
                if (latest is not { Offered: true } named)
                {
                    return null;
                }

                var candidate = (named with { Legacy = true }).Normalize();
                return FrontRedial.Moved(dialled, candidate) ? candidate : null;
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                start.Logger.LogWarning(ex, "{Name}: the published WebSocket front could not be refreshed", start.Name);
                return null;
            }
        }
    }

    private sealed class Session : IWindowsProxySession
    {
        private readonly WsCarrier _carrier;
        private int _stopped;

        /// <summary>
        /// ctor
        /// </summary>
        public Session(WsCarrier carrier)
        {
            _carrier = carrier;
        }

        public int LocalPort => _carrier.LocalPort;
        public Task<ProxyTransportExit>? Exit => null;

        public ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _stopped, 1) == 0)
            {
                _carrier.Dispose();
            }

            return ValueTask.CompletedTask;
        }
    }
}
