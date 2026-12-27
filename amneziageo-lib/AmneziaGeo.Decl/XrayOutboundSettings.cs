using System.Collections.Specialized;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

internal static class XrayOutboundSettings
{
    private delegate JsonObject? BuildSettings(string credential, NameValueCollection query);

    internal static JsonObject? Build(Uri endpoint, NameValueCollection query)
    {
        var credential = XrayLinkCodec.Credential(endpoint);
        if (credential is null)
        {
            return null;
        }

        var create = Select(endpoint.Scheme);
        var settings = create?.Invoke(credential, query);
        if (settings is null)
        {
            return null;
        }

        settings["port"] = endpoint.Port;
        return settings;
    }

    private static BuildSettings? Select(string scheme) => scheme switch
    {
        "vless" => Vless,
        "vmess" => Vmess,
        "trojan" => Trojan,
        _ => null,
    };

    private static JsonObject Vless(string id, NameValueCollection query)
    {
        var settings = new JsonObject { ["id"] = id, ["encryption"] = query["encryption"] ?? "none" };
        if (query["flow"] is { Length: > 0 } flow)
        {
            settings["flow"] = flow;
        }

        return settings;
    }

    private static JsonObject? Vmess(string id, NameValueCollection query)
    {
        if (query["aid"] is not (null or "" or "0"))
        {
            return null;
        }

        var cipher = query["scy"] is { Length: > 0 } security ? security : "auto";
        return new JsonObject { ["id"] = id, ["security"] = cipher };
    }

    private static JsonObject Trojan(string password, NameValueCollection query)
    {
        return new JsonObject { ["password"] = password };
    }
}
