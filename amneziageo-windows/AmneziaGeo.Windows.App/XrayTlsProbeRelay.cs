using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayTlsProbeRelay : IDisposable
{
    private readonly List<TcpListener> _reservations = [];
    private readonly IPEndPoint[] _endpoints;

    /// <summary>
    /// ctor
    /// </summary>
    internal XrayTlsProbeRelay()
    {
        var count = XrayTlsProbe.Targets.Count;
        var initialized = false;
        try
        {
            for (var index = 0; index < count; index++)
            {
                var listener = new TcpListener(IPAddress.Loopback, 0) { ExclusiveAddressUse = true };
                _reservations.Add(listener);
                listener.Start();
            }

            _endpoints = _reservations.Select(listener => (IPEndPoint)listener.LocalEndpoint).ToArray();
            Ports = _endpoints.Select(endpoint => endpoint.Port).ToArray();
            initialized = true;
        }
        finally
        {
            if (!initialized)
            {
                ReleasePorts();
            }
        }
    }

    internal IReadOnlyList<int> Ports { get; }

    internal async Task<bool> CheckAsync(ILogger logger, CancellationToken ct)
    {
        var targets = XrayTlsProbe.Targets;
        for (var index = 0; index < targets.Count; index++)
        {
            ct.ThrowIfCancellationRequested();
            var endpoint = _endpoints[index];
            var target = targets[index];
            if (await XrayTunnelEngine.ProbeTlsAsync(endpoint, target.ServerName, logger, ct).ConfigureAwait(false))
            {
                return true;
            }
        }

        return false;
    }

    internal void ReleasePorts()
    {
        foreach (var reservation in _reservations)
        {
            reservation.Stop();
        }
    }

    public void Dispose() => ReleasePorts();
}
