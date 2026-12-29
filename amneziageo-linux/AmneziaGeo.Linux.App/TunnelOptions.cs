using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// What a connection applies beyond its routing rules: the resolvers the destinations that stay on the machine's
/// own network are looked up through, the idle window a destination keeps the route it earned, the transport the
/// tunnel is carried over and what the server of the configuration offers.
/// </summary>
internal sealed record TunnelOptions(IReadOnlyList<IPAddress> LocalResolvers, int RouteTtlSeconds, ConfigTransport? Transport = null, string DnsTransport = AmneziaGeo.Ipc.DnsTransports.Auto, ServerOffer? Offer = null, ConfigDns? Dns = null, ResolvedTransportProxy? Proxy = null, bool ProxyChosen = false)
{
    /// <summary>
    /// Idle window a route survives while the library names none.
    /// </summary>
    public const int DefaultRouteTtlSeconds = 300;

    public bool DnsLocked { get; init; }

    /// <summary>
    /// What a connection runs under while the library holds no preferences.
    /// </summary>
    public static TunnelOptions Default { get; } = new([], DefaultRouteTtlSeconds);

    /// <summary>
    /// Reads the resolver list stored for a configuration.
    /// </summary>
    public static TunnelOptions Read(string? resolvers, int routeTtlSeconds, ConfigTransport? transport = null, string? dnsTransport = null)
    {
        var servers = new List<IPAddress>();
        foreach (var entry in (resolvers ?? string.Empty).Split([',', ';', ' '], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            if (IPAddress.TryParse(entry, out var address) && address.AddressFamily == AddressFamily.InterNetwork)
            {
                servers.Add(address);
            }
        }

        return new TunnelOptions(servers, routeTtlSeconds, transport, AmneziaGeo.Ipc.DnsTransports.Of(dnsTransport));
    }
}
