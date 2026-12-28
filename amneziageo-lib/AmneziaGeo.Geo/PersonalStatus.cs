using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

internal static class PersonalStatus
{
    internal static PersonalSnapshot Restore(
        PersonalInvitation invitation,
        Subscription held,
        PersonalSubscriptionState data)
    {
        var bytes = Encoding.UTF8.GetBytes(data.Envelope);
        var prior = PersonalCodec.Verify(invitation, bytes, held.Offered, data.Device, data.Version, held.Offered);
        if (prior.Version != data.Version || prior.State != data.State || held.Url != invitation.Endpoint.AbsoluteUri)
        {
            throw new InvalidOperationException("configuration-update-stale");
        }

        return new PersonalSnapshot(prior, data.Envelope, held.Offered);
    }

    internal static PersonalSubscriptionEntry? Read(Subscription source, IReadOnlyList<SubscriptionMember> members)
    {
        if (source.Personal is not { } state)
        {
            return null;
        }

        var invitation = PersonalInvitation.Parse(state.Invitation);
        var snapshot = Restore(invitation, source, state);
        var profiles = new List<PersonalProfileEntry>();
        var applied = state.AppliedAt?.ToUnixTimeSeconds() ?? 0;
        var errors = JsonSerializer.Deserialize<Dictionary<Guid, string>>(state.ItemErrors) ?? [];
        var remaining = members.Where(one => one.Subscription == source.Name)
            .ToDictionary(one => one.MemberId, StringComparer.Ordinal);
        foreach (var item in snapshot.Manifest.Items)
        {
            var id = item.Id.ToString("D");
            remaining.Remove(id, out var member);
            var held = member?.Profile?.Personal;
            var name = member?.ConfigName ?? item.Name;
            var error = errors.GetValueOrDefault(item.Id, string.Empty);
            var status = error.Length > 0 ? "failed"
                : item.State == "pending" ? "pending"
                : member?.Present != true || held is null ? "available"
                : held.PendingRevision == item.Revision ? "staged"
                : held.Generation == item.Generation && held.Revision == item.Revision ? "applied"
                : "available";
            var row = new PersonalProfileEntry(item.Id, name, item.Protocol, status, item.Priority, error);
            profiles.Add(row);
        }

        foreach (var member in remaining.Values)
        {
            if (member.Profile?.Personal is { } held && Guid.TryParse(member.MemberId, out var id))
            {
                var status = member.Present ? "retained" : "withdrawn";
                var row = new PersonalProfileEntry(id, member.ConfigName, held.Protocol, status, held.Priority, string.Empty);
                profiles.Add(row);
            }
        }

        return new PersonalSubscriptionEntry(
            state.State, state.Version, state.AppliedVersion, state.ReportedVersion, applied, profiles);
    }
}
