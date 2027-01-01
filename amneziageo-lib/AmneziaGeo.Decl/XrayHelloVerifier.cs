using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed record XraySignedTicket(
    Guid Issuer,
    Guid Node,
    Guid Profile,
    string SigningKey,
    string Subscription,
    string Credential,
    string Fingerprint,
    string Address,
    JsonElement Envelope)
{
    public string Member => $"xray-{Profile:D}";

    public override string ToString() => "Xray ticket";
}

public sealed record XrayVerifiedAnswer(string Status, long Revision, ServerOffer? Offer, string Digest)
{
    public override string ToString() => Status;
}

/// <summary>
/// Binds a signed Xray offer to its original export.
/// </summary>
public static class XrayHelloVerifier
{
    private sealed record Ticket(
        string Purpose,
        string Address,
        string SigningKey,
        Guid Node,
        Guid Profile,
        string Fingerprint,
        string Subscription,
        string Credential);

    private sealed record Answer(
        string Purpose,
        Guid Issuer,
        Guid Node,
        Guid Profile,
        string Fingerprint,
        string Subscription,
        string Nonce,
        long Revision,
        DateTimeOffset IssuedAt,
        string Status,
        JsonElement? Offer = null);

    private sealed record OfferedProfile(
        Guid Issuer,
        Guid Node,
        Guid Profile,
        string Subscription,
        string Member,
        string[] Variants);

    public static string UnsignedLink(string link)
    {
        XrayLinkCodec.TrySplitHello(link, out var stripped, out _);
        return stripped;
    }

    public static string Fingerprint(string link)
    {
        var unsigned = UnsignedLink(link);
        var fragment = unsigned.IndexOf('#');
        var body = fragment < 0 ? unsigned : unsigned[..fragment];
        return XraySignedMessage.Digest(body);
    }

    public static XraySignedTicket? ReadTicket(string? link)
    {
        if (link is null || !XrayLinkCodec.TrySplitHello(link, out var unsigned, out var encoded)
            || !XrayLinkCodec.TryRead(unsigned, out _)
            || XraySignedMessage.Decode(encoded, 4096) is not { } bytes
            || XraySignedMessage.Document(bytes) is not { } envelope)
        {
            return null;
        }

        var ticket = XraySignedMessage.Read<Ticket>(envelope, null, null, XraySignedMessage.TicketLimit, out var issuer);
        if (ticket is not { Purpose: "xray-hello-ticket-v1" }
            || ticket.Node == Guid.Empty || ticket.Profile == Guid.Empty
            || !XraySignedMessage.ValidDigest(ticket.Subscription) || !XraySignedMessage.ValidDigest(ticket.Credential)
            || !XraySignedMessage.Endpoint(ticket.Address, "/api/hello") && !XraySignedMessage.Endpoint(ticket.Address, "/api/xray/hello")
            || ticket.Fingerprint != Fingerprint(unsigned))
        {
            return null;
        }

        return new XraySignedTicket(issuer, ticket.Node, ticket.Profile, ticket.SigningKey,
            ticket.Subscription, ticket.Credential, ticket.Fingerprint, ticket.Address, envelope);
    }

    public static XrayVerifiedAnswer? ReadResponse(
        XraySignedTicket ticket,
        ReadOnlyMemory<byte> body,
        string nonce,
        DateTimeOffset now,
        long minimumRevision)
    {
        if (XraySignedMessage.Decode(nonce, 22) is not { Length: 16 }
            || XraySignedMessage.Document(body, 2 * OfferedRoutes.Limit) is not { } envelope)
        {
            return null;
        }

        var reply = XraySignedMessage.Read<Answer>(
            envelope, ticket.Issuer, ticket.SigningKey, OfferedRoutes.Limit, out _);
        if (reply is not { Purpose: "xray-hello-response-v1", Revision: > 0 }
            || reply.Issuer != ticket.Issuer || reply.Node != ticket.Node || reply.Profile != ticket.Profile
            || reply.Fingerprint != ticket.Fingerprint || reply.Subscription != ticket.Subscription
            || reply.Nonce != nonce || !XraySignedMessage.Fresh(reply.IssuedAt, now)
            || reply.Revision != reply.IssuedAt.ToUnixTimeMilliseconds() || reply.Revision < minimumRevision)
        {
            return null;
        }

        if (reply.Status is "revoked" or "unpublished" && reply.Offer is null)
        {
            var emptyDigest = XraySignedMessage.Digest(reply.Status);
            return new XrayVerifiedAnswer(reply.Status, reply.Revision, null, emptyDigest);
        }

        if (reply.Status != "offered" || reply.Offer is not { ValueKind: JsonValueKind.Object } raw)
        {
            return null;
        }

        var payload = raw.GetRawText();
        var offer = ServerOffer.Parse(payload);
        if (!Matches(offer, ticket) || !offer.Features.ContainsKey(ServerOffer.SubscriptionFeature)
            && (!raw.TryGetProperty("features", out var features) || features.GetPropertyCount() != offer.Features.Count))
        {
            return null;
        }

        var digest = XraySignedMessage.Digest(payload);
        var filtered = XrayMirrorVerifier.Filter(ticket, offer, now);
        return new XrayVerifiedAnswer(reply.Status, reply.Revision, filtered, digest);
    }

    internal static bool Matches(ServerOffer offer, XraySignedTicket ticket)
    {
        if (!offer.Ours || !offer.Features.TryGetValue("xrayProfile", out var raw)
            || XraySignedMessage.Parse<OfferedProfile>(raw) is not { } profile
            || profile.Issuer != ticket.Issuer || profile.Node != ticket.Node || profile.Profile != ticket.Profile
            || profile.Subscription != ticket.Subscription || profile.Member != ticket.Member
            || profile.Variants is not { Length: > 0 and <= 64 }
            || profile.Variants.Any(value => !XraySignedMessage.ValidDigest(value))
            || profile.Variants.Distinct(StringComparer.Ordinal).Count() != profile.Variants.Length)
        {
            return false;
        }

        if (!offer.Features.ContainsKey(ServerOffer.SubscriptionFeature))
        {
            var policy = offer.Features.ContainsKey(ProfilePolicy.Feature);
            var hasRoutes = offer.Features.TryGetValue(OfferedRoutes.Feature, out var routes);
            var admission = offer.Features.ContainsKey("admission");
            var sync = offer.SubscriptionSync() is { Format: SubscriptionSyncRequest.Personal };
            var expected = 1 + (policy ? 1 : 0) + (hasRoutes ? 1 : 0) + (admission ? 1 : 0) + (sync ? 1 : 0);
            return (policy || hasRoutes || admission) && offer.Features.Count == expected
                && (!hasRoutes || RouteAnnouncement.Read(routes) is not null);
        }

        var subscription = offer.Subscription();
        return subscription is { Fault.Length: 0 }
            && Uri.TryCreate(subscription.Url, UriKind.Absolute, out var address)
            && address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0 && address.Fragment.Length == 0
            && XraySignedMessage.ValidDigest(subscription.Revision, 32)
            && XraySignedMessage.ValidDigest(subscription.ConfigurationRevision);
    }
}
