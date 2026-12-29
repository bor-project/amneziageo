using System.Net;
using System.Net.Sockets;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

/// <summary>
/// Выбирает маршруты и служебные адреса одного подключения.
/// </summary>
public sealed record ServerRoutePlan(
    bool UseRoutes,
    string[] Addresses,
    string[] Resolvers,
    string[] Pools)
{
    // Исключает встроенные AllowedIPs из рабочего конфига AWG при выборе локальных правил.
    private static ServerRoutePlan LocalAwg { get; } = new(false, [], [], []);

    [JsonIgnore]
    public bool FakeDns => Pools.Length > 0;

    [JsonIgnore]
    public IReadOnlyList<string> Services => [.. Resolvers.Select(Prefix), .. Pools];

    public static string? Revision(OfferedRoutes? routes) =>
        routes is null ? null : $"{routes.State}:{routes.Revision}:{routes.Updated.UtcTicks}";

    public static bool SupportsFakeDns(OfferedRoutes? routes) =>
        routes is { State: "ready", FakeDns: true, Pools.Length: > 0 } && VpnDns.HasV4(routes.Dns);

    public static ServerRoutePlan? Resolve(
        ServerOffer? offer,
        ConfigTransport? transport,
        bool xray,
        bool ownsResolver = true,
        bool dnsLocked = false)
    {
        var local = offer?.PresetsOnly == true || ConfigRouting.Allowed(transport);
        var options = xray ? transport?.XrayTun ?? XrayTunOptions.Default : null;
        var selected = Select(offer?.Routes, local, options, ownsResolver, dnsLocked);
        return selected is null && !xray && offer?.Routes is not null ? LocalAwg : selected;
    }

    public static ServerRoutePlan? Select(
        OfferedRoutes? routes,
        bool local,
        XrayTunOptions? xray,
        bool ownsResolver = true,
        bool dnsLocked = false)
    {
        if (routes is null or { State: "removed" })
        {
            return null;
        }

        if (routes.State != "ready")
        {
            throw new InvalidOperationException(OfferedRoutes.Unavailable);
        }

        var requested = xray?.FakeDns == XrayFakeDnsMode.Server;
        var automatic = !local && xray is not { FakeDns: XrayFakeDnsMode.Client } and not { FakeDnsDisabled: true };
        var serverFake = ownsResolver && !dnsLocked && SupportsFakeDns(routes) && (requested || automatic);
        if (local && !serverFake)
        {
            return null;
        }

        var dns = ownsResolver && !dnsLocked && (!routes.FakeDns || serverFake)
            ? routes.Dns.Where(IsV4).ToArray() : [];
        var pools = serverFake ? routes.Pools.Select(Prefix).ToArray() : [];
        var reserved = routes.Pools.Concat(routes.Dns).Select(Prefix).ToHashSet(StringComparer.Ordinal);
        var addresses = local ? [] : routes.Addresses.Select(Prefix)
            .Where(prefix => !reserved.Contains(prefix))
            .Concat(dns.Select(Prefix)).Concat(pools)
            .Distinct(StringComparer.Ordinal).ToArray();
        return new ServerRoutePlan(!local, addresses, dns, pools);
    }

    public ConfigDns? ApplyDns(ConfigDns? current)
    {
        if (Resolvers.Length == 0)
        {
            return current;
        }

        var servers = string.Join(", ", Resolvers);
        var preference = current ?? new ConfigDns(string.Empty, string.Empty);
        return preference with { VpnMode = VpnDnsMode.Own, VpnServers = servers };
    }

    public XrayTunOptions ApplyXray(XrayTunOptions? settings)
    {
        var options = settings ?? XrayTunOptions.Default;
        if (Resolvers.Length == 0)
        {
            return options;
        }

        return options with
        {
            UseJsonDns = false,
            UseProfileDns = true,
            RemoteDns = Resolvers[0],
            FakeDns = FakeDns ? XrayFakeDnsMode.Server : options.FakeDns,
        };
    }

    private static bool IsV4(string address) =>
        IPAddress.TryParse(address, out var ip) && ip.AddressFamily == AddressFamily.InterNetwork;

    private static string Prefix(string address) =>
        address.Contains('/') ? address : address.Contains(':') ? $"{address}/128" : $"{address}/32";
}
