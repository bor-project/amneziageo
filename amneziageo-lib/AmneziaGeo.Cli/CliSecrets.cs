using System.Text.Json;
using System.Text.Json.Nodes;
using System.Text.RegularExpressions;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Cli;

/// <summary>
/// Hides the secrets of a console answer that a broadcast reply would hand to the system journal.
/// </summary>
public static class CliSecrets
{
    private const string Hidden = "***";

    // The names an answer carries a secret under, whatever casing the serializer wrote them in.
    private static readonly string[] _names =
        ["credential", "credentials", "password", "privatekey", "presharedkey", "proxycredentials",
         "ticket", "ag-hello", "x-hwid", "hwid", "originlink", "pass", "payload", "signature", "uuid", "outbounds",
         "x-amneziageo-installation", "x-amneziageo-device-name", PersonalSubscriptionState.InstallationKey, XrayOrigin.InstallationKey,
         "authorization", "token", "accesstoken", "refreshtoken", "subscriptionurl"];

    private static readonly Regex _deviceSecrets = new(
        @"(\b(?:x-hwid|x-amneziageo-(?:installation|device-name)|(?:personal|xray)-installation)\s*[:=]\s*|\bbearer\s+)[a-z0-9._~+/=\-]+",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.NonBacktracking);

    private static readonly string[] _lines = ["PrivateKey", "PresharedKey"];

    // The schemes an import link travels under.
    private static readonly string[] _links = ["vpn://", "amneziageo://", "vless://", "vmess://", "trojan://"];

    // The shape the console prints JSON in.
    private static readonly JsonSerializerOptions _json = new() { WriteIndented = true };

    /// <summary>
    /// Returns the answer with its secrets hidden: a JSON answer keeps its structure, a config text keeps
    /// its lines, and an import link keeps nothing but its scheme.
    /// </summary>
    public static string Mask(string text)
    {
        ArgumentNullException.ThrowIfNull(text);

        var head = text.TrimStart().TrimStart('\uFEFF').TrimStart();
        if (head.StartsWith('{') || head.StartsWith('['))
        {
            try
            {
                var options = new JsonDocumentOptions { CommentHandling = JsonCommentHandling.Skip, AllowTrailingCommas = true };
                if (JsonNode.Parse(head, documentOptions: options) is { } node)
                {
                    Hide(node);
                    return node.ToJsonString(_json);
                }
            }
            catch (Exception ex) when (ex is JsonException or ArgumentException)
            {
                if (head.StartsWith('{') || head.Contains("\"outbounds\"", StringComparison.OrdinalIgnoreCase))
                {
                    return Hidden;
                }
            }
        }

        return HideLines(text);
    }

    private static void Hide(JsonNode node)
    {
        if (node is JsonObject value)
        {
            foreach (var name in value.Select(item => item.Key).ToArray())
            {
                var key = name.Replace("_", string.Empty, StringComparison.Ordinal);
                if (_names.Contains(key, StringComparer.OrdinalIgnoreCase))
                {
                    value[name] = Hidden;
                }
                else if (value[name] is { } child)
                {
                    Hide(child);
                }
            }
        }
        else if (node is JsonValue scalar && scalar.TryGetValue<string>(out var text))
        {
            var clean = HasLink(text) ? Hidden : HideText(text);
            if (clean != text)
            {
                node.ReplaceWith(clean);
            }
        }
        else if (node is JsonArray array)
        {
            foreach (var child in array.ToArray())
            {
                if (child is not null)
                {
                    Hide(child);
                }
            }
        }
    }

    private static bool HasLink(string text) => _links.Any(scheme => text.Contains(scheme, StringComparison.OrdinalIgnoreCase));

    private static string HideText(string text)
    {
        var redacted = DiagnosticLinks.Redact(text);
        const string replacement = "$1" + Hidden;
        return _deviceSecrets.Replace(redacted, replacement);
    }

    private static string HideLines(string text)
    {
        var lines = text.Split('\n');
        var changed = false;
        for (var index = 0; index < lines.Length; index++)
        {
            var hidden = HideLine(lines[index]);
            if (!string.Equals(hidden, lines[index], StringComparison.Ordinal))
            {
                lines[index] = hidden;
                changed = true;
            }
        }

        return changed ? string.Join("\n", lines) : text;
    }

    // A line with a key of a WireGuard config, or a whole import link.
    private static string HideLine(string line)
    {
        var trimmed = line.TrimStart();
        foreach (var scheme in _links)
        {
            if (trimmed.StartsWith(scheme, StringComparison.OrdinalIgnoreCase))
            {
                return line[..(line.Length - trimmed.Length + scheme.Length)] + Hidden;
            }
        }

        if (HasLink(line))
        {
            return Hidden;
        }

        line = HideText(line);
        var equals = line.IndexOf('=');
        if (equals <= 0)
        {
            return line;
        }

        var name = line[..equals].Trim();
        if (!_lines.Contains(name, StringComparer.OrdinalIgnoreCase))
        {
            return line;
        }

        var value = equals + 1;
        while (value < line.Length && line[value] == ' ')
        {
            value++;
        }

        return line[..value] + Hidden;
    }
}
