using System.Net;
using System.Text.Json;

namespace AmneziaGeo.Windows.App;

internal enum PeerEngine
{
    AmneziaWG = 1,
    Xray = 2,
}

internal sealed record PeerTransport(PeerEngine Engine, IPEndPoint Endpoint);

/// <summary>
/// Передаёт фактические адреса серверов работающего туннеля.
/// </summary>
internal sealed record PeerTransports(PeerEngine Engine, string[] Servers)
{
    internal static IReadOnlyCollection<PeerTransport> Xray(IReadOnlyDictionary<Uri, string> pinned)
    {
        var endpoints = new HashSet<PeerTransport>();
        foreach (var (server, address) in pinned)
        {
            if (server.Port > 0 && IPAddress.TryParse(address, out var ip))
            {
                var endpoint = new IPEndPoint(ip, server.Port);
                var transport = new PeerTransport(PeerEngine.Xray, endpoint);
                endpoints.Add(transport);
            }
        }

        return endpoints;
    }

    internal static string DescribeXray(IReadOnlyDictionary<Uri, string> pinned)
    {
        var endpoints = Xray(pinned);
        return DescribeXray(endpoints);
    }

    internal static string DescribeXray(IReadOnlyCollection<PeerTransport> endpoints)
    {
        var values = endpoints.Select(point => point.Endpoint.ToString()).ToArray();
        var report = new PeerTransports(PeerEngine.Xray, values);
        return JsonSerializer.Serialize(report);
    }

    internal static string DescribeAmnezia(IPAddress address, int port)
    {
        var endpoint = new IPEndPoint(address, port);
        var value = endpoint.ToString();
        var report = new PeerTransports(PeerEngine.AmneziaWG, [value]);
        return JsonSerializer.Serialize(report);
    }

    internal static async Task<IReadOnlyCollection<PeerTransport>> ReadAsync(
        IEnumerable<string> peers,
        Func<string, CancellationToken, Task<PeerTransports?>> read,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var queries = peers.Select(peer => read(peer, ct)).ToArray();
        var replies = await Task.WhenAll(queries).ConfigureAwait(false);
        var endpoints = new HashSet<PeerTransport>();
        foreach (var reply in replies)
        {
            if (reply?.Servers is null || reply.Engine is not (PeerEngine.Xray or PeerEngine.AmneziaWG))
            {
                continue;
            }

            foreach (var value in reply.Servers)
            {
                if (IPEndPoint.TryParse(value, out var endpoint) && endpoint.Port > 0)
                {
                    var item = new PeerTransport(reply.Engine, endpoint);
                    endpoints.Add(item);
                }
            }
        }

        ct.ThrowIfCancellationRequested();
        return endpoints;
    }
}
