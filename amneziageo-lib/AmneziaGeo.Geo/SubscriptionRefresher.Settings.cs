using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private static string NativeSettings(
        Source source,
        SubscriptionItem item,
        SubscriptionProfile held)
    {
        if (held.Issuer.Length > 0)
        {
            return string.Empty;
        }

        if (item.ClientSettings is not { } raw)
        {
            return held.NativeSettings.Length == 0 ? string.Empty : throw StaleSnapshot();
        }

        var policy = ProfilePolicy.Read(raw);
        if (source.Address.Scheme != Uri.UriSchemeHttps || source.Address.UserInfo.Length != 0
            || policy is not { Protocol: "xray" } || item.Id != "xray-" + policy.Profile)
        {
            throw InvalidSnapshot();
        }

        var previous = ProfilePolicy.Decode(held.NativeSettings);
        if (!policy.Accepts(previous))
        {
            throw StaleSnapshot();
        }

        return policy.Encode();
    }

    private static IReadOnlyList<string> ChangedSettings(
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after)
    {
        var baseline = before.Where(row => row.Present).ToDictionary(row => row.ConfigName, StringComparer.Ordinal);
        var changed = new List<string>();
        foreach (var member in after)
        {
            if (!member.Present || !baseline.TryGetValue(member.ConfigName, out var prior)
                || prior.Profile?.NativeSettings == member.Profile?.NativeSettings)
            {
                continue;
            }

            var previous = ProfilePolicy.Decode(prior.Profile?.NativeSettings);
            var current = ProfilePolicy.Decode(member.Profile?.NativeSettings);
            if (current is null ? previous is not null : !current.SameContent(previous))
            {
                changed.Add(member.ConfigName);
            }
        }

        return changed;
    }

    private static bool CurrentSettings(PersonalItem item, PersonalProfileState access)
    {
        if (item.ClientSettings is not { } raw)
        {
            return access.SettingsPayload.Length == 0;
        }

        var policy = ProfilePolicy.Read(raw);
        return policy is not null && policy.Encode() == access.SettingsPayload;
    }

    private static ProfilePolicy? ReadSettings(
        PersonalManifest manifest,
        PersonalItem item,
        PersonalProfileState? access)
    {
        var previous = ProfilePolicy.Decode(access?.SettingsPayload);
        if (item.ClientSettings is not { } raw)
        {
            if (previous is not null)
            {
                throw StaleSnapshot();
            }

            return null;
        }

        var id = item.Id.ToString("D");
        var policy = ProfilePolicy.Read(raw);
        if (policy is null || !policy.Matches(manifest.Issuer, id, item.Protocol))
        {
            throw InvalidSnapshot();
        }

        if (!policy.Accepts(previous))
        {
            throw StaleSnapshot();
        }

        return policy;
    }
}
