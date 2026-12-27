using AmneziaGeo.Decl;

namespace AmneziaGeo.Android.Engine;

internal static class AndroidXrayConfiguration
{
    public const string DnsAddress = "198.19.0.2";
    public const string DefaultResolver = "1.1.1.1";

    public static IReadOnlyList<string> Addresses(bool ipv6) =>
        ipv6 ? ["198.19.0.1/32", "fd6f:fc4b:d976::1/128"] : ["198.19.0.1/32"];

    public static string Build(
        VpnRequest request,
        XrayClientProfile profile,
        IReadOnlyDictionary<Uri, string> endpoints,
        GeoRoutingPlan plan,
        IReadOnlyList<string> localSubnets)
    {
        var addresses = Addresses(request.Ipv6);
        var input = new XrayTunInput("ageo", "AmneziaGeo Android", request.Mtu, addresses);
        var options = request.XrayOptions ?? XrayTunOptions.Default;
        if (options.Sniffing == XraySniffingMode.Default && plan.HasDomains)
        {
            options = options with { Sniffing = XraySniffingMode.On };
        }

        var resolver = request.VpnDns?.FirstOrDefault() ?? DefaultResolver;
        var fakePool = options.FakeDns == XrayFakeDnsMode.Client ? "198.18.0.0/16" : null;
        var dns = new XrayDnsInput(53, resolver, fakePool, TunAddress: DnsAddress);
        var json = Serialize(profile, endpoints, input, options, dns);
        var proxy = new XrayRoutingBucket(plan.ProxyRoutes, plan.ProxyDomains, plan.TunnelApps);
        var direct = new XrayRoutingBucket([.. plan.DirectRoutes, .. localSubnets], plan.DirectDomains, plan.DirectApps);
        var block = new XrayRoutingBucket(plan.BlockRoutes, plan.BlockDomains);
        var routing = new XrayRoutingInput(proxy, direct, block, plan.FullTunnel, plan.AllUdp)
        {
            BlockedTraffic = plan.BlockedTraffic,
            DnsOptions = options,
        };
        return XrayRoutingBuilder.Build(json, routing);
    }

    private static string Serialize(
        XrayClientProfile profile,
        IReadOnlyDictionary<Uri, string> endpoints,
        XrayTunInput input,
        XrayTunOptions options,
        XrayDnsInput dns)
    {
        if (profile.Json is { } config)
        {
            return XrayConfigBuilder.BuildImported(input, config, endpoints, options, dns);
        }

        var server = endpoints[profile.Endpoint];
        var outbound = profile.Outbound(server);
        return XrayConfigBuilder.Build(input, outbound, options, dns);
    }
}
