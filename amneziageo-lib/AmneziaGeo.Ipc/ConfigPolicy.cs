using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

public sealed record ConfigPolicyValue(string Id, string Value, bool Required);

public sealed record ConfigPolicy(long Revision, bool Pending, ConfigPolicyValue[] Sections)
{
    public static ConfigPolicy? From(ServerOffer? offer)
    {
        if (offer?.Policy is not { } policy)
        {
            return offer?.PolicyPending == true ? new ConfigPolicy(0, true, []) : null;
        }

        if (policy.Sections.Length == 0 && !offer.PolicyPending)
        {
            return null;
        }

        var values = policy.Sections.Select(section =>
            new ConfigPolicyValue(section.Id, section.Value, section.Required)).ToArray();
        return new ConfigPolicy(policy.Revision, offer.PolicyPending, values);
    }
}
