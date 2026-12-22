using System.Buffers.Text;
using System.Net;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkedNode(Guid Server, string Role, string Id, string Host, int Port,
    string Protocol, bool RequiresAuth, string SigningKey, long Expires, string Path = "")
{
    internal bool Valid(long issued)
    {
        if (Server == Guid.Empty || Host is not { Length: > 0 and <= 253 }
            || Host.Any(value => value is '%' or '/' or '\\' or '@' or '?' or '#' || char.IsWhiteSpace(value))
            || Uri.CheckHostName(Host) == UriHostNameType.Unknown || Host.Equals("localhost", StringComparison.OrdinalIgnoreCase)
            || Host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase)
            || IPAddress.TryParse(Host, out var address) && (IPAddress.IsLoopback(address) || address.IsIPv6LinkLocal
                || address.IsIPv6Multicast || address.Equals(IPAddress.Any) || address.Equals(IPAddress.IPv6Any))
            || Port is < 1 or > 65535 || Expires <= issued || Expires > issued + TimeSpan.TicksPerDay + TimeSpan.TicksPerMinute * 3
            || Path is not { Length: <= 256 } || Path.Length > 0 && (Role != "updates"
                || !Path.All(value => char.IsAsciiLetterOrDigit(value) || value is '-' or '_' or '/')))
        {
            return false;
        }

        if (Id == "profile")
        {
            return Role is "amnezia" or "subscriptions" && Protocol == "https" && RequiresAuth;
        }

        if (Role is "updates" or "subscriptions")
        {
            return Id == "service" && Protocol == "https";
        }

        return Id is { Length: > 0 and <= 19 } && Id[0] != '0' && Id.All(char.IsAsciiDigit)
            && (Role == "amnezia" && Protocol == "amneziawg"
                || Role == "proxy" && Protocol is "websocket" or "http" or "xhttp" or "quic");
    }
}

[JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
public sealed record LinkedNodes(int Version, Guid Issuer, string SigningKey, string Subscription, long Member,
    long Vpn, string ClientKey, string ServerKey, long Revision, LinkedNode[] Nodes)
{
    public const string Feature = "linkedNodes";
    public const string Access = "linkedProfileAccess";
    public const string VpnFeature = "linkedVpn";
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web)
    {
        RespectNullableAnnotations = true,
        AllowDuplicateProperties = false,
        PropertyNameCaseInsensitive = false,
        RespectRequiredConstructorParameters = true,
    };

    public static LinkedNodes? Read(ServerOffer offer, DateTimeOffset now)
    {
        ArgumentNullException.ThrowIfNull(offer);
        if (!offer.Features.TryGetValue(Feature, out var element))
        {
            return null;
        }

        try
        {
            if (element.Deserialize<LinkedNodes>(Json) is not { Version: 1, Member: > 0, Vpn: > 0, Revision: > 0,
                Nodes.Length: <= 128 } value || value.Issuer == Guid.Empty || value.Revision > now.UtcTicks + 3 * TimeSpan.TicksPerMinute
                || !Signer(value.SigningKey) || value.Subscription is not { Length: 64 } || !value.Subscription.All(char.IsAsciiHexDigit)
                || !Key(value.ClientKey) || !Key(value.ServerKey))
            {
                return null;
            }

            var nodes = new Dictionary<(Guid, string, string), LinkedNode>();
            var keys = new Dictionary<Guid, string>();
            foreach (var node in value.Nodes)
            {
                if (node is null || !node.Valid(value.Revision) || node.Server == value.Issuer
                    || (keys.TryGetValue(node.Server, out var known) ? known != node.SigningKey : !Signer(node.SigningKey)))
                {
                    return null;
                }

                keys[node.Server] = node.SigningKey;
                var id = (node.Server, node.Role, node.Id);
                if (!nodes.TryAdd(id, node) && nodes[id] != node)
                {
                    return null;
                }
            }

            return value with { Nodes = [.. nodes.Values.Where(item => item.Expires > now.UtcTicks)] };
        }
        catch (Exception ex) when (ex is JsonException or CryptographicException or FormatException or ArgumentException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            return null;
        }
    }

    private static bool Key(string? key) => key is { Length: 44 }
        && Convert.TryFromBase64String(key, stackalloc byte[32], out var size) && size == 32;

    private static bool Signer(string? key)
    {
        if (key is not { Length: > 0 and <= 128 } || !Base64Url.IsValid(key))
        {
            return false;
        }

        var bytes = Base64Url.DecodeFromChars(key);
        using var verifier = ECDsa.Create();
        verifier.ImportSubjectPublicKeyInfo(bytes, out var read);
        return read == bytes.Length && verifier.ExportParameters(false).Curve.Oid.Value == ECCurve.NamedCurves.nistP256.Oid.Value;
    }

    public static ServerOffer Reconcile(ServerOffer incoming, ServerOffer? previous, ServiceTarget point,
        DateTimeOffset now, string? clientKey = null)
    {
        ArgumentNullException.ThrowIfNull(incoming);
        ArgumentNullException.ThrowIfNull(point);
        if (!incoming.Ours || (!incoming.Features.ContainsKey(Feature) && !incoming.Features.ContainsKey(Access)
            && !incoming.Features.ContainsKey(VpnFeature)
            && previous?.Features.ContainsKey(Feature) != true))
        {
            return incoming;
        }

        var next = Read(incoming, now);
        var held = previous is null ? null : Read(previous, now);
        if (next is not null && next.ServerKey == point.ServerKey && (clientKey is null || next.ClientKey == clientKey)
            && (held is null || next.Issuer == held.Issuer && next.SigningKey == held.SigningKey
                && next.ClientKey == held.ClientKey && next.Revision > held.Revision))
        {
            return incoming;
        }

        var features = new Dictionary<string, JsonElement>(incoming.Features, StringComparer.Ordinal);
        features.Remove(Feature);
        features.Remove(Access);
        features.Remove(VpnFeature);
        if (held is not null && held.ServerKey == point.ServerKey && (clientKey is null || held.ClientKey == clientKey))
        {
            features[Feature] = previous!.Features[Feature];
            if (previous.Features.TryGetValue(Access, out var access))
            {
                features[Access] = access;
            }

            if (previous.Features.TryGetValue(VpnFeature, out var vpn))
            {
                features[VpnFeature] = vpn;
            }
        }

        return new ServerOffer(incoming.Version, incoming.Client, features);
    }
}
