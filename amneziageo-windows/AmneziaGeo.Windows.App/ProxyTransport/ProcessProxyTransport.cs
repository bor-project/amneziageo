using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class ProcessProxyTransport : IWindowsProxyTransport
{
    public string UnderlayExecutable => XHttpProcess.ExecutablePath;
    public ProtectedComponent Component => ProtectedComponent.HttpProxy;

    public Task<TransportProxyProbeResult> ProbeAsync(
        CatalogTransportProxy record,
        IStateStore store,
        CancellationToken ct) => TransportProxyProbes.CheckAsync(record, ct);

    public async Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        var process = await XHttpProcess.StartTransportAsync(start.Proxy, start.Address, ct, start.Note, Pressure).ConfigureAwait(false);
        return new Session(process);

        void Pressure(XHttpPressure value)
        {
            start.Logger.LogWarning("{Name}: Transport proxy UDP {Stage} queue discarded {Packets} packets ({Bytes} bytes); totals {TotalPackets} packets ({TotalBytes} bytes).",
                start.Name, value.Stage, value.DroppedPackets, value.DroppedBytes, value.TotalPackets, value.TotalBytes);
        }
    }

    private sealed class Session : IWindowsProxySession
    {
        private readonly XHttpProcess _process;

        /// <summary>
        /// ctor
        /// </summary>
        public Session(XHttpProcess process)
        {
            _process = process;
            Exit = WaitForExitAsync(process);
        }

        public int LocalPort => _process.LocalPort;
        public Task<ProxyTransportExit> Exit { get; }

        public ValueTask DisposeAsync() => _process.DisposeAsync();

        private static async Task<ProxyTransportExit> WaitForExitAsync(XHttpProcess process)
        {
            var code = await process.Completion.ConfigureAwait(false);
            return new ProxyTransportExit(code, process.FailureCode);
        }
    }
}
