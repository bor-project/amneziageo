using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

internal static class XrayDownload
{
    internal static bool TryRead(
        JsonObject outbound,
        out Uri? address,
        out JsonObject? settings)
    {
        address = null;
        settings = null;
        if (outbound["streamSettings"] is not JsonObject stream)
        {
            return true;
        }

        var transport = stream["xhttpSettings"] as JsonObject ?? stream["splithttpSettings"] as JsonObject;
        if (transport is null)
        {
            return true;
        }

        var channel = transport["extra"] as JsonObject ?? transport;
        if (!channel.TryGetPropertyValue("downloadSettings", out var item))
        {
            return true;
        }

        if (item is not JsonObject download || Text(transport, "mode") == "stream-one"
            || Text(download, "network") is not ("xhttp" or "splithttp")
            || Text(download, "address") is not { } host || !XrayLinkCodec.ValidHost(host)
            || download["port"] is not JsonValue value || !value.TryGetValue<int>(out var port)
            || port is < 1 or > 65535 || NestedDownload(download))
        {
            return false;
        }

        var tls = download.ContainsKey("tlsSettings");
        var reality = download.ContainsKey("realitySettings");
        var valid = Text(download, "security") switch
        {
            null or "" or "none" => !tls && !reality,
            "tls" => !reality && (!tls || download["tlsSettings"] is JsonObject),
            "reality" => !tls && download["realitySettings"] is JsonObject options
                && options.ContainsKey("password") != options.ContainsKey("publicKey"),
            _ => false,
        };
        if (!valid)
        {
            return false;
        }

        address = new UriBuilder("tcp", host, port).Uri;
        settings = download;
        return true;
    }

    internal static void Resolve(
        JsonObject outbound,
        IReadOnlyDictionary<Uri, string>? addresses)
    {
        if (addresses is null || !TryRead(outbound, out var address, out var settings)
            || address is null || settings is null || !addresses.TryGetValue(address, out var host))
        {
            return;
        }

        if (Text(settings, "security") == "tls")
        {
            settings["tlsSettings"] ??= new JsonObject();
            settings["tlsSettings"]!["serverName"] ??= address.IdnHost;
        }

        settings["address"] = host;
    }

    private static bool NestedDownload(JsonNode node)
    {
        return node switch
        {
            JsonObject obj => obj.Any(field => field.Key.Equals("downloadSettings", StringComparison.OrdinalIgnoreCase)
                || field.Value is { } child && NestedDownload(child)),
            JsonArray array => array.Any(child => child is not null && NestedDownload(child)),
            _ => false,
        };
    }

    private static string? Text(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) ? text : null;
}
