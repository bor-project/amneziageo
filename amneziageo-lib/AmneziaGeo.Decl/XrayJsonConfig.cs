using System.Text.Json;
using System.Text.Json.Nodes;

namespace AmneziaGeo.Decl;

public sealed class XrayJsonConfig
{
    private const int MaxLength = 256 * 1024;
    private static readonly JsonDocumentOptions _readOptions = new()
    {
        AllowTrailingCommas = true,
        CommentHandling = JsonCommentHandling.Skip,
        MaxDepth = 48,
    };
    private static readonly HashSet<string> _fileSettings = new(StringComparer.OrdinalIgnoreCase)
    {
        "certificateFile", "keyFile", "echConfigListFile", "publicKeyFile", "privateKeyFile", "authFile",
        "sendThrough", "interface", "masterKeyLog", XrayLinkCodec.Hello,
    };
    private static readonly string[] _runtimeSections = ["dns", "routing", "policy", "stats", "observatory", "burstObservatory"];
    private readonly JsonObject _document;

    /// <summary>
    /// ctor
    /// </summary>
    private XrayJsonConfig(JsonObject document, IReadOnlyList<Uri> servers)
    {
        _document = document;
        Servers = servers;
    }

    public IReadOnlyList<Uri> Servers { get; }
    public string Name => Text(_document, "remarks") ?? Text(_document, "name") ?? Servers[0].Host;
    public bool HasDns => _document["dns"]?["servers"] is JsonArray resolvers
        && resolvers.Any(resolver => !IsLocalResolver(resolver));
    public (string Protocol, string Transport, string Security) PrimaryOutbound
    {
        get
        {
            var outbounds = _document["outbounds"]!.AsArray();
            var (_, _, outbound) = Connections(outbounds).First();
            return DescribeOutbound(outbound);
        }
    }

    public string SubscriptionIdentity()
    {
        var outbounds = _document["outbounds"]!.AsArray();
        var nodes = Connections(outbounds).Select(entry =>
        {
            var (protocol, transport, _) = DescribeOutbound(entry.Outbound);
            var settings = entry.Settings;
            return new
            {
                protocol,
                transport,
                entry.Uri.Authority,
                Id = settings["id"],
                User = settings["user"],
                Password = settings["password"],
                Users = settings["users"],
                PublicKey = settings["publicKey"],
            };
        }).ToArray();
        var bytes = JsonSerializer.SerializeToUtf8Bytes(nodes);
        return SubscriptionCodec.Digest(bytes);
    }

    internal static (string Protocol, string Transport, string Security) DescribeOutbound(JsonObject outbound)
    {
        var stream = outbound["streamSettings"] as JsonObject;
        var protocol = Text(outbound, "protocol") ?? "xray";
        var transport = stream is null ? "raw" : Text(stream, "network") ?? "raw";
        var security = stream is null ? "none" : Text(stream, "security") ?? "none";
        return (protocol, transport, security);
    }

    public static bool Recognizes(string? text) => ReadDocument(text) is not null;

    public static XrayJsonConfig? Read(string? text)
    {
        var document = ReadDocument(text);
        if (document is null)
        {
            return null;
        }

        try
        {
            var outbounds = document["outbounds"]!.AsArray();
            if (outbounds.Count is 0 or > 32 || outbounds.Any(item => item is not JsonObject) || HasExternalSettings(outbounds)
                || _runtimeSections.Any(name => document[name] is { } section && (section is not JsonObject || HasExternalSettings(section))))
            {
                return null;
            }

            var servers = Connections(outbounds).Select(item => item.Uri).ToList();
            if (servers.Count == 0)
            {
                return null;
            }

            foreach (var outbound in outbounds.OfType<JsonObject>())
            {
                if (!XrayDownload.TryRead(outbound, out var download, out _))
                {
                    return null;
                }

                if (download is not null)
                {
                    servers.Add(download);
                }
            }

            var destinations = servers.Distinct().ToArray();
            if (destinations.Length is 0 or > 32)
            {
                return null;
            }

            return new XrayJsonConfig(document, destinations);
        }
        catch (ArgumentException)
        {
            return null;
        }
    }

    public JsonObject CreateRuntime(IReadOnlyDictionary<Uri, string>? addresses, string tunTag)
    {
        var result = new JsonObject();
        foreach (var name in _runtimeSections)
        {
            if (_document[name] is { } section)
            {
                result[name] = section.DeepClone();
            }
        }

        var outbounds = _document["outbounds"]!.DeepClone().AsArray();
        foreach (var outbound in outbounds.OfType<JsonObject>())
        {
            XrayLegacyOutbound.Normalize(outbound);
        }

        foreach (var (uri, settings, outbound) in Connections(outbounds))
        {
            if (addresses is not null && addresses.TryGetValue(uri, out var address))
            {
                if (outbound["streamSettings"]?["tlsSettings"] is JsonObject tls && Text(tls, "serverName") is null)
                {
                    tls["serverName"] = uri.IdnHost;
                }

                if (settings.ContainsKey("endpoint"))
                {
                    var host = address.Contains(':') ? $"[{address}]" : address;
                    settings["endpoint"] = $"{host}:{uri.Port}";
                }
                else
                {
                    settings["address"] = address;
                }
            }
        }

        foreach (var outbound in outbounds.OfType<JsonObject>())
        {
            XrayDownload.Resolve(outbound, addresses);
        }

        result["outbounds"] = outbounds;
        RewriteInboundTags(result["routing"] as JsonObject, tunTag);
        if (result["dns"]?["servers"] is JsonArray resolvers)
        {
            foreach (var resolver in resolvers.Where(IsLocalResolver).ToArray())
            {
                resolvers.Remove(resolver);
            }

            if (resolvers.Count == 0)
            {
                result.Remove("dns");
            }
        }

        return result;
    }

    internal JsonObject? TunSniffing()
    {
        if (_document["inbounds"] is not JsonArray inbounds)
        {
            return null;
        }

        var source = inbounds.OfType<JsonObject>().FirstOrDefault(item => Text(item, "protocol") == "tun")
            ?? inbounds.OfType<JsonObject>().FirstOrDefault();
        return source?["sniffing"]?.DeepClone() as JsonObject;
    }

    private void RewriteInboundTags(JsonObject? routing, string tunTag)
    {
        if (routing?["rules"] is not JsonArray rules || _document["inbounds"] is not JsonArray inbounds)
        {
            return;
        }

        var tags = inbounds.OfType<JsonObject>().Select(item => Text(item, "tag")).OfType<string>().ToHashSet(StringComparer.Ordinal);
        foreach (var rule in rules.OfType<JsonObject>())
        {
            if (rule["inboundTag"] is not JsonArray values)
            {
                continue;
            }

            var rewritten = values.OfType<JsonValue>().Select(value => value.TryGetValue<string>(out var tag) ? tag : null).OfType<string>()
                .Select(tag => tags.Contains(tag) ? tunTag : tag).Distinct(StringComparer.Ordinal);
            var replacement = new JsonArray();
            foreach (var tag in rewritten)
            {
                replacement.Add(tag);
            }

            rule["inboundTag"] = replacement;
        }
    }

    private static bool IsLocalResolver(JsonNode? item) =>
        item is JsonValue value && value.TryGetValue<string>(out var name) && name is "fakedns" or "localhost"
        || item is JsonObject resolver && Text(resolver, "address") is "fakedns" or "localhost";

    private static JsonObject? ReadDocument(string? text)
    {
        var value = text?.Trim('﻿', ' ', '\r', '\n', '\t');
        if (value is not { Length: > 0 and <= MaxLength } || value[0] != '{')
        {
            return null;
        }

        try
        {
            var root = JsonNode.Parse(value, documentOptions: _readOptions) as JsonObject;
            return root?["outbounds"] is JsonArray ? root : null;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    internal static bool HasExternalSettings(JsonNode node)
    {
        return node switch
        {
            JsonObject obj => obj.Any(field => _fileSettings.Contains(field.Key)
                || field.Value is { } value && HasExternalSettings(value)),
            JsonArray array => array.Any(value => value is not null && HasExternalSettings(value)),
            JsonValue value => value.TryGetValue<string>(out var text) && text.StartsWith("ext:", StringComparison.OrdinalIgnoreCase),
            _ => false,
        };
    }

    internal static JsonObject? PrimaryDialOutbound(JsonArray outbounds)
    {
        var connection = Connections(outbounds).FirstOrDefault(entry =>
            Text(entry.Outbound, "protocol") is not (null or "freedom" or "blackhole" or "dns" or "loopback"));
        return connection.Outbound;
    }

    private static IEnumerable<(Uri Uri, JsonObject Settings, JsonObject Outbound)> Connections(JsonArray outbounds)
    {
        foreach (var outbound in outbounds.OfType<JsonObject>())
        {
            if (outbound["settings"] is not JsonObject settings)
            {
                continue;
            }

            foreach (var item in Endpoints(settings))
            {
                var server = Text(item, "endpoint");
                if (server is not null && Uri.TryCreate($"tcp://{server}", UriKind.Absolute, out var endpoint)
                    && endpoint.Port is > 0 and <= 65535 && endpoint.UserInfo.Length == 0 && endpoint.AbsolutePath == "/")
                {
                    yield return (endpoint, item, outbound);
                    continue;
                }

                var host = Text(item, "address");
                if (host is null || item["port"] is not JsonValue value || !value.TryGetValue<int>(out var port)
                    || port is <= 0 or > 65535 || Uri.CheckHostName(host.Trim('[', ']')) == UriHostNameType.Unknown)
                {
                    continue;
                }

                var uri = new UriBuilder("tcp", host, port).Uri;
                yield return (uri, item, outbound);
            }
        }
    }

    private static IEnumerable<JsonObject> Endpoints(JsonObject settings)
    {
        yield return settings;
        foreach (var key in new[] { "vnext", "servers", "peers" })
        {
            if (settings[key] is not JsonArray list)
            {
                continue;
            }

            foreach (var item in list.OfType<JsonObject>())
            {
                yield return item;
            }
        }
    }

    private static string? Text(JsonObject obj, string name) =>
        obj[name] is JsonValue value && value.TryGetValue<string>(out var text) && !string.IsNullOrWhiteSpace(text) ? text : null;
}
