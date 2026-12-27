using System.Text.Json;
using System.Text.Json.Nodes;
using System.Web;

namespace AmneziaGeo.Decl;

public sealed class XrayClientProfile
{
    private readonly JsonObject _outbound;

    /// <summary>
    /// ctor
    /// </summary>
    private XrayClientProfile(Uri endpoint, JsonObject outbound, Uri? download)
    {
        Endpoint = endpoint;
        _outbound = outbound;
        Servers = download is null ? [endpoint] : [endpoint, download];
    }

    public Uri Endpoint { get; }
    public IReadOnlyList<Uri> Servers { get; }
    public XrayJsonConfig? Json { get; }
    public (string Protocol, string Transport, string Security) PrimaryOutbound =>
        Json?.PrimaryOutbound ?? XrayJsonConfig.DescribeOutbound(_outbound);

    /// <summary>
    /// ctor
    /// </summary>
    private XrayClientProfile(XrayJsonConfig config)
    {
        Json = config;
        Servers = config.Servers;
        Endpoint = Servers[0];
        _outbound = new JsonObject();
    }

    public static bool IsConfig(string? text)
    {
        var source = text?.TrimStart();
        return XrayLinkCodec.IsLink(source) || XrayJsonConfig.Recognizes(source);
    }

    public static bool TryEndpoint(string? text, out Uri endpoint)
    {
        if (XrayLinkCodec.TryRead(text?.Trim(), out endpoint))
        {
            return true;
        }

        var document = XrayJsonConfig.Read(text);
        endpoint = document?.Servers[0]!;
        return document is not null;
    }

    public JsonObject Outbound(string address)
    {
        var outbound = (JsonObject)_outbound.DeepClone();
        outbound["settings"]!["address"] = address;
        return outbound;
    }

    internal JsonObject Outbound(IReadOnlyDictionary<Uri, string> addresses)
    {
        var primary = addresses[Endpoint];
        var outbound = Outbound(primary);
        XrayDownload.Resolve(outbound, addresses);
        return outbound;
    }

    public static XrayClientProfile? Read(string? text)
    {
        var link = text?.Trim();
        if (!XrayLinkCodec.TryRead(link, out var endpoint))
        {
            var document = XrayJsonConfig.Read(text);
            return document is null ? null : new XrayClientProfile(document);
        }

        var query = HttpUtility.ParseQueryString(endpoint.Query);
        var network = query["type"]?.ToLowerInvariant() ?? "raw";
        var security = query["security"]?.ToLowerInvariant() ?? "none";
        var stream = new JsonObject
        {
            ["network"] = network,
            ["security"] = security,
        };
        var settings = XrayOutboundSettings.Build(endpoint, query);
        if (settings is null)
        {
            return null;
        }

        var transport = new JsonObject();
        switch (network)
        {
            case "xhttp":
            case "splithttp":
                Copy(transport, "host", "host");
                Copy(transport, "path", "path");
                Copy(transport, "mode", "mode");
                if (query["extra"] is { Length: > 0 } extra)
                {
                    var parameters = XhttpExtra(extra);
                    if (parameters is null)
                    {
                        return null;
                    }

                    transport["extra"] = parameters;
                }

                stream["xhttpSettings"] = transport;
                break;
            case "ws":
            case "websocket":
            case "httpupgrade":
                Copy(transport, "host", "host");
                Copy(transport, "path", "path");
                var transportKey = network == "httpupgrade" ? "httpupgradeSettings" : "wsSettings";
                stream[transportKey] = transport;
                break;
            case "grpc":
                Copy(transport, "serviceName", "serviceName");
                Copy(transport, "authority", "authority");
                transport["multiMode"] = query["mode"] == "multi";
                stream["grpcSettings"] = transport;
                break;
            case "tcp":
            case "raw":
                if (query["headerType"] is "http")
                {
                    var request = new JsonObject();
                    PutValues(request, "path", query["path"]);
                    var headers = new JsonObject();
                    PutValues(headers, "Host", query["host"]);
                    request["headers"] = headers;
                    transport["header"] = new JsonObject { ["type"] = "http", ["request"] = request };
                    stream["rawSettings"] = transport;
                }

                break;
            case "kcp":
            case "mkcp":
                Copy(transport, "seed", "seed");
                if (query["headerType"] is { Length: > 0 } headerType)
                {
                    transport["header"] = new JsonObject { ["type"] = headerType };
                }

                stream["kcpSettings"] = transport;
                break;
            default:
                return null;
        }

        var handshake = new JsonObject();
        Copy(handshake, "sni", "serverName");
        Copy(handshake, "fp", "fingerprint");
        switch (security)
        {
            case "tls":
                handshake["serverName"] ??= endpoint.IdnHost;
                PutValues(handshake, "alpn", query["alpn"]);
                Copy(handshake, "ech", "echConfigList");
                Copy(handshake, "pcs", "pinnedPeerCertSha256");
                Copy(handshake, "vcn", "verifyPeerCertByName");
                stream["tlsSettings"] = handshake;
                break;
            case "reality":
                handshake["fingerprint"] ??= "chrome";
                PutValues(handshake, "alpn", query["alpn"]);
                Copy(handshake, "pbk", "password");
                Copy(handshake, "sid", "shortId");
                Copy(handshake, "spx", "spiderX");
                Copy(handshake, "pqv", "mldsa65Verify");
                stream["realitySettings"] = handshake;
                break;
            case "none":
                break;
            default:
                return null;
        }

        var outbound = new JsonObject
        {
            ["protocol"] = endpoint.Scheme,
            ["settings"] = settings,
            ["streamSettings"] = stream,
        };
        if (!XrayDownload.TryRead(outbound, out var download, out _))
        {
            return null;
        }

        return new XrayClientProfile(endpoint, outbound, download);

        void Copy(JsonObject target, string source, string destination)
        {
            var value = query[source];
            if (!string.IsNullOrEmpty(value))
            {
                target[destination] = value;
            }
        }
    }

    private static void PutValues(JsonObject target, string name, string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
        {
            return;
        }

        var values = new JsonArray();
        foreach (var item in value.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries))
        {
            var node = JsonValue.Create(item) as JsonNode;
            values.Add(node);
        }

        target[name] = values;
    }

    private static JsonObject? XhttpExtra(string text)
    {
        try
        {
            var node = JsonNode.Parse(text);
            if (node is not JsonObject extra || XrayJsonConfig.HasExternalSettings(extra))
            {
                return null;
            }

            return extra;
        }
        catch (JsonException)
        {
            return null;
        }
        catch (ArgumentException)
        {
            return null;
        }
    }
}
