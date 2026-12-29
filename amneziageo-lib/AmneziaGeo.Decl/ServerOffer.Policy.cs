using System.Text.Json;

namespace AmneziaGeo.Decl;

public sealed partial class ServerOffer
{
    private ProfilePolicy? _policy;

    public ProfilePolicy? Policy => _policy ??= Arguments(ProfilePolicy.Feature) is { } raw
        ? ProfilePolicy.Read(raw) : null;

    public bool PolicyPending => Features.ContainsKey(ProfilePolicy.Pending);

    internal ServerOffer WithPolicy(ProfilePolicy? policy, bool pending)
    {
        if (policy is null && !pending && !Features.ContainsKey(ProfilePolicy.Feature) && !PolicyPending)
        {
            return this;
        }

        var features = _features.ToDictionary(StringComparer.Ordinal);
        features.Remove(ProfilePolicy.Feature);
        features.Remove(ProfilePolicy.Pending);
        if (policy is not null)
        {
            features[ProfilePolicy.Feature] = JsonSerializer.SerializeToElement(policy, JsonSerializerOptions.Web);
        }

        if (pending)
        {
            features[ProfilePolicy.Pending] = JsonSerializer.SerializeToElement(new { });
        }

        return new ServerOffer(Version, Client, features) { _policy = policy, _routes = _routes };
    }

    internal ServerOffer ForMember(
        SubscriptionMember member,
        PersonalProfileState state,
        string? text)
    {
        var policy = ProfilePolicy.Decode(state.SettingsPayload);
        var matches = policy is not null && Guid.TryParse(member.Issuer, out var issuer)
            && policy.Matches(issuer, member.MemberId, state.Protocol)
            && text is not null && member.Profile is { } profile
            && (profile.AppliedHash == ConfigurationRevision.Of(text) || profile.MatchesVariant(text));
        var pending = state.SettingsPayload.Length > 0 && !matches || state.Error.Length > 0;
        return WithPolicy(matches ? policy : null, pending);
    }

    public bool SamePolicy(ServerOffer other) => Policy is { } current
        ? current.SameContent(other.Policy) : other.Policy is null;
}
