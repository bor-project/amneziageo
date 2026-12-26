namespace AmneziaGeo.Ipc;

internal sealed class WebSocketProxySession : IProxyTransportSession
{
    private readonly WsCarrier _carrier;
    private int _stopped;

    /// <summary>
    /// ctor
    /// </summary>
    public WebSocketProxySession(WsCarrier carrier)
    {
        _carrier = carrier;
    }

    public int LocalPort => _carrier.LocalPort;
    public Task<ProxyTransportExit>? Exit => null;

    public bool Renew() => _carrier.Renew();

    public ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _stopped, 1) == 0)
        {
            _carrier.Dispose();
        }

        return ValueTask.CompletedTask;
    }
}
