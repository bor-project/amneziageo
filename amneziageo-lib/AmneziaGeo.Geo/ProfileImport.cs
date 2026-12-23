using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public static class ProfileImport
{
    public static void Validate(string text)
    {
        if (!XrayLinkCodec.TryRead(text, out _))
        {
            WgConfigValidator.Validate(text);
        }
    }

    public static string Address(string text)
    {
        if (XrayLinkCodec.TryRead(text, out var endpoint))
        {
            return endpoint.Authority;
        }

        return WgConfigEditor.GetEndpoint(text) ?? string.Empty;
    }
}
