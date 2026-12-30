using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Geo;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal static class AdapterDns
{
    internal static async Task<IReadOnlyList<IPAddress>> ResolveAsync(
        string host,
        DnsConfigurator dns,
        ILogger logger,
        CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var addressLiteral))
        {
            return [addressLiteral];
        }

        foreach (var address in dns.CaptureUpstream().Take(2))
        {
            if (!IPAddress.TryParse(address, out var resolver) || IPAddress.IsLoopback(resolver))
            {
                continue;
            }

            var ipv4 = AskAsync(resolver, 1);
            var ipv6 = AskAsync(resolver, 28);
            var answers = await Task.WhenAll(ipv4, ipv6).ConfigureAwait(false);
            var found = answers.SelectMany(answer => answer).Distinct().ToArray();
            if (found.Length > 0)
            {
                return found;
            }
        }

        return await TunnelEndpoint.ResolveAsync(host, ct).ConfigureAwait(false);

        async Task<IReadOnlyList<IPAddress>> AskAsync(IPAddress resolver, int type)
        {
            try
            {
                var query = DnsMessage.BuildQuery(host, type);
                var timeout = TimeSpan.FromSeconds(2);
                var answer = await StreamDns.AskAsync(query, resolver, timeout, ct: ct).ConfigureAwait(false);
                return answer.Length >= 12 && answer[0] == query[0] && answer[1] == query[1]
                    && DnsMessage.QuestionType(answer) == type
                    && string.Equals(DnsMessage.QuestionName(answer), host.TrimEnd('.'), StringComparison.OrdinalIgnoreCase)
                    ? DnsMessage.Addresses(answer) : [];
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException)
            {
                logger.LogDebug(ex, "Could not resolve the service endpoint on {Resolver}", resolver);
                return [];
            }
        }
    }
}
