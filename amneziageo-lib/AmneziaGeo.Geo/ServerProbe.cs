using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

/// <summary>
/// Выбирает адрес и порт для проверки доступности сервера.
/// </summary>
public static class ServerProbe
{
    public static async Task<(string Host, int Port)> EndpointAsync(
        IStateStore store,
        string config,
        string text,
        ConfigTransport? transport,
        CancellationToken ct,
        ServerOffer? cachedOffer = null)
    {
        ct.ThrowIfCancellationRequested();
        var profile = XrayClientProfile.Read(text);
        if (profile is not null)
        {
            return XrayEndpoint(profile);
        }

        var direct = (Host: ConfigServices.Host(text), Port: 0);
        if (transport?.UseWebSocket == true)
        {
            var offer = cachedOffer ?? await ServerOfferStore.ReadAsync(store, config, text, ct).ConfigureAwait(false);
            if (WsEndpoint.Of(text, offer, transport) is { } front)
            {
                direct = (front.Host, front.Port);
            }
        }

        return await ServerOffers.ProbeEndpointAsync(store, config, direct, ct).ConfigureAwait(false);
    }

    private static (string Host, int Port) XrayEndpoint(XrayClientProfile profile)
    {
        var (protocol, transport, security) = profile.PrimaryOutbound;
        var tcpProtocol = protocol.ToLowerInvariant() is "vless" or "vmess" or "trojan";
        var network = transport.ToLowerInvariant();
        var tcpTransport = network is "raw" or "tcp" or "ws" or "websocket" or "httpupgrade" or "grpc"
            || ((network is "xhttp" or "splithttp") && security.Equals("reality", StringComparison.OrdinalIgnoreCase));
        var port = tcpProtocol && tcpTransport ? profile.Endpoint.Port : 0;
        return (profile.Endpoint.IdnHost, port);
    }
}
