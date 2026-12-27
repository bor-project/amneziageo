using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

public sealed record XrayVerifiedSource(
    Guid Server,
    string Role,
    string View,
    string Address,
    string SigningKey,
    string Link,
    DateTimeOffset ExpiresAt,
    string Scope,
    JsonElement Pass,
    JsonElement Raw)
{
    public override string ToString() => "Xray mirror";
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record XrayMirrorAddress(string Host, int Port, string Transport, string Security);

public sealed record XrayVerifiedReplica(
    long Revision,
    string Digest,
    DateTimeOffset? ExpiresAt,
    string[] Links,
    XrayMirrorAddress[] Addresses)
{
    public override string ToString() => "Xray replica";
}

/// <summary>
/// Validates delegated access to an existing Xray profile.
/// </summary>
public static class XrayMirrorVerifier
{
    private const string Feature = "xraySources";
    private const string Path = "/api/federation/xray/source";
    private static readonly TimeSpan CacheLifetime = TimeSpan.FromHours(24);

    private sealed record Source(
        Guid Server,
        string Role,
        string View,
        string Address,
        string SigningKey,
        DateTimeOffset ExpiresAt,
        JsonElement Pass);

    private sealed record Permission(
        string Purpose,
        Guid Issuer,
        Guid Recipient,
        string Link,
        string Role,
        bool PublicOnly,
        string Grant,
        Guid Node,
        Guid Profile,
        string Subscription,
        string Address,
        DateTimeOffset ExpiresAt);

    private sealed record Reply(
        string Purpose,
        Guid Issuer,
        Guid Server,
        string Link,
        string Role,
        Guid Node,
        Guid Profile,
        string Subscription,
        string Nonce,
        long Revision,
        DateTimeOffset IssuedAt,
        string View,
        FullProfile[]? Profiles = null,
        Projection? Projection = null,
        string? ConfigurationRevision = null);

    private sealed record FullProfile(Guid Id, string Name, string[] Links, DateTimeOffset? ExpiresAt = null);

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Projection(Guid Id, XrayMirrorAddress[] Addresses, DateTimeOffset? ExpiresAt = null);

    internal static ServerOffer Filter(
        XraySignedTicket ticket,
        ServerOffer offer,
        DateTimeOffset now)
    {
        if (!offer.Features.ContainsKey(Feature))
        {
            return offer;
        }

        var sources = Sources(ticket, offer, now);
        var features = new Dictionary<string, JsonElement>(offer.Features, StringComparer.Ordinal);
        if (sources.Count == 0)
        {
            features.Remove(Feature);
        }
        else
        {
            var entries = sources.Select(source => source.Raw);
            features[Feature] = JsonSerializer.SerializeToElement(entries);
        }

        return new ServerOffer(offer.Version, offer.Client, features);
    }

    public static IReadOnlyList<XrayVerifiedSource> Sources(
        XraySignedTicket ticket,
        ServerOffer offer,
        DateTimeOffset now)
    {
        if (!offer.Features.TryGetValue(Feature, out var array) || array.ValueKind != JsonValueKind.Array
            || array.GetArrayLength() > 16 || !XrayHelloVerifier.Matches(offer, ticket))
        {
            return [];
        }

        var result = new List<XrayVerifiedSource>();
        var seen = new HashSet<string>(StringComparer.Ordinal);
        foreach (var item in array.EnumerateArray())
        {
            var source = Authorize(ticket, item, now);
            if (source is not null && seen.Add(source.Scope))
            {
                result.Add(source);
            }
        }

        return result;
    }

    private static XrayVerifiedSource? Authorize(
        XraySignedTicket ticket,
        JsonElement item,
        DateTimeOffset now)
    {
        var source = XraySignedMessage.Parse<Source>(item);
        if (source is null || source.Server == Guid.Empty || source.Server == ticket.Issuer
            || source.Role is not ("subscriptions" or "amnezia") || source.View is not ("full" or "public")
            || source.ExpiresAt <= now || source.ExpiresAt - now > CacheLifetime + XraySignedMessage.Lifetime
            || !XraySignedMessage.Endpoint(source.Address, Path) || !XraySignedMessage.ValidKey(source.SigningKey))
        {
            return null;
        }

        var pass = XraySignedMessage.Read<Permission>(
            source.Pass, ticket.Issuer, ticket.SigningKey, XraySignedMessage.TicketLimit, out _);
        if (pass is not { Purpose: "xray-hello-source-v1" }
            || pass.Issuer != ticket.Issuer || pass.Recipient != source.Server || pass.Role != source.Role
            || pass.PublicOnly != (source.View == "public") || pass.Address != source.Address
            || pass.ExpiresAt != source.ExpiresAt || pass.Subscription != ticket.Subscription
            || pass.Profile != ticket.Profile || pass.Node != ticket.Node
            || XraySignedMessage.Decode(pass.Link, 43) is not { Length: 32 }
            || XraySignedMessage.Decode(pass.Grant, 43) is not { Length: 32 })
        {
            return null;
        }

        var key = $"xray-source:{ticket.Issuer:D}:{ticket.Node:D}:{ticket.Profile:D}:{ticket.Subscription}:{source.Server:D}:{pass.Link}:{source.Role}:{source.View}";
        var scope = XraySignedMessage.Digest(key);
        return new XrayVerifiedSource(source.Server, source.Role, source.View, source.Address, source.SigningKey,
            pass.Link, source.ExpiresAt, scope, source.Pass, item);
    }

    public static XrayVerifiedReplica? ReadReplica(
        XraySignedTicket ticket,
        XrayVerifiedSource source,
        ReadOnlyMemory<byte> body,
        string nonce,
        DateTimeOffset now)
    {
        if (Authorize(ticket, source.Raw, now) is not { } allowed
            || allowed.Scope != source.Scope || allowed.SigningKey != source.SigningKey
            || allowed.Server != source.Server || allowed.Address != source.Address
            || allowed.View != source.View || allowed.Role != source.Role || allowed.Link != source.Link
            || allowed.ExpiresAt != source.ExpiresAt || !JsonElement.DeepEquals(allowed.Pass, source.Pass)
            || XraySignedMessage.Decode(nonce, 22) is not { Length: 16 }
            || XraySignedMessage.Document(body) is not { } envelope)
        {
            return null;
        }

        var reply = XraySignedMessage.Read<Reply>(
            envelope, source.Server, source.SigningKey, XraySignedMessage.ReplyLimit, out _);
        if (reply is not { Purpose: "xray-hello-source-response-v1", Revision: > 0 }
            || reply.Server != source.Server || reply.Issuer != ticket.Issuer || reply.Link != source.Link
            || reply.Role != source.Role || reply.View != source.View || reply.Subscription != ticket.Subscription
            || reply.Node != ticket.Node || reply.Profile != ticket.Profile || reply.Nonce != nonce
            || !XraySignedMessage.Fresh(reply.IssuedAt, now) || reply.IssuedAt >= source.ExpiresAt)
        {
            return null;
        }

        return source.View == "public" ? ReadPublic(reply, now) : ReadFull(reply, now);
    }

    private static XrayVerifiedReplica? ReadFull(Reply reply, DateTimeOffset now)
    {
        if (reply.Projection is not null || reply.Profiles is not { Length: > 0 and <= 64 } profiles
            || reply.Role == "amnezia" && profiles.Length != 1)
        {
            return null;
        }

        var seen = new HashSet<Guid>();
        var member = default(FullProfile);
        foreach (var profile in profiles)
        {
            if (profile is null || profile.Id == Guid.Empty || !seen.Add(profile.Id)
                || profile.ExpiresAt <= now || profile.Name.Length > 256 || string.IsNullOrWhiteSpace(profile.Name)
                || profile.Name.Any(char.IsControl) || profile.Links is not { Length: > 0 and <= 64 }
                || profile.Links.Distinct(StringComparer.Ordinal).Count() != profile.Links.Length
                || profile.Links.Any(link => link is null || !XrayLinkCodec.TryRead(link, out _)
                    || XrayHelloVerifier.UnsignedLink(link) != link))
            {
                return null;
            }

            if (profile.Id == reply.Profile)
            {
                member = profile;
            }
        }

        if (member is null || member.Links.Any(link => XrayClientProfile.Read(link) is null))
        {
            return null;
        }

        var lines = string.Join('\n', member.Links);
        var digest = XraySignedMessage.Digest(lines);
        return digest == reply.ConfigurationRevision
            ? new XrayVerifiedReplica(reply.Revision, digest, member.ExpiresAt, member.Links, [])
            : null;
    }

    private static XrayVerifiedReplica? ReadPublic(Reply reply, DateTimeOffset now)
    {
        if (reply.Profiles is not null || reply.ConfigurationRevision is not null
            || reply.Projection is not { Addresses.Length: > 0 and <= 64 } profile
            || profile.Id != reply.Profile || profile.ExpiresAt <= now
            || profile.Addresses.Distinct().Count() != profile.Addresses.Length)
        {
            return null;
        }

        foreach (var address in profile.Addresses)
        {
            if (address is null || address.Host.Length == 0 || ProxyTargetRules.NormalizeHost(address.Host) != address.Host
                || address.Port is < 1 or > 65535
                || address.Transport is not ("tcp" or "raw" or "xhttp" or "ws" or "grpc" or "httpupgrade" or "kcp" or "quic")
                || address.Security is not ("none" or "tls" or "reality"))
            {
                return null;
            }
        }

        var text = JsonSerializer.Serialize(profile.Addresses);
        var digest = XraySignedMessage.Digest(text);
        return new XrayVerifiedReplica(reply.Revision, digest, profile.ExpiresAt, [], profile.Addresses);
    }
}
