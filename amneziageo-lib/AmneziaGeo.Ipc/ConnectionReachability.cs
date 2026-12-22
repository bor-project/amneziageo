using System.Net;
using System.Net.Sockets;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Checks whether any address of a VPN server or TCP proxy answers.
/// </summary>
public static class ConnectionReachability
{
    private const int EchoTimeoutMs = 1500;
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(4);

    /// <summary>
    /// Sends ICMP for a VPN endpoint or connects to a TCP proxy port.
    /// </summary>
    public static Task<bool> IsReachableAsync(string host, int? tcpPort, CancellationToken ct)
    {
        return IsReachableAsync(host, tcpPort, null, ct);
    }

    /// <summary>
    /// Checks the endpoint using sockets confined by the caller.
    /// </summary>
    public static Task<bool> IsReachableAsync(
        string host,
        int? tcpPort,
        Func<Socket, bool>? confine,
        CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress[]>>? resolve = null)
    {
        if (tcpPort is < 1 or > 65535)
        {
            return Task.FromResult(false);
        }

        return IsReachableAsync(host, resolve ?? Dns.GetHostAddressesAsync, ProbeAsync, ct);

        Task<bool> ProbeAsync(IPAddress address, CancellationToken token) => tcpPort is { } port
            ? ConnectAsync(address, port, confine, token)
            : EchoAsync(address, confine, token);
    }

    internal static async Task<bool> IsReachableAsync(
        string host,
        Func<string, CancellationToken, Task<IPAddress[]>> resolve,
        Func<IPAddress, CancellationToken, Task<bool>> probe,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        host = host.Trim();
        if (host.Length == 0)
        {
            return false;
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(_timeout);

        try
        {
            var addresses = IPAddress.TryParse(host.Trim('[', ']'), out var literal)
                ? [literal]
                : await resolve(host, deadline.Token).WaitAsync(deadline.Token).ConfigureAwait(false);
            var pending = addresses.Distinct().Select(address => probe(address, deadline.Token)).ToList();
            while (pending.Count > 0)
            {
                var completed = await Task.WhenAny(pending).WaitAsync(deadline.Token).ConfigureAwait(false);
                if (await completed.ConfigureAwait(false))
                {
                    ct.ThrowIfCancellationRequested();
                    deadline.Cancel();
                    return true;
                }

                pending.Remove(completed);
            }
        }
        catch (Exception ex) when (ex is SocketException or ArgumentException or OperationCanceledException)
        {
            ct.ThrowIfCancellationRequested();
        }

        ct.ThrowIfCancellationRequested();
        return false;
    }

    private static async Task<bool> EchoAsync(IPAddress address, Func<Socket, bool>? confine, CancellationToken ct)
    {
        var trip = confine is null
            ? await IcmpEcho.RoundTripAsync(address, EchoTimeoutMs, ct).ConfigureAwait(false)
            : await IcmpEcho.ConfinedAsync(address, EchoTimeoutMs, confine, ct).ConfigureAwait(false);
        return trip >= 0;
    }

    private static async Task<bool> ConnectAsync(IPAddress address, int port, Func<Socket, bool>? confine, CancellationToken ct)
    {
        try
        {
            using var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp);
            if (confine is not null && !confine(socket))
            {
                return false;
            }

            await socket.ConnectAsync(new IPEndPoint(address, port), ct).ConfigureAwait(false);
            return true;
        }
        catch (SocketException)
        {
            return false;
        }
    }
}
