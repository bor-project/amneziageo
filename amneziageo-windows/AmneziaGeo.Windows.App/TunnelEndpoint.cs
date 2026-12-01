using System.Globalization;
using System.Net;
using System.Net.Sockets;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Resolves the addresses of the tunnel's public endpoint.
/// </summary>
internal static class TunnelEndpoint
{
    /// <summary>
    /// Reads the host and port of a peer endpoint.
    /// </summary>
    public static (string Host, int Port)? Parse(string? endpoint)
    {
        if (string.IsNullOrWhiteSpace(endpoint))
        {
            return null;
        }

        var colon = endpoint.LastIndexOf(':');
        if (colon <= 0 || !int.TryParse(endpoint[(colon + 1)..].Trim(), NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535)
        {
            return null;
        }

        var host = endpoint[..colon].Trim().Trim('[', ']');
        return host.Length > 0 ? (host, port) : null;
    }

    /// <summary>
    /// Resolves the addresses of a hostname within the dial budget.
    /// </summary>
    public static async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, CancellationToken ct)
    {
        if (IPAddress.TryParse(host, out var literal))
        {
            return [literal];
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(3));
        try
        {
            return await Dns.GetHostAddressesAsync(host, limit.Token).ConfigureAwait(false);
        }
        catch (SocketException)
        {
            return [];
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return [];
        }
    }

    /// <summary>
    /// Tries both address families before additional addresses.
    /// </summary>
    public static IReadOnlyList<IPAddress> Ordered(IReadOnlyList<IPAddress> answers)
    {
        var addresses = answers.Select(ip => ip.IsIPv4MappedToIPv6 ? ip.MapToIPv4() : ip).Distinct().ToArray();
        var v4 = addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetwork).ToArray();
        var v6 = addresses.Where(ip => ip.AddressFamily == AddressFamily.InterNetworkV6).ToArray();
        return [.. v4.Take(1), .. v6.Take(1), .. v4.Skip(1), .. v6.Skip(1)];
    }

    /// <summary>
    /// Stores the address together with the host it serves.
    /// </summary>
    public static string Write(string host, IPAddress address) => $"{host}\n{address}";

    /// <summary>
    /// Reads the selected address of the matching host.
    /// </summary>
    public static IPAddress? Read(string? value, string host)
    {
        var separator = value?.IndexOf('\n') ?? -1;
        return separator > 0 && string.Equals(value![..separator], host, StringComparison.OrdinalIgnoreCase)
            && IPAddress.TryParse(value[(separator + 1)..], out var address)
                ? address
                : null;
    }
}
