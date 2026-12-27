using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

public static partial class XrayRoutingBuilder
{
    private static void ConfigureProfileDns(
        XrayRoutingInput plan,
        JsonObject config,
        JsonArray rules,
        HashSet<string> tags,
        string proxy,
        string direct)
    {
        if (plan.DnsOptions is not { UseProfileDns: true, UseJsonDns: false } options
            || config["dns"] is not JsonObject dns || dns["servers"] is not JsonArray servers)
        {
            return;
        }

        const string tunnelSource = "ageo-dns-remote";
        const string directSource = "ageo-dns-direct";
        var outbounds = config["outbounds"]!.AsArray();
        var remoteHost = ResolverHost(options.RemoteDns);
        var useDirect = options.DirectDns.Length > 0 && plan.Direct.Domains.Count > 0;
        var directHost = useDirect ? ResolverHost(options.DirectDns) : null;
        var bootstrap = options.BootstrapDns.Length > 0;
        var matched = new JsonArray();
        if (bootstrap && remoteHost is not null)
        {
            matched.Add($"full:{remoteHost}");
            proxy = ResolverOutbound(outbounds, tags, "ageo-dns-proxy", proxy);
        }

        dns["tag"] = tunnelSource;
        var tunnelSourceRoute = DnsRoute(tunnelSource, proxy);
        rules.Insert(1, tunnelSourceRoute);
        if (directHost is not null)
        {
            if (directHost != remoteHost || !bootstrap)
            {
                matched.Add($"full:{directHost}");
            }

            direct = ResolverOutbound(outbounds, tags, "ageo-dns-freedom");
        }

        if (useDirect)
        {
            var domains = new JsonArray();
            foreach (var entry in plan.Direct.Domains)
            {
                var value = Domain(entry);
                domains.Add(value);
            }

            var resolver = ScopedResolver(options.DirectDns, directSource, domains);
            servers.Insert(0, resolver);
        }

        if (matched.Count > 0)
        {
            var address = bootstrap ? options.BootstrapDns : options.RemoteDns;
            var source = bootstrap ? directSource : tunnelSource;
            var resolver = ScopedResolver(address, source, matched);
            servers.Insert(0, resolver);
        }

        if (useDirect || matched.Count > 0)
        {
            dns["disableFallbackIfMatch"] = true;
            var directSourceRoute = DnsRoute(directSource, direct);
            rules.Insert(1, directSourceRoute);
        }
    }

    private static string ResolverOutbound(
        JsonArray outbounds,
        HashSet<string> tags,
        string name,
        string? proxy = null)
    {
        var tag = ReserveTag(tags, name);
        var socket = new JsonObject { ["domainStrategy"] = "ForceIP" };
        if (proxy is not null)
        {
            socket["dialerProxy"] = proxy;
        }

        var outbound = new JsonObject
        {
            ["tag"] = tag,
            ["protocol"] = "freedom",
            ["streamSettings"] = new JsonObject { ["sockopt"] = socket },
        };
        outbounds.Add(outbound);
        return tag;
    }

    private static string? ResolverHost(string value) =>
        Uri.TryCreate(value, UriKind.Absolute, out var resolver) && resolver.HostNameType == UriHostNameType.Dns
            ? resolver.IdnHost : null;

    private static JsonObject ScopedResolver(string address, string source, JsonArray domains) => new()
    {
        ["address"] = address,
        ["tag"] = source,
        ["domains"] = domains,
        ["skipFallback"] = true,
        ["finalQuery"] = true,
    };

    private static JsonObject DnsRoute(string source, string destination) => new()
    {
        ["type"] = "field",
        ["inboundTag"] = new JsonArray(source),
        ["outboundTag"] = destination,
    };
}
