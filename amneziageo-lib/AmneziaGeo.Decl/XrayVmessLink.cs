using System.Buffers.Text;
using System.Globalization;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

[JsonSerializable(typeof(Dictionary<string, JsonElement>), TypeInfoPropertyName = "Fields")]
[JsonSerializable(typeof(string))]
[JsonSerializable(typeof(int))]
internal sealed partial class XrayLinkJsonContext : JsonSerializerContext
{
}

internal static class XrayVmessLink
{
    internal const string Prefix = "vmess://";

    internal static bool TryParse(
        string source,
        out Uri endpoint,
        out Dictionary<string, JsonElement> fields)
    {
        fields = new Dictionary<string, JsonElement>(StringComparer.Ordinal);
        endpoint = null!;
        var payload = source.AsSpan(Prefix.Length);
        var bytes = new byte[payload.Length];
        if (!Convert.TryFromBase64Chars(payload, bytes, out var length))
        {
            if (!Base64Url.IsValid(payload))
            {
                return false;
            }

            bytes = Base64Url.DecodeFromChars(payload);
            length = bytes.Length;
        }

        try
        {
            var json = bytes.AsMemory(0, length);
            using var document = JsonDocument.Parse(json);
            if (document.RootElement.ValueKind != JsonValueKind.Object)
            {
                return false;
            }

            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            foreach (var field in document.RootElement.EnumerateObject())
            {
                var name = field.Name;
                if (name.Length == 0 || name.Any(char.IsControl) || !names.Add(name)
                    || name != XrayLinkCodec.Hello && name.Equals(XrayLinkCodec.Hello, StringComparison.OrdinalIgnoreCase)
                    || field.Value.ValueKind != JsonValueKind.String
                    && !(field.Value.ValueKind == JsonValueKind.Number && name is "v" or "aid" or "port")
                    && !(field.Value.ValueKind == JsonValueKind.Object && name == "extra"))
                {
                    return false;
                }

                fields[name] = field.Value.Clone();
            }

            return TryEndpoint(fields, out endpoint);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or InvalidOperationException)
        {
            return false;
        }
    }

    internal static string Encode(Dictionary<string, JsonElement> fields)
    {
        var bytes = JsonSerializer.SerializeToUtf8Bytes(fields, XrayLinkJsonContext.Default.Fields);
        return Prefix + Convert.ToBase64String(bytes);
    }

    private static bool TryEndpoint(
        Dictionary<string, JsonElement> fields,
        out Uri endpoint)
    {
        endpoint = null!;
        var idText = Text("id");
        var portText = Text("port");
        var host = Text("add");
        var title = Text("ps");
        var net = Text("net");
        var tls = Text("tls");
        if (Text("v") != "2" || !Guid.TryParseExact(idText, "D", out var id) || id == Guid.Empty
            || !int.TryParse(portText, NumberStyles.None, CultureInfo.InvariantCulture, out var port)
            || port is < 1 or > 65535 || !XrayLinkCodec.ValidHost(host)
            || title.Any(char.IsControl) || net.Any(char.IsControl) || tls.Any(char.IsControl))
        {
            return false;
        }

        var query = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["type"] = net.Length == 0 ? "tcp" : net,
            ["security"] = tls.Length == 0 ? "none" : tls,
        };
        foreach (var (key, value) in fields)
        {
            if (key is "v" or "id" or "port" or "add" or "ps" or "net" or "tls" or XrayLinkCodec.Hello)
            {
                continue;
            }

            var name = key == "type" ? "headerType" : key;
            var text = value.ToString();
            if (text.Any(char.IsControl) || !query.TryAdd(name, text))
            {
                return false;
            }
        }

        var address = host.Trim('[', ']');
        var server = address.Contains(':') ? $"[{address}]" : address;
        var link = new StringBuilder($"{Prefix}{id:D}@{server}:{port}");
        var separator = '?';
        foreach (var (key, text) in query)
        {
            var name = Uri.EscapeDataString(key);
            var value = Uri.EscapeDataString(text);
            link.Append(separator).Append(name).Append('=').Append(value);
            separator = '&';
        }

        if (title.Length > 0)
        {
            var fragment = Uri.EscapeDataString(title);
            link.Append('#').Append(fragment);
        }

        var source = link.ToString();
        return Uri.TryCreate(source, UriKind.Absolute, out endpoint!);

        string Text(string name) => fields.TryGetValue(name, out var value) ? value.ToString() : string.Empty;
    }
}
