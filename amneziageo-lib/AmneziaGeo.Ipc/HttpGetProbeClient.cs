using System.Globalization;
using System.Net;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

internal static class HttpGetProbeClient
{
    internal static async Task<XHttpProbeClient.Response> SendAsync(
        OfferedProxy proxy,
        string nonce,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>> connect,
        CancellationToken ct,
        ProxyDestination? target)
    {
        using var connection = new HttpGetConnection(proxy, connect);
        await connection.AuthenticateAsync(ct).ConfigureAwait(false);
        var query = new Dictionary<string, string>();
        if (target is not null)
        {
            query["host"] = target.Host;
            query["port"] = target.Port.ToString(CultureInfo.InvariantCulture);
        }

        var path = connection.BasePath + "_amneziageo/probe/" + nonce;
        var reply = await connection.SendAsync(path, query, [], "probe", ct).ConfigureAwait(false);
        return new XHttpProbeClient.Response(reply.Status, reply.Body);
    }
}
