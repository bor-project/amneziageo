using System.Text.RegularExpressions;

namespace AmneziaGeo.Decl;

/// <summary>
/// Маскирует ссылки импорта и адреса подписок в диагностике.
/// </summary>
public static class DiagnosticLinks
{
    private static readonly Regex _links =
        new("""(?i)\b(?:https?|vpn|amneziageo|vless|vmess|trojan):(?:\\?/){2}[^\s"<>]+""", RegexOptions.NonBacktracking);

    public static string Redact(string text) => _links.Replace(text, RedactLink);

    private static string RedactLink(Match match)
    {
        const string hidden = "[REDACTED]";
        var link = match.Value.Replace(@"\/", "/", StringComparison.Ordinal);
        if (!Uri.TryCreate(link, UriKind.Absolute, out var uri)
            || uri.Scheme is not ("http" or "https" or "vless" or "trojan")
            || uri.Host.Length == 0)
        {
            return hidden;
        }

        if (uri.Scheme is "http" or "https")
        {
            var port = uri.IsDefaultPort ? "" : ":" + uri.Port;
            return $"{uri.Scheme}://{uri.Host}{port}/{hidden}";
        }

        if (uri.UserInfo.Length == 0)
        {
            return hidden;
        }

        return uri.Port > 0 ? $"{hidden} ({uri.Host}:{uri.Port})" : $"{hidden} ({uri.Host})";
    }
}
