using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

public enum DialPathIssue
{
    None,
    Server,
    Proxy,
}

public readonly record struct DialProbeTarget(string Host, int? TcpPort, bool Proxy)
{
    public static DialProbeTarget FromConfig(string text, ResolvedTransportProxy? proxy)
    {
        if (proxy is null)
        {
            return new DialProbeTarget(ConfigServices.Host(text), null, false);
        }

        var front = proxy.Record.Proxy;
        return new DialProbeTarget(front.Host, front.Transport == "quic" ? null : front.Port, true);
    }
}

public static class DialPathProbe
{
    public const int FailedAttempts = 3;
    public static readonly TimeSpan CheckInterval = TimeSpan.FromSeconds(5);

    public static bool IsNetworkFailure(ConnectFailureReason reason) =>
        reason is ConnectFailureReason.NoHandshake or ConnectFailureReason.UnderlayUnreachable or ConnectFailureReason.Timeout;

    public static async Task<DialPathIssue> CheckAsync(IReadOnlyList<DialProbeTarget> targets,
        Func<Socket, bool>? bypass, CancellationToken ct, Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        var endpoints = targets.Where(target => !string.IsNullOrWhiteSpace(target.Host)).Distinct().ToArray();
        if (endpoints.Length == 0)
        {
            return DialPathIssue.None;
        }

        var sent = 0;
        var bind = bypass is null ? null : (Func<Socket, bool>)Bind;
        using var round = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = endpoints.Select(target =>
            ConnectionReachability.IsReachableAsync(target.Host, target.TcpPort, bind, round.Token, resolve)).ToList();

        while (pending.Count > 0)
        {
            var completed = await Task.WhenAny(pending).ConfigureAwait(false);
            if (await completed.ConfigureAwait(false))
            {
                round.Cancel();
                return DialPathIssue.None;
            }

            pending.Remove(completed);
        }

        return bypass is not null && Volatile.Read(ref sent) == 0 ? DialPathIssue.None
            : endpoints.All(target => target.Proxy) ? DialPathIssue.Proxy : DialPathIssue.Server;

        bool Bind(Socket socket)
        {
            if (!bypass!(socket))
            {
                return false;
            }

            Interlocked.Exchange(ref sent, 1);
            return true;
        }
    }
}
