using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

/// <summary>
/// Находит доступный основной профиль после автоматического перехода на резерв.
/// </summary>
public sealed class PersonalReconnect
{
    private readonly IStateStore _store;
    private readonly ISubscriptionLibrary _library;
    private (Guid Issuer, Guid Subscription)? _source;

    /// <summary>
    /// ctor
    /// </summary>
    public PersonalReconnect(IStateStore store, ISubscriptionLibrary library)
    {
        _store = store;
        _library = library;
    }

    public void Recovered((Guid Issuer, Guid Subscription) source, int? priority)
    {
        _source = priority is > 0 ? source : null;
    }

    public void Clear()
    {
        _source = null;
    }

    public async Task<string?> PrimaryAsync(
        string? selected,
        bool allowXray,
        CancellationToken ct)
    {
        if (_source is not { } source || selected is null)
        {
            return null;
        }

        var backup = await PersonalRouteSource.FindAsync(_store, selected, ct).ConfigureAwait(false);
        var issuer = source.Issuer.ToString("D");
        var subscription = source.Subscription.ToString("D");
        if (backup is not { Present: true } || backup.Issuer != issuer || backup.SourceId != subscription)
        {
            return null;
        }

        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var owner = subscriptions.FirstOrDefault(one => one.Name == backup.Subscription);
        if (owner?.Personal is not { State: "allowed" } state)
        {
            return null;
        }

        var invitation = PersonalInvitation.Parse(state.Invitation);
        if (invitation.Issuer != source.Issuer || invitation.Subscription != source.Subscription)
        {
            return null;
        }

        var snapshot = PersonalStatus.Restore(invitation, owner, state);
        var members = await _store.ListSubscriptionMembersAsync(owner.Name, ct).ConfigureAwait(false);
        var profiles = PersonalStatus.Profiles(owner.Name, state, snapshot.Manifest, members);
        var primary = profiles.FirstOrDefault(row => row is { Priority: 0, State: "applied" });
        if (primary is null || primary.ConfigName == selected || primary.Protocol == "xray" && !allowXray)
        {
            return null;
        }

        var id = primary.Id.ToString("D");
        var candidate = members.FirstOrDefault(one => one.MemberId == id);
        if (candidate?.Profile?.Personal is not { Priority: 0, Error.Length: 0, PendingRevision.Length: 0 }
            || candidate.Issuer != issuer || candidate.SourceId != subscription
            || !await MatchesAsync(backup, ct).ConfigureAwait(false)
            || !await MatchesAsync(candidate, ct).ConfigureAwait(false))
        {
            return null;
        }

        ct.ThrowIfCancellationRequested();
        return _source == source ? candidate.ConfigName : null;
    }

    public sealed record Backup(string Name, int Priority, (Guid Issuer, Guid Subscription) Source);

    public async Task<IReadOnlyList<Backup>> BackupsAsync(
        string? failed,
        bool allowXray,
        CancellationToken ct)
    {
        if (failed is null)
        {
            return [];
        }

        var member = await PersonalRouteSource.FindAsync(_store, failed, ct).ConfigureAwait(false);
        if (member is not { Present: true, Profile.Personal.Priority: { } priority }
            || !await MatchesAsync(member, ct).ConfigureAwait(false))
        {
            return [];
        }

        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var owner = subscriptions.FirstOrDefault(one => one.Name == member.Subscription);
        if (owner?.Personal is not { State: "allowed" } state)
        {
            return [];
        }

        var invitation = PersonalInvitation.Parse(state.Invitation);
        var issuer = invitation.Issuer.ToString("D");
        var subscription = invitation.Subscription.ToString("D");
        if (member.Issuer != issuer || member.SourceId != subscription)
        {
            return [];
        }

        var snapshot = PersonalStatus.Restore(invitation, owner, state);
        var members = await _store.ListSubscriptionMembersAsync(owner.Name, ct).ConfigureAwait(false);
        var profiles = PersonalStatus.Profiles(owner.Name, state, snapshot.Manifest, members);
        var current = profiles.FirstOrDefault(profile => profile.Id.ToString("D") == member.MemberId);
        if (current is not { State: "applied" } || current.Priority != priority)
        {
            return [];
        }

        var backups = new List<Backup>();
        foreach (var profile in profiles.OrderBy(profile => profile.Priority))
        {
            if (profile.State != "applied" || profile.Priority is not { } next || next <= priority
                || profile.Protocol == "xray" && !allowXray)
            {
                continue;
            }

            var id = profile.Id.ToString("D");
            var candidate = members.FirstOrDefault(one => one.MemberId == id);
            if (candidate is not { Present: true, Profile.Personal: { Error.Length: 0, PendingRevision.Length: 0 } access }
                || access.Priority != next || candidate.Issuer != issuer || candidate.SourceId != subscription
                || candidate.ConfigName == failed || !await MatchesAsync(candidate, ct).ConfigureAwait(false))
            {
                continue;
            }

            var source = (invitation.Issuer, invitation.Subscription);
            var backup = new Backup(candidate.ConfigName, next, source);
            backups.Add(backup);
        }

        return backups;
    }

    private async Task<bool> MatchesAsync(SubscriptionMember member, CancellationToken ct)
    {
        if (member.Profile?.Personal is not { CredentialHash.Length: > 0, InstallingHash.Length: 0 } access)
        {
            return false;
        }

        var text = await _library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
        return text is not null && SubscriptionMerge.PersonalIdentity(text) == access.CredentialHash;
    }
}
