using System.Buffers;
using System.Globalization;
using System.Text;
using System.Text.Unicode;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public static class XrayLinkCodec
{
    public const string ImportUnavailableMessageKey = "Config_XrayImportUnavailable";
    internal const string Hello = "ag-hello";
    private const int MaxLength = 64 * 1024;

    public static bool IsImportBlocked(string? text, bool engineAvailable)
    {
        return !engineAvailable && XrayClientProfile.IsConfig(text);
    }

    public static bool IsLink(string? text)
    {
        var source = text?.TrimStart('\uFEFF');
        return source is not null && (source.StartsWith("vless://", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith("trojan://", StringComparison.OrdinalIgnoreCase)
            || source.StartsWith(XrayVmessLink.Prefix, StringComparison.OrdinalIgnoreCase));
    }

    public static bool TryRead(string? text, out Uri endpoint)
    {
        endpoint = null!;
        var source = text?.TrimStart('\uFEFF');
        if (source is not { Length: > 8 and <= MaxLength } || !IsLink(source)
            || source.Any(char.IsWhiteSpace) || source.Any(char.IsControl))
        {
            return false;
        }

        if (source.StartsWith(XrayVmessLink.Prefix, StringComparison.OrdinalIgnoreCase))
        {
            return XrayVmessLink.TryParse(source, out endpoint, out _);
        }

        var plain = RemoveTicket(source, out _);
        if (!Uri.TryCreate(plain, UriKind.Absolute, out var uri)
            || uri.Port <= 0 || !ValidHost(uri.Host) || uri.AbsolutePath != "/"
            || Credential(uri) is null)
        {
            return false;
        }

        endpoint = uri;
        return true;
    }

    internal static bool ValidHost(string host)
    {
        return !host.Contains('%') && Uri.CheckHostName(host) != UriHostNameType.Unknown;
    }

    public static string? Credential(Uri endpoint)
    {
        if (endpoint.Scheme == "trojan")
        {
            return Password(endpoint);
        }

        if (endpoint.Scheme is "vless" or "vmess"
            && Guid.TryParseExact(endpoint.UserInfo, "D", out var id) && id != Guid.Empty)
        {
            return id.ToString("D");
        }

        return null;
    }

    private static string? Password(Uri endpoint)
    {
        const string prefix = "trojan://";
        var source = endpoint.OriginalString;
        if (source.Length > MaxLength || !source.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        var authority = source.AsSpan(prefix.Length);
        var end = authority.IndexOfAny('/', '?', '#');
        if (end >= 0)
        {
            authority = authority[..end];
        }

        var marker = authority.IndexOf('@');
        if (marker <= 0 || marker != authority.LastIndexOf('@') || authority.Contains('\\'))
        {
            return null;
        }

        var raw = authority[..marker];
        var bytes = new byte[Encoding.UTF8.GetMaxByteCount(raw.Length)];
        var length = 0;
        while (!raw.IsEmpty)
        {
            if (raw[0] == '%')
            {
                if (raw.Length < 3)
                {
                    return null;
                }

                var hex = raw.Slice(1, 2);
                if (!byte.TryParse(hex, NumberStyles.AllowHexSpecifier, CultureInfo.InvariantCulture, out var value))
                {
                    return null;
                }

                bytes[length++] = value;
                raw = raw[3..];
                continue;
            }

            var status = Rune.DecodeFromUtf16(raw, out var character, out var consumed);
            if (status != OperationStatus.Done || Rune.IsWhiteSpace(character))
            {
                return null;
            }

            var destination = bytes.AsSpan(length);
            length += character.EncodeToUtf8(destination);
            raw = raw[consumed..];
        }

        var data = bytes.AsSpan(0, length);
        if (!Utf8.IsValid(data))
        {
            return null;
        }

        var password = Encoding.UTF8.GetString(data);
        return string.IsNullOrWhiteSpace(password) || password.Any(char.IsControl)
            || password.Contains('\u2028') || password.Contains('\u2029') ? null : password;
    }

    public static bool TrySplitHello(
        string raw,
        out string unsignedLink,
        out string ticket)
    {
        unsignedLink = raw;
        ticket = string.Empty;
        if (!TryRead(raw, out var endpoint))
        {
            return false;
        }

        var source = raw.TrimStart('\uFEFF');
        if (endpoint.Scheme == "vmess")
        {
            if (!XrayVmessLink.TryParse(source, out _, out var fields) || !fields.Remove(Hello, out var value))
            {
                return false;
            }

            unsignedLink = XrayVmessLink.Encode(fields);
            ticket = value.GetString() ?? string.Empty;
        }
        else
        {
            unsignedLink = RemoveTicket(source, out ticket);
        }

        return ticket.Length is > 0 and <= 4096 && ticket.All(ch => char.IsAsciiLetterOrDigit(ch) || ch is '-' or '_');
    }

    // Сохраняет исходное экранирование для отпечатка экспорта.
    private static string RemoveTicket(string source, out string ticket)
    {
        ticket = string.Empty;
        var query = source.IndexOf('?');
        var fragment = source.IndexOf('#');
        if (query < 0 || fragment >= 0 && query >= fragment)
        {
            return source;
        }

        var start = query + 1;
        var end = fragment < 0 ? source.Length : fragment;
        var parts = source[start..end].Split('&');
        var retained = new List<string>();
        foreach (var part in parts)
        {
            var separator = part.IndexOf('=');
            var key = separator < 0 ? part : part[..separator];
            var name = Uri.UnescapeDataString(key);
            if (!name.Equals(Hello, StringComparison.OrdinalIgnoreCase))
            {
                retained.Add(part);
            }
        }

        if (retained.Count == parts.Length)
        {
            return source;
        }

        const string marker = Hello + "=";
        if (retained.Count == parts.Length - 1 && parts[^1].StartsWith(marker, StringComparison.Ordinal))
        {
            ticket = parts[^1][marker.Length..];
        }

        var suffix = retained.Count == 0 ? string.Empty : "?" + string.Join('&', retained);
        return source[..query] + suffix + source[end..];
    }

    public static string? WithCredential(string text, string credential)
    {
        if (credential.Length is 0 or > 1024 || credential.Any(char.IsControl)
            || !TryRead(text, out var endpoint))
        {
            return null;
        }

        var source = text.TrimStart('\uFEFF');
        var updated = string.Empty;
        if (endpoint.Scheme == "vmess")
        {
            if (!XrayVmessLink.TryParse(source, out _, out var fields))
            {
                return null;
            }

            fields.Remove(Hello);
            fields["id"] = JsonSerializer.SerializeToElement(credential, XrayLinkJsonContext.Default.String);
            updated = XrayVmessLink.Encode(fields);
        }
        else
        {
            var password = Uri.EscapeDataString(credential);
            var plain = endpoint.OriginalString;
            var at = plain.IndexOf('@');
            if (at < 0)
            {
                return null;
            }

            updated = $"{endpoint.Scheme}://{password}{plain[at..]}";
        }

        return TryRead(updated, out var verified) && Credential(verified) == credential ? updated : null;
    }

    public static bool TryReplaceAddress(
        string raw,
        string host,
        int port,
        out string updated)
    {
        updated = string.Empty;
        if (port is < 1 or > 65535 || !ValidHost(host) || !TryRead(raw, out var endpoint))
        {
            return false;
        }

        var address = host.Trim('[', ']');
        if (endpoint.Scheme == "vmess")
        {
            var source = raw.TrimStart('\uFEFF');
            if (!XrayVmessLink.TryParse(source, out _, out var fields))
            {
                return false;
            }

            fields.Remove(Hello);
            var json = XrayLinkJsonContext.Default;
            fields["add"] = JsonSerializer.SerializeToElement(address, json.String);
            var portText = port.ToString(CultureInfo.InvariantCulture);
            fields["port"] = fields["port"].ValueKind == JsonValueKind.Number
                ? JsonSerializer.SerializeToElement(port, json.Int32)
                : JsonSerializer.SerializeToElement(portText, json.String);
            updated = XrayVmessLink.Encode(fields);
        }
        else
        {
            var source = endpoint.OriginalString;
            var start = source.IndexOf('@') + 1;
            var tail = source.AsSpan(start);
            var end = tail.IndexOfAny('/', '?', '#');
            var suffix = end < 0 ? string.Empty : tail[end..].ToString();
            var server = address.Contains(':') ? $"[{address}]" : address;
            updated = $"{source[..start]}{server}:{port}{suffix}";
        }

        return TryRead(updated, out _);
    }

    public static VpnLinkCodec.Imported? Decode(string text)
    {
        if (!TryRead(text, out var uri) || XrayClientProfile.Read(text) is null)
        {
            return null;
        }

        var fragment = uri.Fragment;
        var name = fragment.Length > 1 ? Uri.UnescapeDataString(fragment[1..]).Trim() : uri.Host;
        if (name.Any(char.IsControl))
        {
            return null;
        }

        var source = text.TrimStart('\uFEFF');
        return new VpnLinkCodec.Imported(source, name);
    }
}
