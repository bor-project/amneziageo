using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

public sealed record XrayRoutingBucket(
    IReadOnlyList<string> Ranges,
    IReadOnlyList<GeoDomain> Domains,
    IReadOnlyList<string>? Applications = null);

public sealed record XrayRoutingInput(
    XrayRoutingBucket Proxy,
    XrayRoutingBucket Direct,
    XrayRoutingBucket Block,
    bool FullTunnel,
    bool AllUdp,
    XrayRouteProbe? Probe = null)
{
    public IReadOnlyList<TrafficFilter> BlockedTraffic { get; init; } = [];
    public XrayTunOptions? DnsOptions { get; init; }
    public ServerRoutePlan? ServerPlan { get; init; }
}

public sealed record XrayRouteProbe(string Source, string Target, int Port)
{
    public IReadOnlyList<string> Alternatives { get; init; } = [];
}

public static partial class XrayRoutingBuilder
{
    public static string Build(string json, XrayRoutingInput plan)
    {
        var config = JsonNode.Parse(json)!.AsObject();
        var outbounds = config["outbounds"]!.AsArray();
        var primary = outbounds[0]!.AsObject();
        var tags = outbounds.OfType<JsonObject>()
            .Select(outbound => outbound["tag"]?.GetValue<string>()).OfType<string>()
            .ToHashSet(StringComparer.Ordinal);
        var proxy = primary["tag"]?.GetValue<string>();
        if (string.IsNullOrEmpty(proxy))
        {
            proxy = ReserveTag(tags, "ageo-proxy");
            primary["tag"] = proxy;
        }

        var direct = ReserveTag(tags, "ageo-direct");
        var block = ReserveTag(tags, "ageo-block");
        outbounds.Add(new JsonObject { ["tag"] = direct, ["protocol"] = "freedom" });
        outbounds.Add(new JsonObject { ["tag"] = block, ["protocol"] = "blackhole" });
        var routing = config["routing"] as JsonObject ?? new JsonObject();
        var rules = routing["rules"] as JsonArray ?? new JsonArray();
        var position = rules.Count > 0 && rules[0]?["outboundTag"]?.GetValue<string>() == "ageo-dns-out" ? 1 : 0;

        if (plan.Probe is { } probe)
        {
            var target = new JsonArray(probe.Target);
            foreach (var alternative in probe.Alternatives)
            {
                target.Add(alternative);
            }
            var rule = Rule("ip", target, proxy);
            rule["source"] = new JsonArray(probe.Source);
            rule["network"] = "tcp";
            rule["port"] = probe.Port;
            rules.Insert(position++, rule);
        }

        foreach (var filter in plan.BlockedTraffic)
        {
            var rule = BlockTraffic(filter, block);
            if (rule is not null)
            {
                rules.Insert(position++, rule);
            }
        }

        Add("ip", plan.Block.Ranges, block);
        Add("domain", plan.Block.Domains.Select(Domain), block);
        if (plan.ServerPlan is { } server)
        {
            var services = server.Services;
            Add("ip", services, proxy);
        }

        Add("ip", plan.Direct.Ranges, direct);
        Add("domain", plan.Direct.Domains.Select(Domain), direct);
        Add("process", ProcessNames(plan.Direct.Applications), direct);
        Add("ip", plan.Proxy.Ranges, proxy);
        Add("domain", plan.Proxy.Domains.Select(Domain), proxy);
        Add("process", ProcessNames(plan.Proxy.Applications), proxy);
        if (plan.ServerPlan is { UseRoutes: true })
        {
            var networks = JsonValue.Create("tcp,udp");
            var fallback = Rule("network", networks, direct);
            rules.Insert(position, fallback);
        }
        else if (!plan.FullTunnel)
        {
            if (plan.AllUdp)
            {
                rules.Add(Rule("network", JsonValue.Create("udp"), proxy));
            }

            rules.Add(Rule("network", JsonValue.Create("tcp,udp"), direct));
        }

        if (rules.Count > 0 && rules[0]?["inboundTag"] is JsonArray { Count: 1 } sources
            && sources[0]?.GetValue<string>() == "tun"
            && rules[0]?["outboundTag"]?.GetValue<string>() == "ageo-dns-out")
        {
            ConfigureProfileDns(plan, config, rules, tags, proxy, direct);
        }

        routing["rules"] = rules;
        config["routing"] = routing;
        return config.ToJsonString();

        void Add(string field, IEnumerable<string>? values, string outbound)
        {
            var entries = new JsonArray();
            foreach (var value in values ?? [])
            {
                entries.Add(value);
            }

            if (entries.Count > 0)
            {
                rules.Insert(position++, Rule(field, entries, outbound));
            }
        }
    }

    private static JsonObject? BlockTraffic(TrafficFilter filter, string outbound)
    {
        var network = filter.Protocol switch
        {
            TrafficProtocol.Tcp => "tcp",
            TrafficProtocol.Udp => "udp",
            _ => "tcp,udp",
        };
        var protocol = JsonValue.Create(network);
        var rule = Rule("network", protocol, outbound);
        if (filter.FromPort != 0)
        {
            rule["port"] = filter.PortText;
        }

        if (filter.Target.StartsWith("cidr:", StringComparison.Ordinal))
        {
            rule["ip"] = new JsonArray(filter.Target[5..]);
        }
        else if (filter.Target.StartsWith("app:", StringComparison.Ordinal))
        {
            var process = ProcessName(filter.Target[4..]);
            if (process is null)
            {
                return null;
            }

            rule["process"] = new JsonArray(process);
        }

        return rule;
    }

    private static IEnumerable<string>? ProcessNames(IReadOnlyList<string>? apps) =>
        apps?.Select(ProcessName).OfType<string>();

    private static string? ProcessName(string token)
    {
        var separator = token.IndexOf('=');
        if (separator < 0)
        {
            return token.Length > 0 ? token : null;
        }

        var value = token[(separator + 1)..].Trim().Replace('\\', '/');
        if (value.Length == 0)
        {
            return null;
        }

        return token[..separator].ToLowerInvariant() switch
        {
            "name" or "path" or "pkg" => value,
            "dir" when value.EndsWith('/') => value,
            "dir" => value + "/",
            _ => null,
        };
    }

    private static JsonObject Rule(string field, JsonNode? values, string outbound) => new()
    {
        ["type"] = "field",
        ["inboundTag"] = new JsonArray("tun"),
        [field] = values,
        ["outboundTag"] = outbound,
    };

    internal static string ReserveTag(HashSet<string> tags, string name)
    {
        var tag = name;
        for (var index = 1; !tags.Add(tag); index++)
        {
            tag = $"{name}-{index}";
        }

        return tag;
    }

    private static string Domain(GeoDomain domain)
    {
        var prefix = domain.Kind switch
        {
            GeoDomainKind.Domain => "domain",
            GeoDomainKind.Full => "full",
            GeoDomainKind.Regex => "regexp",
            _ => "keyword",
        };
        return $"{prefix}:{domain.Value}";
    }
}
