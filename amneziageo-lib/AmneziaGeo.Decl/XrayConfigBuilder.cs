using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

public sealed record XrayTunInput(
    string Name,
    string Description,
    int Mtu,
    IReadOnlyList<string> Addresses,
    IReadOnlyList<string>? SystemRoutes = null,
    string? OutboundInterface = null);

public static class XrayConfigBuilder
{
    public static string Build(XrayTunInput tunnel, JsonObject outbound)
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
        var outboundCopy = outbound.DeepClone();
        var outbounds = new JsonArray(outboundCopy);
        var log = new JsonObject { ["loglevel"] = "warning" };
        var config = new JsonObject
        {
            ["log"] = log,
            ["inbounds"] = inbounds,
            ["outbounds"] = outbounds,
        };
        return config.ToJsonString();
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
