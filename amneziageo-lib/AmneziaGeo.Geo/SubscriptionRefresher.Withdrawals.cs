using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private async Task WithdrawAsync(
        PersonalRun run,
        PersonalManifest manifest,
        IReadOnlyDictionary<Guid, long> withdrawn,
        CancellationToken ct)
    {
        if (withdrawn.Count == 0)
        {
            return;
        }

        var source = run.Current;
        var before = await store.ListSubscriptionMembersAsync(source.Name, ct).ConfigureAwait(false);
        var after = before.ToArray();
        var names = new List<string>();
        var detached = new HashSet<string>(StringComparer.Ordinal);
        for (var index = 0; index < after.Length; index++)
        {
            var member = after[index];
            if (member.Profile?.Personal is not { } access || !member.Present && access.InstallingHash.Length == 0
                || !Guid.TryParse(member.MemberId, out var id)
                || !withdrawn.TryGetValue(id, out var generation) || generation < access.Generation)
            {
                continue;
            }

            var current = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
            if (current is not null && !BelongsToProfile(access, current))
            {
                detached.Add(member.MemberId);
                continue;
            }

            var retired = new PersonalProfileState(access.Server, access.Protocol, generation, string.Empty, null)
            {
                PreserveOrder = access.PreserveOrder,
            };
            var profile = member.Profile with
            {
                Personal = retired,
                Variants = string.Empty,
                AppliedHash = string.Empty,
            };
            after[index] = member with { Present = false, Profile = profile };
            names.Add(member.ConfigName);
        }

        if (detached.Count > 0)
        {
            after = after.Where(one => !detached.Contains(one.MemberId)).ToArray();
        }
        else if (names.Count == 0)
        {
            return;
        }

        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        if (!subscriptions.Contains(source))
        {
            throw StaleSnapshot();
        }

        if (names.Count > 0 && library is IPersonalRuntime runtime)
        {
            var owner = (manifest.Issuer, manifest.Subscription);
            var backups = await PersonalPrioritiesAsync(manifest, after, ct).ConfigureAwait(false);
            await runtime.WithdrawAsync(owner, names, backups, ct).ConfigureAwait(false);
        }
        else
        {
            foreach (var name in names)
            {
                await library.DropAsync(name, ct).ConfigureAwait(false);
            }
        }

        run.Removed.AddRange(names);
        foreach (var name in names)
        {
            await ConfigurationUpdates.ClearAsync(store, name, CancellationToken.None).ConfigureAwait(false);
            await ServerOfferStore.ResetAsync(store, name, CancellationToken.None).ConfigureAwait(false);
        }

        var saved = await SubscriptionBatch.ReplaceAsync(store, source, source, before, after, CancellationToken.None)
            .ConfigureAwait(false);
        if (!saved)
        {
            throw StaleSnapshot();
        }
    }

    private static bool BelongsToProfile(PersonalProfileState access, string current)
    {
        if (access.InstallingHash.Length > 0 && ConfigurationRevision.Of(current) == access.InstallingHash)
        {
            return true;
        }

        return access.CredentialHash.Length > 0 && access.CredentialHash == SubscriptionMerge.PersonalIdentity(current);
    }

    private async Task<IReadOnlyList<(string Name, int? Priority)>> PersonalPrioritiesAsync(
        PersonalManifest manifest,
        IReadOnlyList<SubscriptionMember> members,
        CancellationToken ct)
    {
        var present = members.Where(one => one.Present).ToDictionary(one => one.MemberId, StringComparer.Ordinal);
        var result = new List<(string Name, int? Priority)>();
        var ordered = manifest.Items.OrderBy(item => !item.Priority.HasValue)
            .ThenBy(item => item.Priority).ThenBy(item => item.Order);
        foreach (var item in ordered)
        {
            var key = item.Id.ToString("D");
            if (present.TryGetValue(key, out var member) && member.Profile?.Personal is { } access)
            {
                var current = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                if (current is null || !BelongsToProfile(access, current))
                {
                    continue;
                }

                result.Add((member.ConfigName, item.Priority));
            }
        }

        return result;
    }
}
