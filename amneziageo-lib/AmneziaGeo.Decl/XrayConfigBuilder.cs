using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

public sealed record XrayTunInput(
    string Name,
    string Description,
    int Mtu,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string>? SystemRoutes = null,
    string? OutboundInterface = null)
{
    public IReadOnlyList<int>? TlsProbePorts { get; init; }
}

public sealed record XrayDnsInput(
    int Port,
    string DefaultResolver,
    string? FakePool = null,
    JsonObject? Hosts = null,
    string? TunAddress = null);

public static class XrayConfigBuilder
{
    public static string BuildProfile(
        XrayTunInput tunnel,
        XrayClientProfile profile,
        IReadOnlyDictionary<Uri, string> addresses,
        XrayTunOptions options,
        XrayDnsInput? dns)
    {
        if (profile.Json is { } config)
        {
            return BuildImported(tunnel, config, addresses, options, dns);
        }

        var outbound = profile.Outbound(addresses);
        return Build(tunnel, outbound, options, dns);
    }

    public static string Build(
        XrayTunInput tunnel,
        JsonObject outbound,
        XrayTunOptions? options = null,
        XrayDnsInput? dns = null)
    {
        var outboundCopy = outbound.DeepClone();
        var config = new JsonObject { ["outbounds"] = new JsonArray(outboundCopy) };
        return BuildCore(tunnel, config, options, dns, null);
    }

    public static string BuildImported(
        XrayTunInput tunnel,
        XrayJsonConfig profile,
        IReadOnlyDictionary<Uri, string>? addresses = null,
        XrayTunOptions? options = null,
        XrayDnsInput? dns = null)
    {
        var config = profile.CreateRuntime(addresses, "tun");
        var sniffing = profile.TunSniffing();
        return BuildCore(tunnel, config, options, dns, sniffing);
    }

    private static string BuildCore(
        XrayTunInput tunnel,
        JsonObject config,
        XrayTunOptions? options,
        XrayDnsInput? dns,
        JsonObject? importedSniffing)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(tunnel.Name);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(tunnel.Mtu);
        var addresses = Entries(tunnel.Addresses);
        var settings = new JsonObject
        {
            ["name"] = tunnel.Name,
            ["desc"] = tunnel.Description,
            ["mtu"] = tunnel.Mtu,
            ["gateway"] = addresses,
        };
        if (tunnel.SystemRoutes is { Count: > 0 } routes)
        {
            settings["autoSystemRoutingTable"] = Entries(routes);
        }

        if (tunnel.OutboundInterface is not null)
        {
            settings["autoOutboundsInterface"] = tunnel.OutboundInterface;
        }

        var inbound = new JsonObject
        {
            ["protocol"] = "tun",
            ["tag"] = "tun",
            ["settings"] = settings,
        };
        var inbounds = new JsonArray(inbound);
        var outbounds = config["outbounds"]!.AsArray();
        config["log"] = new JsonObject { ["loglevel"] = "warning" };
        config["inbounds"] = inbounds;
        inbound["sniffing"] = importedSniffing;

        if (options is not null)
        {
            var custom = options.Document;
            var clientFake = options.FakeDns == XrayFakeDnsMode.Client && dns?.FakePool is not null;
            ApplySniffing(inbound, custom, options, clientFake);
            if (dns is not null)
            {
                AddResolver(config, inbounds, outbounds, custom, options, dns);
            }
        }

        if (tunnel.TlsProbePorts is { } ports)
        {
            AddTlsProbes(config, inbounds, outbounds, ports);
        }

        return config.ToJsonString();
    }

    private static void AddTlsProbes(
        JsonObject config,
        JsonArray inbounds,
        JsonArray outbounds,
        IReadOnlyList<int> ports)
    {
        var targets = XrayTlsProbe.Targets;
        if (ports.Count != targets.Count || ports.Any(port => port is <= 0 or > 65_535))
        {
            throw new ArgumentException("Allocate a local port for each Xray TLS check.", nameof(ports));
        }

        var primary = XrayJsonConfig.PrimaryDialOutbound(outbounds);
        if (primary is null)
        {
            return;
        }

        var tag = primary["tag"]?.GetValue<string>();
        if (string.IsNullOrEmpty(tag))
        {
            var used = outbounds.OfType<JsonObject>()
                .Select(outbound => outbound["tag"]?.GetValue<string>())
                .OfType<string>()
                .ToHashSet(StringComparer.Ordinal);
            tag = XrayRoutingBuilder.ReserveTag(used, "ageo-tls-proxy");
            primary["tag"] = tag;
        }

        var inboundTags = new JsonArray();
        for (var index = 0; index < targets.Count; index++)
        {
            var inboundTag = $"ageo-tls-check-{index}";
            inboundTags.Add(inboundTag);
            inbounds.Add(new JsonObject
            {
                ["tag"] = inboundTag,
                ["listen"] = "127.0.0.1",
                ["port"] = ports[index],
                ["protocol"] = "tunnel",
                ["settings"] = new JsonObject
                {
                    ["address"] = targets[index].Address,
                    ["port"] = XrayTlsProbe.Port,
                    ["network"] = "tcp",
                },
            });
        }

        var rule = new JsonObject
        {
            ["type"] = "field",
            ["inboundTag"] = inboundTags,
            ["outboundTag"] = tag,
        };
        var routing = config["routing"] as JsonObject ?? new JsonObject();
        var rules = routing["rules"] as JsonArray ?? new JsonArray();
        rules.Insert(0, rule);
        routing["rules"] = rules;
        config["routing"] = routing;
    }

    private static void ApplySniffing(JsonObject inbound, JsonObject custom, XrayTunOptions options, bool fake)
    {
        var selected = custom["sniffing"] as JsonObject ?? inbound["sniffing"] as JsonObject;
        if (selected is null && options.Sniffing == XraySniffingMode.Default && !fake)
        {
            return;
        }

        var settings = selected?.DeepClone().AsObject() ?? new JsonObject
        {
            ["enabled"] = options.Sniffing == XraySniffingMode.On,
            ["destOverride"] = new JsonArray("http", "tls", "quic"),
            ["routeOnly"] = true,
        };
        if (options.Sniffing != XraySniffingMode.Default)
        {
            settings["enabled"] = options.Sniffing == XraySniffingMode.On;
        }

        if (options.FakeDns == XrayFakeDnsMode.Server)
        {
            settings["routeOnly"] = true;
            if (settings["destOverride"] is JsonArray overrides)
            {
                for (var index = overrides.Count - 1; index >= 0; index--)
                {
                    if (overrides[index] is JsonValue item && item.TryGetValue<string>(out var value)
                        && value is "fakedns" or "fakedns+others")
                    {
                        overrides.RemoveAt(index);
                    }
                }
            }
        }

        if (fake)
        {
            var protocols = settings["destOverride"] as JsonArray ?? new JsonArray();
            if (settings["enabled"]?.GetValue<bool>() != true)
            {
                protocols.Clear();
            }

            if (!protocols.Any(node => node?.GetValue<string>() == "fakedns"))
            {
                protocols.Add("fakedns");
            }

            settings["enabled"] = true;
            settings["metadataOnly"] = protocols.Count == 1;
            settings["destOverride"] = protocols.Parent is null ? protocols : protocols.DeepClone();
        }

        inbound["sniffing"] = settings;
    }

    private static void AddResolver(
        JsonObject config,
        JsonArray inbounds,
        JsonArray outbounds,
        JsonObject custom,
        XrayTunOptions options,
        XrayDnsInput input)
    {
        var resolver = options.UseJsonDns ? custom["dns"]?.DeepClone().AsObject() : null;
        if (!options.UseProfileDns && !options.UseJsonDns && config["dns"] is JsonObject imported
            && imported["servers"] is JsonArray { Count: > 0 })
        {
            resolver = imported.DeepClone().AsObject();
        }

        var address = options.UseProfileDns ? options.RemoteDns : input.DefaultResolver;
        resolver ??= new JsonObject { ["servers"] = new JsonArray(address) };
        if (input.Hosts is { Count: > 0 } hosts)
        {
            resolver["hosts"] = hosts.DeepClone();
        }

        if (options.FakeDns == XrayFakeDnsMode.Server)
        {
            resolver["queryStrategy"] = "UseIPv4";
        }
        else if (options.FakeDns == XrayFakeDnsMode.Client && input.FakePool is { } pool)
        {
            var servers = resolver["servers"]!.AsArray();
            servers.Insert(0, "fakedns");
            resolver["queryStrategy"] = "UseIPv4";
            config["fakedns"] = new JsonObject { ["ipPool"] = pool, ["poolSize"] = 1023 };
        }

        config["dns"] = resolver;
        if (input.TunAddress is null)
        {
            inbounds.Add(new JsonObject
            {
                ["listen"] = "127.0.0.1",
                ["port"] = input.Port,
                ["tag"] = "ageo-dns-in",
                ["protocol"] = "tunnel",
                ["settings"] = new JsonObject { ["address"] = "127.0.0.1", ["port"] = 53, ["network"] = "tcp" },
            });
        }
        outbounds.Add(new JsonObject
        {
            ["tag"] = "ageo-dns-out",
            ["protocol"] = "dns",
            ["settings"] = new JsonObject(),
        });
        var route = new JsonObject
        {
            ["type"] = "field",
            ["inboundTag"] = new JsonArray("ageo-dns-in"),
            ["outboundTag"] = "ageo-dns-out",
        };
        if (input.TunAddress is { } tunAddress)
        {
            route["inboundTag"] = new JsonArray("tun");
            route["ip"] = new JsonArray(tunAddress);
            route["port"] = "53";
        }

        var routing = config["routing"] as JsonObject ?? new JsonObject();
        var rules = routing["rules"] as JsonArray ?? new JsonArray();
        rules.Insert(0, route);
        routing["rules"] = rules;
        config["routing"] = routing;
    }

    private static JsonArray Entries(IEnumerable<string> entries)
    {
        var values = new JsonArray();
        foreach (var entry in entries)
        {
            values.Add(entry);
        }

        return values;
    }
}
