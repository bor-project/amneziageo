using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class ProfileImport
{
    public static IpcAck XrayImportRefusal()
    {
        var message = IpcMessage.Key(XrayLinkCodec.ImportUnavailableMessageKey);
        return new IpcAck(false, message);
    }

    public static void Validate(string text)
    {
        if (!XrayClientProfile.TryEndpoint(text, out _))
        {
            WgConfigValidator.Validate(text);
        }
    }

    public static string Address(string text)
    {
        if (XrayClientProfile.TryEndpoint(text, out var endpoint))
        {
            return endpoint.Authority;
        }

        return WgConfigEditor.GetEndpoint(text) ?? string.Empty;
    }
}
