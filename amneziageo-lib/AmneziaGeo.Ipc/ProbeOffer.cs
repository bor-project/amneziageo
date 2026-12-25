using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Describes the upload service shown in probe settings.
/// </summary>
public sealed record ProbeOffer(string Config, string? UploadAuthority, bool Ours)
{
    public static ProbeOffer From(string config, ServerOffer offer)
    {
        var authority = ReadUploadAuthority(offer);
        return new ProbeOffer(config, authority, offer.Ours);
    }

    public static string? ReadUploadAuthority(ServerOffer offer)
    {
        if (offer.Speed(false) is not { } leg)
        {
            return null;
        }

        return Uri.TryCreate(leg.Up, UriKind.Absolute, out var address) ? address.Authority : string.Empty;
    }
}
