using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private sealed record LocalProfile(
        string Name,
        string Text,
        string Identity,
        Subscription? Source,
        SubscriptionMember? Member,
        XraySignedTicket? Ticket)
    {
        public override string ToString() => Name;
    }

    private async Task AdoptProfilesAsync(
        PersonalRun run,
        PersonalManifest manifest,
        string? selected,
        CancellationToken ct)
    {
        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var known = members.Where(row => row.Subscription == run.Current.Name)
            .Select(row => row.MemberId).ToHashSet(StringComparer.Ordinal);
        var pending = manifest.Items.Where(row => row is { State: "ready", LegacyMember: not null }
            && !known.Contains(row.Id.ToString("D")) && (!run.Request.Selective || row.Id.ToString("D") == selected)
            && (row.Protocol != "xray" || run.Request.AllowXray && PersonalXrayEnabled)).ToArray();
        if (pending.Length == 0)
        {
            return;
        }

        var local = await LocalProfilesAsync(members, ct).ConfigureAwait(false);
        var changes = new List<PersonalAdoption>();
        var invitation = PersonalInvitation.Parse(run.Current.Personal!.Invitation);
        foreach (var item in pending)
        {
            var file = await ReadPersonalFileAsync(run, item, null, ct).ConfigureAwait(false);
            var decoded = DecodePersonalFile(item, file, null, manifest, invitation.Endpoint);
            var candidate = MatchLegacyProfile(invitation, local, item, file, decoded);
            if (candidate is null)
            {
                run.Files[item.Id] = file;
                continue;
            }

            var hash = ConfigurationRevision.Of(candidate.Text);
            var routes = await ReadRoutesAsync(run, item, null, ct).ConfigureAwait(false);
            if (OfferedRoutes.Required(decoded) && item.Routes is not { State: "ready" })
            {
                throw InvalidSnapshot();
            }

            var policy = ReadSettings(manifest, item, null);
            var profile = InstalledProfile(manifest, item, candidate.Text, file, hash, true, routes, policy);
            var target = new SubscriptionMember(run.Current.Name, profile.Id, candidate.Name) { Profile = profile };
            var change = new PersonalAdoption(target, candidate.Source, candidate.Member);
            changes.Add(change);
        }

        if (changes.Count == 0)
        {
            return;
        }

        foreach (var change in changes)
        {
            var name = change.Target.ConfigName;
            var text = await library.TextAsync(name, ct).ConfigureAwait(false);
            if (text is null || ConfigurationRevision.Of(text) != change.Target.Profile!.AppliedHash)
            {
                throw StaleSnapshot();
            }
        }

        if (store is not IPersonalAdoptionStore adopter
            || !await adopter.AdoptAsync(run.Current, changes, ct).ConfigureAwait(false))
        {
            throw AdoptionConflict();
        }

        foreach (var change in changes)
        {
            await ConfigurationUpdates.ClearAsync(store, change.Target.ConfigName, ct).ConfigureAwait(false);
            var access = change.Target.Profile?.Personal;
            var settingsChanged = access is { SettingsPayload.Length: > 0 };
            if (settingsChanged || access is { RoutePayload.Length: > 0 })
            {
                await RoutesChangedAsync(run, change.Target.ConfigName, ct, settingsChanged).ConfigureAwait(false);
            }
        }
    }

    private async Task<List<LocalProfile>> LocalProfilesAsync(
        IReadOnlyList<SubscriptionMember> members,
        CancellationToken ct)
    {
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var sources = subscriptions.ToDictionary(row => row.Name, StringComparer.Ordinal);
        var attached = members.ToLookup(row => row.ConfigName, StringComparer.Ordinal);
        var names = await library.NamesAsync(ct).ConfigureAwait(false);
        var result = new List<LocalProfile>();
        foreach (var name in names)
        {
            var text = await library.TextAsync(name, ct).ConfigureAwait(false);
            if (text is null)
            {
                continue;
            }

            var member = attached[name].FirstOrDefault();
            var source = member is null ? null : sources.GetValueOrDefault(member.Subscription);
            var identity = SubscriptionMerge.PersonalIdentity(text);
            var ticket = XrayClientProfile.IsConfig(text)
                ? await XrayOrigin.ReadAsync(store, name, ct, text).ConfigureAwait(false) : null;
            var candidate = new LocalProfile(name, text, identity, source, member, ticket);
            result.Add(candidate);
        }

        return result;
    }

    private static LocalProfile? MatchLegacyProfile(
        PersonalInvitation invitation,
        IReadOnlyList<LocalProfile> local,
        PersonalItem item,
        string file,
        string decoded)
    {
        var xray = item.Protocol == "xray";
        var variants = xray ? file.Split('\n') : [decoded];
        var identities = variants.Select(SubscriptionMerge.PersonalIdentity).ToHashSet(StringComparer.Ordinal);
        if (identities.Contains(string.Empty))
        {
            throw InvalidSnapshot();
        }

        var issuer = invitation.Issuer.ToString("D");
        var match = default(LocalProfile);
        foreach (var candidate in local)
        {
            var source = candidate.Source;
            var member = candidate.Member;
            var ticket = candidate.Ticket;
            var sameOrigin = source is not null && Uri.TryCreate(source.Url, UriKind.Absolute, out var address)
                && address.Scheme == Uri.UriSchemeHttps && address.UserInfo.Length == 0
                && address.Authority == invitation.Endpoint.Authority;
            var identifies = ticket?.Issuer == invitation.Issuer && ticket.Member == item.LegacyMember
                || member?.MemberId == item.LegacyMember && (sameOrigin || member?.Issuer == issuer);
            var known = identities.Contains(candidate.Identity);
            if (!identifies && !known)
            {
                continue;
            }

            if (match is not null || !known || !Eligible(candidate, item, issuer, sameOrigin))
            {
                throw AdoptionConflict();
            }

            if (ticket is not null && (ticket.Issuer != invitation.Issuer || ticket.SigningKey != invitation.SigningKey
                || ticket.Member != item.LegacyMember))
            {
                throw AdoptionConflict();
            }

            var same = xray ? MatchesXrayVariant(candidate.Text, variants) : MatchesPeer(candidate.Text, decoded);
            if (!same)
            {
                throw AdoptionConflict();
            }

            match = candidate;
        }

        return match;
    }

    private static bool Eligible(
        LocalProfile candidate,
        PersonalItem item,
        string issuer,
        bool sameOrigin)
    {
        var member = candidate.Member;
        if (member is null)
        {
            return true;
        }

        if (candidate.Source is not { Personal: null } source || !member.Present
            || member.Issuer.Length > 0 && member.Issuer != issuer || !sameOrigin && candidate.Ticket is null)
        {
            return false;
        }

        if (member.MemberId.Length > 0)
        {
            return member.MemberId == item.LegacyMember;
        }

        return source.FromHello && member.Remark == SubscriptionMerge.KeyRemark(candidate.Text);
    }

    private static bool MatchesXrayVariant(string current, string[] variants)
    {
        var fingerprint = XrayHelloVerifier.Fingerprint(current);
        return fingerprint.Length > 0 && variants.Any(link => XrayHelloVerifier.Fingerprint(link) == fingerprint);
    }

    private static bool MatchesPeer(string current, string decoded)
    {
        var local = ConfigServices.Target(current);
        var remote = ConfigServices.Target(decoded);
        return local is not null && remote is not null && local.PrivateKey == remote.PrivateKey
            && local.ServerKey == remote.ServerKey && local.Host.Equals(remote.Host, StringComparison.OrdinalIgnoreCase)
            && ConfigServices.EndpointPort(current) == ConfigServices.EndpointPort(decoded);
    }

    private static InvalidOperationException AdoptionConflict() => new(SubscriptionEntry.AdoptionConflict);
}
