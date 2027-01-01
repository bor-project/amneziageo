using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record PersonalCatalogStamp(string State, string Revision, DateTimeOffset Updated)
{
    private static readonly string Empty = XraySignedMessage.Digest(string.Empty);

    public bool Valid() => Updated > DateTimeOffset.UnixEpoch && Updated.Offset == TimeSpan.Zero
        && XraySignedMessage.ValidDigest(Revision)
        && (State == "ready" && Revision != Empty || State == "removed" && Revision == Empty);
}

public sealed record PersonalRoutingCatalog(PersonalCatalogStamp Stamp, string Payload)
{
    public override string ToString() => nameof(PersonalRoutingCatalog);

    public bool Valid()
    {
        if (Stamp is null || !Stamp.Valid() || Payload is null || Payload.Length > PersonalCodec.MaxFeedBytes)
        {
            return false;
        }
        if (Stamp.State == "removed")
        {
            return Payload.Length == 0;
        }

        var bytes = Encoding.UTF8.GetBytes(Payload);
        return bytes.Length <= PersonalCodec.MaxFeedBytes && SubscriptionCodec.Digest(bytes) == Stamp.Revision
            && ValidContent(bytes);
    }

    public static bool ValidContent(byte[] bytes)
    {
        var document = XraySignedMessage.Document(bytes, PersonalCodec.MaxFeedBytes);
        if (document is not { } root
            || !root.TryGetProperty("presets", out var presets) || presets.ValueKind != JsonValueKind.Object
            || !presets.TryGetProperty("only", out var only) || only.ValueKind is not (JsonValueKind.True or JsonValueKind.False)
            || !presets.TryGetProperty("lists", out var lists) || lists.ValueKind != JsonValueKind.Array
            || lists.GetArrayLength() == 0
            || !root.TryGetProperty("sources", out var sources) || sources.ValueKind != JsonValueKind.Object
            || !sources.TryGetProperty("items", out var items) || items.ValueKind != JsonValueKind.Array)
        {
            return false;
        }

        var ids = new HashSet<string>(StringComparer.Ordinal);
        foreach (var list in lists.EnumerateArray())
        {
            if (!SubscriptionRoutingCatalog.ValidPreset(list, ids))
            {
                return false;
            }
        }

        return SubscriptionRoutingCatalog.ValidSources(items);
    }
}
