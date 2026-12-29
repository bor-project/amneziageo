using System.Net;
using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

public enum XrayFakeDnsMode
{
    Off,
    Client,
    Server,
}

public enum XraySniffingMode
{
    Default,
    On,
    Off,
}

public sealed record XrayTunOptions(
    string CustomJson = "",
    bool UseJsonDns = false,
    XrayFakeDnsMode FakeDns = XrayFakeDnsMode.Off,
    XraySniffingMode Sniffing = XraySniffingMode.Default,
    string DirectDns = "",
    string RemoteDns = "",
    string BootstrapDns = "",
    bool UseProfileDns = false)
{
    [JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingDefault)]
    public bool FakeDnsDisabled { get; init; }

    public static XrayTunOptions Default => ProfileDefaults.BuiltIn.Options;

    [JsonIgnore]
    public bool UsesCoreDns => UseJsonDns || FakeDns == XrayFakeDnsMode.Client || UseProfileDns;

    public static XrayTunOptions Read(string? value)
    {
        return TryRead(value, out var options) ? options : Default;
    }

    public static bool TryRead(string? value, out XrayTunOptions options)
    {
        options = Default;
        if (string.IsNullOrEmpty(value))
        {
            return true;
        }

        if (value.Length > 32768)
        {
            return false;
        }

        try
        {
            var parsed = JsonSerializer.Deserialize<XrayTunOptions>(value);
            if (parsed is null || !parsed.IsValid)
            {
                return false;
            }

            options = parsed;
            return true;
        }
        catch (JsonException)
        {
            return false;
        }
    }

    public string Write()
    {
        return this == Default ? string.Empty : JsonSerializer.Serialize(this);
    }

    [JsonIgnore]
    public bool IsValid
    {
        get
        {
            if (CustomJson is null || DirectDns is null || RemoteDns is null || BootstrapDns is null
                || !Enum.IsDefined(Sniffing) || !Enum.IsDefined(FakeDns)
                || FakeDnsDisabled && FakeDns != XrayFakeDnsMode.Off
                || DirectDns.Length != 0 && !IsResolver(DirectDns) || !IsOptionalIp(BootstrapDns)
                || UseProfileDns && !IsResolver(RemoteDns)
                || RemoteDns.Length != 0 && !IsResolver(RemoteDns))
            {
                return false;
            }

            var document = ReadDocument(CustomJson);
            return document is not null && (!UseJsonDns || document["dns"] is JsonObject);
        }
    }

    internal JsonObject Document => ReadDocument(CustomJson) ?? new JsonObject();

    private static JsonObject? ReadDocument(string value)
    {
        if (value.Length == 0)
        {
            return new JsonObject();
        }

        if (value.Length > 16384)
        {
            return null;
        }

        try
        {
            if (JsonNode.Parse(value) is not JsonObject document)
            {
                return null;
            }

            foreach (var (name, node) in document)
            {
                if (name == "dns" && IsDns(node) || name == "sniffing" && IsSniffing(node))
                {
                    continue;
                }

                return null;
            }

            return document;
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException)
        {
            return null;
        }
    }

    private static bool IsDns(JsonNode? node)
    {
        if (node is not JsonObject options || options["servers"] is not JsonArray { Count: > 0 and <= 16 } servers)
        {
            return false;
        }

        foreach (var server in servers)
        {
            if (server is not JsonValue value || !value.TryGetValue<string>(out var address) || !IsResolver(address))
            {
                return false;
            }
        }

        foreach (var (name, item) in options)
        {
            if (name == "servers")
            {
                continue;
            }

            if (name is "disableCache" or "disableFallback" && item is JsonValue flag && flag.TryGetValue<bool>(out _))
            {
                continue;
            }

            if (name == "queryStrategy" && item is JsonValue strategy && strategy.TryGetValue<string>(out var mode)
                && mode is "UseIP" or "UseIPv4" or "UseIPv6")
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsSniffing(JsonNode? node)
    {
        if (node is not JsonObject options)
        {
            return false;
        }

        foreach (var (name, item) in options)
        {
            if (name is "enabled" or "metadataOnly" or "routeOnly" && item is JsonValue flag && flag.TryGetValue<bool>(out _))
            {
                continue;
            }

            if (name == "destOverride" && item is JsonArray protocols && protocols.All(IsSniffingProtocol))
            {
                continue;
            }

            return false;
        }

        return true;
    }

    private static bool IsSniffingProtocol(JsonNode? item) =>
        item is JsonValue value && value.TryGetValue<string>(out var protocol)
        && protocol is "http" or "tls" or "quic" or "fakedns";

    private static bool IsOptionalIp(string value) => value.Length == 0 || IPAddress.TryParse(value, out _);

    private static bool IsResolver(string value) =>
        IPAddress.TryParse(value, out _) ||
        Uri.TryCreate(value, UriKind.Absolute, out var uri) && uri.Scheme == "https"
        && uri.Host.Length != 0 && uri.UserInfo.Length == 0 && uri.Fragment.Length == 0;
}
