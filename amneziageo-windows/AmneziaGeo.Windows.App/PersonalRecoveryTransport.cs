using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App.Fleet;

namespace AmneziaGeo.Windows.App;

internal sealed class PersonalRecoveryTransport : IPersonalRecoveryTransport
{
    private readonly AgentMode _mode;
    private readonly FleetControl _fleet;
    private readonly AgentControl _control;
    private readonly Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> _resolve;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalRecoveryTransport(
        AgentMode mode,
        FleetControl fleet,
        AgentControl control,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>> resolve)
    {
        _mode = mode;
        _fleet = fleet;
        _control = control;
        _resolve = resolve;
    }

    public bool IsHolding((Guid Issuer, Guid Subscription) source)
    {
        return _mode.MultiServer ? _fleet.HoldsSubscription(source) : _control.HoldsSubscription(source);
    }

    public async ValueTask<Stream> ConnectAsync(
        SocketsHttpConnectionContext context,
        CancellationToken ct)
    {
        var endpoint = context.DnsEndPoint;
        var addresses = await _resolve(endpoint.Host, ct).ConfigureAwait(false);
        if (addresses.Count == 0)
        {
            const int error = (int)SocketError.HostNotFound;
            throw new SocketException(error);
        }

        var ordered = TunnelEndpoint.Ordered(addresses).ToArray();
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        var stream = default(NetworkStream);
        try
        {
            await socket.ConnectAsync(ordered, endpoint.Port, ct).ConfigureAwait(false);
            stream = new NetworkStream(socket, ownsSocket: true);
            return stream;
        }
        finally
        {
            if (stream is null)
            {
                socket.Dispose();
            }
        }
    }
}
