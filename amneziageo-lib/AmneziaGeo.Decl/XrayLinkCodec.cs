namespace AmneziaGeo.Decl;

public static class XrayLinkCodec
{
    public const string ImportUnavailableMessageKey = "Config_XrayImportUnavailable";

    public static bool ImportEnabled => false;

    public static bool IsImportBlocked(string? text)
    {
        return !ImportEnabled && XrayClientProfile.TryEndpoint(text, out _);
    }

    public static bool IsLink(string? text)
    {
        return text?.TrimStart('\uFEFF').StartsWith("vless://", StringComparison.OrdinalIgnoreCase) == true;
    }

    public static bool TryRead(string? text, out Uri endpoint)
    {
        endpoint = null!;
        text = text?.TrimStart('\uFEFF');
        if (!IsLink(text) || text is null || text.Any(char.IsWhiteSpace)
            || !Uri.TryCreate(text, UriKind.Absolute, out var uri)
            || uri.Port <= 0 || uri.Host.Length == 0 || uri.AbsolutePath != "/"
            || !Guid.TryParseExact(uri.UserInfo, "D", out var id) || id == Guid.Empty)
        {
            return false;
        }

        endpoint = uri;
        return true;
    }

    public static VpnLinkCodec.Imported? Decode(string text)
    {
        if (!TryRead(text, out var uri))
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
