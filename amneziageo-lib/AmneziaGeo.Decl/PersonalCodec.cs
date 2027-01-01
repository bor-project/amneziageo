using System.Globalization;

namespace AmneziaGeo.Decl;

public static class PersonalCodec
{
    public const int MaxFeedBytes = 16 * 1024 * 1024;
    private const int MaxMirrors = 16;

    /// <summary>
    /// Проверяет подпись, адресата и версию снимка.
    /// </summary>
    public static PersonalManifest Verify(
        PersonalInvitation invitation,
        byte[] envelope,
        string etag,
        Guid? device,
        long version,
        string previousEtag)
    {
        if (envelope.Length is 0 or > MaxFeedBytes || !SubscriptionCodec.IsRevision(etag, 32))
        {
            throw Invalid();
        }

        var digest = SubscriptionCodec.Digest(envelope);
        if (etag != digest[..32] || XraySignedMessage.Document(envelope, MaxFeedBytes) is not { } signed)
        {
            throw Invalid();
        }

        var manifest = XraySignedMessage.Read<PersonalManifest>(
            signed, invitation.Issuer, invitation.SigningKey, MaxFeedBytes, out _);
        if (manifest is not { Purpose: PersonalManifest.Usage, Format: 2, Version: > 0 }
            || manifest.Issuer != invitation.Issuer || manifest.SigningKey != invitation.SigningKey
            || manifest.Subscription != invitation.Subscription || manifest.Protocol != invitation.Protocol
            || manifest.Device == Guid.Empty
            || device.HasValue && manifest.Device != device.Value)
        {
            throw Invalid();
        }

        if (manifest.Version < version || manifest.Version == version && etag != previousEtag)
        {
            throw new InvalidOperationException("configuration-update-stale");
        }

        ValidateContents(invitation, manifest);
        Array.Sort(manifest.Items, static (a, b) => a.Order.CompareTo(b.Order));
        return manifest;
    }

    public static bool ValidMirror(PersonalInvitation invitation, string url)
    {
        return Mirror(invitation, url) is not null;
    }

    private static Uri? Mirror(PersonalInvitation invitation, string url)
    {
        var address = PersonalInvitation.ReadEndpoint(url);
        return address?.PathAndQuery == invitation.Endpoint.PathAndQuery ? address : null;
    }

    public static bool ValidFile(PersonalInvitation invitation, PersonalItem item)
    {
        if (item.State != "ready" || item.Id == Guid.Empty || item.Generation < 1
            || invitation.Protocol is { } protocol && item.Protocol != protocol
            || item.Revision is null || !SubscriptionCodec.IsRevision(item.Revision, 64))
        {
            return false;
        }

        var root = invitation.Endpoint.AbsolutePath;
        var generation = item.Generation.ToString(CultureInfo.InvariantCulture);
        var expected = $"{root}/{item.Id:D}/{generation}/{item.Revision}{invitation.Endpoint.Query}";
        return item.Url == expected;
    }

    private static void ValidateContents(PersonalInvitation invitation, PersonalManifest manifest)
    {
        if (manifest is not { Title: not null, Items: not null, Revoked: not null, Mirrors.Length: <= MaxMirrors }
            || manifest.State is not ("allowed" or "pending" or "unpublished" or "blocked" or "revoked")
            || manifest.State != "allowed" && (manifest.Items.Length > 0 || manifest.Mirrors.Length > 0)
            || manifest.Title.Any(char.IsControl))
        {
            throw Invalid();
        }

        if (manifest.RoutingCatalog is { } catalog && (!catalog.Valid()
            || manifest.State != "allowed" || !manifest.Items.Any(item => item is { State: "ready" })))
        {
            throw Invalid();
        }

        var mirrors = new HashSet<Uri>();
        foreach (var address in manifest.Mirrors)
        {
            if (Mirror(invitation, address) is not { } mirror || !mirrors.Add(mirror))
            {
                throw Invalid();
            }
        }

        var withdrawn = new Dictionary<Guid, long>();
        foreach (var row in manifest.Revoked)
        {
            if (row is null || row.Id == Guid.Empty || row.Generation < 1 || !withdrawn.TryAdd(row.Id, row.Generation))
            {
                throw Invalid();
            }
        }

        var ids = new HashSet<Guid>();
        var positions = new HashSet<int>();
        var legacy = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in manifest.Items)
        {
            if (item is null || item.Id == Guid.Empty || item.Server == Guid.Empty
                || item.Protocol is not ("awg" or "xray")
                || invitation.Protocol is { } protocol && item.Protocol != protocol
                || item.Order < 0 || item.Priority is < 0
                || !ids.Add(item.Id) || !positions.Add(item.Order)
                || item.LegacyMember is { } member && (item.Server != manifest.Issuer
                    || !SubscriptionCodec.IsMember(member, item.Protocol) || !legacy.Add(member))
                || item.Generation <= withdrawn.GetValueOrDefault(item.Id)
                || !ValidContent(invitation, item))
            {
                throw Invalid();
            }
        }
    }

    private static bool ValidContent(PersonalInvitation invitation, PersonalItem item) => item.State switch
    {
        "pending" => item.Revision is null && item.Url is null,
        "ready" => !string.IsNullOrWhiteSpace(item.Name) && !item.Name.Any(char.IsControl)
            && (item.Routes is null || item.Routes.Valid())
            && ValidFile(invitation, item),
        _ => false,
    };

    private static InvalidOperationException Invalid() => new("configuration-update-invalid");
}
