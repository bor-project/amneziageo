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

        var confirmation = prior.State is "blocked" or "revoked" && data.ReportedVersion < prior.Version
            ? data.PendingConfirmation : null;
        return new PersonalSnapshot(prior, data.Envelope, held.Offered) { Confirmation = confirmation };
    }

    internal static PersonalUsage? RestoreUsage(PersonalSubscriptionState state, PersonalManifest manifest)
    {
        if (state.UsageEnvelope is not { Length: > 0 and <= PersonalUsage.Limit } || manifest.State != "allowed")
        {
            return null;
        }

        var bytes = Encoding.UTF8.GetBytes(state.UsageEnvelope);
        return PersonalUsage.Read(manifest, bytes);
    }

    private static PersonalUsageEntry? Usage(
        Subscription source,
        PersonalSubscriptionState state,
        PersonalManifest manifest)
    {
        if (RestoreUsage(state, manifest) is not { } usage)
        {
            return null;
        }

        var profiles = usage.Profiles.ToDictionary(row => row.Id, row => new PersonalTraffic(row.Download, row.Upload));
        var stale = state.UsageStale || source.LastError is SubscriptionEntry.ConnectionInterrupted
            or SubscriptionEntry.PersonalUnavailable or SubscriptionEntry.PersonalRetryLater;
        return new PersonalUsageEntry(usage.AsOfUtc, usage.Complete, stale, usage.Total, usage.Current, profiles);
    }

    internal static PersonalSubscriptionEntry? Read(Subscription source, IReadOnlyList<SubscriptionMember> members)
    {
        if (source.Personal is not { } state)
        {
            return null;
        }

        var invitation = PersonalInvitation.Parse(state.Invitation);
        var snapshot = Restore(invitation, source, state);
        var applied = state.AppliedAt?.ToUnixTimeSeconds() ?? 0;
        var profiles = Profiles(source.Name, state, snapshot.Manifest, members);
        var history = PersonalHistory.Read(state);
        var usage = Usage(source, state, snapshot.Manifest);
        var success = PersonalHistory.LastSuccess(source);
        return new PersonalSubscriptionEntry(
            state.State, state.Version, state.AppliedVersion, state.ReportedVersion, applied, profiles)
        {
            LastSuccessAt = success?.ToUnixTimeSeconds() ?? 0,
            History = history,
            Usage = usage,
        };
    }

    internal static IReadOnlyList<PersonalProfileEntry> Profiles(
        string subscription,
        PersonalSubscriptionState state,
        PersonalManifest manifest,
        IReadOnlyList<SubscriptionMember> members)
    {
        var profiles = new List<PersonalProfileEntry>();
        var errors = JsonSerializer.Deserialize<Dictionary<Guid, string>>(state.ItemErrors) ?? [];
        var remaining = members.Where(one => one.Subscription == subscription)
            .ToDictionary(one => one.MemberId, StringComparer.Ordinal);
        foreach (var item in manifest.Items)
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
            var row = new PersonalProfileEntry(item.Id, name, item.Protocol, status, item.Priority, error)
            {
                ConfigName = InstalledName(member),
            };
            profiles.Add(row);
        }

        foreach (var member in remaining.Values)
        {
            if (member.Profile?.Personal is { } held && Guid.TryParse(member.MemberId, out var id))
            {
                var status = member.Present ? "retained" : "withdrawn";
                var row = new PersonalProfileEntry(id, member.ConfigName, held.Protocol, status, held.Priority, string.Empty)
                {
                    ConfigName = InstalledName(member),
                };
                profiles.Add(row);
            }
        }

        return profiles;
    }

    private static string InstalledName(SubscriptionMember? member) =>
        member is { Present: true, Profile.Personal.Revision.Length: > 0 } ? member.ConfigName : string.Empty;
}
