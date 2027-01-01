using System.Text.Json;
using System.Text.Json.Serialization;

namespace AmneziaGeo.Decl;

public sealed record SubscriptionSyncRequest(
    string Format,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Revision = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] Guid? Subscription = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Routing = null,
    [property: JsonIgnore(Condition = JsonIgnoreCondition.WhenWritingNull)] string? Protocol = null)
{
    public const string Mixed = "mixed-v1";
    public const string Personal = "personal-v2";
}

public sealed record SubscriptionSyncOffer(
    string Format,
    string State,
    string[] Managed,
    string? Revision = null,
    string? Url = null)
{
    public const string Feature = "subscriptionSync";

    internal static SubscriptionSyncOffer? Read(JsonElement element)
    {
        var offer = XraySignedMessage.Parse<SubscriptionSyncOffer>(element);
        if (offer is not { Format: SubscriptionSyncRequest.Mixed or SubscriptionSyncRequest.Personal }
            || offer.Managed is not { Length: <= 8 }
            || offer.Format == SubscriptionSyncRequest.Personal && offer.Url is not null)
        {
            return null;
        }

        return offer.State switch
        {
            "current" or "changed" when offer.Revision is { } revision
                && SubscriptionCodec.IsRevision(revision, 32) => offer,
            "check" when offer.Revision is null && offer.Managed.Length == 0 => offer,
            _ => null
        };
    }

    public bool Manages(string feature) => Managed.Contains(feature, StringComparer.Ordinal);
}

public sealed record PersonalHelloAccess(Uri Endpoint, string Token, string Installation, string Hardware)
{
    public bool Accepts(Uri target) => target.Scheme == Uri.UriSchemeHttps && target.IdnHost == Endpoint.IdnHost
        && target.Port == Endpoint.Port && target.UserInfo.Length == 0 && target.Fragment.Length == 0;

    public override string ToString() => nameof(PersonalHelloAccess);
}
