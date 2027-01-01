using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private sealed record CatalogEdit(string Name, string? Before, string After)
    {
        public override string ToString() => Name;
    }

    private sealed record CatalogPlan(
        IReadOnlyList<SubscriptionMember> Members,
        IReadOnlyList<CatalogEdit> Edits,
        IReadOnlyList<string> Missing,
        bool Complete)
    {
        internal IReadOnlyList<(string Name, string Text)> AcceptedProfiles { get; init; } = [];
    }

    internal Task<SubscriptionResult> AdoptAsync(Subscription held, string url, CancellationToken ct)
    {
        var requested = held with
        {
            FromHello = false,
            Url = url,
            CacheScope = string.Empty,
            Revision = string.Empty,
            Offered = held.Url == url ? held.Offered : string.Empty,
        };
        return LockedAsync(() => MergeAsync(requested, null, true, ct, previous: held), ct);
    }

    private async Task<SubscriptionResult> CommitNativeAsync(
        Subscription subscription,
        SubscriptionSnapshot snapshot,
        CancellationToken ct,
        bool first = false,
        string? soleName = null,
        Subscription? previous = null,
        bool preview = false,
        string? onlyConfig = null,
        string? expectedRevision = null,
        string? expectedBase = null)
    {
        var current = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var held = current.SingleOrDefault(item => item.Name == subscription.Name);
        var expected = first ? previous : subscription;
        if (held != expected)
        {
            return Stale();
        }

        var before = snapshot.Baseline;
        var members = await store.ListSubscriptionMembersAsync(subscription.Name, ct).ConfigureAwait(false);
        if (!members.SequenceEqual(before))
        {
            return Stale();
        }

        var now = DateTimeOffset.UtcNow;
        if (snapshot.Unchanged)
        {
            var checkedAt = subscription with { CheckedAt = now, LastError = string.Empty };
            var accepted = await SubscriptionBatch.ReplaceAsync(store, held, checkedAt, before, before, ct).ConfigureAwait(false);
            if (accepted && !preview && snapshot.RevalidatedMixedIndex)
            {
                await ApplyRevalidatedProxiesAsync(snapshot, onlyConfig, ct).ConfigureAwait(false);
            }

            return accepted ? new(0, 0, 0, []) : Stale();
        }

        try
        {
            var plan = await PrepareNativeAsync(subscription, snapshot, soleName, onlyConfig, ct).ConfigureAwait(false);
            if (expectedRevision is not null)
            {
                var wanted = plan.Edits.SingleOrDefault(item => item.Name == onlyConfig);
                if (wanted is not { Before: not null, After: not null }
                    || ConfigurationRevision.Of(wanted.Before) != expectedBase
                    || ConfigurationRevision.Of(wanted.After) != expectedRevision)
                {
                    return Stale();
                }
            }

            var complete = plan.Complete && (!preview || plan.Edits.Count == 0 && plan.Missing.Count == 0);
            var sameScope = subscription.CacheScope == snapshot.CacheScope;
            var keepCatalog = !complete || snapshot.RoutingCatalogRevision is null && sameScope;
            var next = subscription with
            {
                Title = snapshot.Title.Length > 0 ? snapshot.Title : subscription.Title,
                IntervalHours = snapshot.IntervalHours > 0 ? snapshot.IntervalHours : subscription.IntervalHours,
                Upload = snapshot.Usage?.Upload ?? subscription.Upload,
                Download = snapshot.Usage?.Download ?? subscription.Download,
                Total = snapshot.Usage?.Total ?? subscription.Total,
                Expires = snapshot.Usage?.Expires ?? subscription.Expires,
                CheckedAt = now,
                LastError = string.Empty,
                Revision = complete ? snapshot.Revision : subscription.Revision,
                Offered = snapshot.Revision,
                CacheScope = complete ? snapshot.CacheScope : subscription.CacheScope,
                RoutingCatalogRevision = keepCatalog ? subscription.RoutingCatalogRevision : snapshot.RoutingCatalogRevision ?? string.Empty,
                RoutingCatalogPayload = keepCatalog ? subscription.RoutingCatalogPayload : snapshot.RoutingCatalogPayload ?? string.Empty,
            };

            if (preview)
            {
                var after = complete ? plan.Members : before;
                var changed = ChangedSettings(before, after);
                var result = new SubscriptionResult(0, changed.Count, 0, changed);
                var catalogChanged = subscription.RoutingCatalogRevision != next.RoutingCatalogRevision;
                var outcome = await WithRoutingAsync(result, before, after, catalogChanged, ct).ConfigureAwait(false);
                if (!await SubscriptionBatch.ReplaceAsync(store, held, next, before, after, ct).ConfigureAwait(false))
                {
                    return Stale();
                }

                foreach (var member in before.Where(one => one.Present))
                {
                    var edit = plan.Edits.SingleOrDefault(item => item.Name == member.ConfigName);
                    if (edit is { Before: not null, After: not null })
                    {
                        await ConfigurationUpdates.SaveAsync(store, edit.Name, edit.Before, edit.After, ct).ConfigureAwait(false);
                    }
                    else
                    {
                        await ConfigurationUpdates.ClearAsync(store, member.ConfigName, ct).ConfigureAwait(false);
                    }
                }
                return outcome;
            }

            return await WriteNativeAsync(held, next, snapshot, plan, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or InvalidOperationException or WgConfigFormatException)
        {
            var reason = ex switch
            {
                IOException => "configuration-update-write-failed",
                InvalidOperationException { Message: "configuration-update-stale" } => "configuration-update-stale",
                _ => "configuration-update-invalid",
            };
            return new(0, 0, 0, [], reason);
        }
    }

    private async Task ApplyRevalidatedProxiesAsync(
        SubscriptionSnapshot snapshot,
        string? onlyConfig,
        CancellationToken ct)
    {
        var catalog = TransportProxyCatalog.For(store);
        foreach (var member in snapshot.Baseline)
        {
            if (!member.Present || onlyConfig is not null && onlyConfig != member.ConfigName
                || !snapshot.ConfigsBefore.TryGetValue(member.ConfigName, out var baseline)
                || baseline.Text is not { } text || member.Profile is not { AppliedHash.Length: 64 } profile
                || ConfigurationRevision.Of(text) != profile.AppliedHash)
            {
                continue;
            }

            var installed = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
            if (SubscriptionMerge.SameText(installed, text))
            {
                await catalog.ApplySubscriptionAsync(member.ConfigName, text, ct).ConfigureAwait(false);
            }
        }
    }

    private async Task<CatalogPlan> PrepareNativeAsync(
        Subscription subscription,
        SubscriptionSnapshot snapshot,
        string? soleName,
        string? onlyConfig,
        CancellationToken ct)
    {
        var before = snapshot.Baseline;
        var existing = await library.NamesAsync(ct).ConfigureAwait(false);
        var taken = new HashSet<string>(existing, StringComparer.OrdinalIgnoreCase);
        var all = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var attached = all.Select(item => item.ConfigName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        taken.UnionWith(attached);
        var unmatched = before.ToList();
        var after = new List<SubscriptionMember>();
        var changes = new List<CatalogEdit>();
        var missing = new List<string>();
        var acceptedProfiles = new List<(string Name, string Text)>();
        var complete = true;
        var publisher = new Uri(subscription.Url);
        var entries = snapshot.Profiles;
        for (var index = 0; index < entries.Count; index++)
        {
            var item = snapshot.Configs[index];
            var profile = entries[index];
            var prior = unmatched.SingleOrDefault(one => one.MemberId == profile.Id);
            if (prior is null)
            {
                var legacy = unmatched.Where(one => one.MemberId.Length == 0 && one.Present
                    && snapshot.ConfigsBefore.TryGetValue(one.ConfigName, out var baseline)
                    && MatchesProfile(baseline.Text, profile, item.ConfText)).ToArray();
                prior = legacy.Length == 1 ? legacy[0] : null;
            }

            if (prior is not null)
            {
                unmatched.Remove(prior);
            }

            var name = prior?.ConfigName;
            if (name is null && profile.Variants.Length > 0 && !subscription.FromHello)
            {
                foreach (var candidate in existing.Where(value => !attached.Contains(value)))
                {
                    var value = await library.TextAsync(candidate, ct).ConfigureAwait(false);
                    if (value is null || !MatchesProfile(value, profile, item.ConfText))
                    {
                        continue;
                    }
                    var ticket = await XrayOrigin.ReadAsync(store, candidate, ct, value).ConfigureAwait(false);
                    if (ticket?.Member == profile.Id)
                    {
                        name = candidate;
                        break;
                    }
                }
            }

            if (name is null)
            {
                var proposal = entries.Count == 1 && !string.IsNullOrWhiteSpace(soleName) ? soleName : item.Name;
                var label = ProfileName(proposal, profile.Id);
                name = SubscriptionMerge.Unique(label, taken);
            }

            attached.Add(name);
            taken.Add(name);
            var current = await library.TextAsync(name, ct).ConfigureAwait(false);
            if (prior?.Profile is { } stored && current is not null
                && !MatchesBoundProfile(current, stored, prior.Present, item.ConfText))
            {
                throw StaleSnapshot();
            }

            var text = profile.Variants.Length > 0
                ? SelectVariant(profile.Variants, current, profile.Allowed, profile.Id, publisher)
                : item.ConfText;
            ProfileImport.Validate(text);
            var fingerprint = ConfigurationRevision.Of(text);
            profile = profile with { InitialHash = string.Empty, AppliedHash = fingerprint };
            var changed = !SubscriptionMerge.SameText(current, text);
            if (onlyConfig is not null && onlyConfig != name
                && (changed || prior is null || !prior.Present || prior.Profile != profile))
            {
                complete = false;
                if (prior is not null)
                {
                    after.Add(prior);
                }
                continue;
            }

            if (changed)
            {
                var edit = new CatalogEdit(name, current, text);
                changes.Add(edit);
            }
            var member = new SubscriptionMember(subscription.Name, profile.Id, name) { Profile = profile };
            after.Add(member);
            if (onlyConfig is null || onlyConfig == name)
            {
                acceptedProfiles.Add((name, text));
            }
        }

        foreach (var removed in unmatched)
        {
            if (removed.Present && (removed.Profile is null || removed.Issuer.Length > 0 && subscription.FromHello))
            {
                throw StaleSnapshot();
            }
            if (!removed.Present || onlyConfig is not null)
            {
                after.Add(removed);
                complete &= !removed.Present;
                continue;
            }

            var stored = removed.Profile!;
            var retained = new SubscriptionProfile(stored.Id, stored.Position) { AppliedHash = stored.AppliedHash };
            var absent = removed with { Present = false, Profile = retained };
            after.Add(absent);
            missing.Add(removed.ConfigName);
        }

        if (!complete && snapshot.RoutingCatalogRevision is { } catalog && catalog != subscription.RoutingCatalogRevision)
        {
            KeepPresetAssignments(before, after);
        }

        return new CatalogPlan(after, changes, missing, complete) { AcceptedProfiles = acceptedProfiles };
    }

    internal static bool MatchesBoundProfile(
        string current,
        SubscriptionProfile stored,
        bool present,
        string text)
    {
        var baseline = stored.AppliedHash.Length == 0 ? stored.InitialHash : stored.AppliedHash;
        if (baseline.Length == 0)
        {
            return present;
        }

        return ConfigurationRevision.Of(current) == baseline || MatchesProfile(current, stored, text);
    }

    internal static bool MatchesProfile(string? text, SubscriptionProfile profile, string decoded)
    {
        if (text is null || profile.Variants.Length == 0)
        {
            return SubscriptionMerge.SameText(text, decoded);
        }

        return profile.MatchesVariant(text);
    }

    private static string ProfileName(string? name, string fallback)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            return fallback;
        }

        var chars = name.Trim().Take(96).Select(ch => char.IsLetterOrDigit(ch) || ch is '.' or '_' or '-' ? ch : '-').ToArray();
        var value = new string(chars).Trim('.', '-');
        return value.Length > 0 ? value : fallback;
    }

    private async Task<SubscriptionResult> WriteNativeAsync(
        Subscription? held,
        Subscription next,
        SubscriptionSnapshot snapshot,
        CatalogPlan plan,
        CancellationToken ct)
    {
        var added = plan.Edits.Count(edit => edit.Before is null);
        var rewritten = plan.Edits.Where(edit => edit.Before is not null).ToArray();
        var settings = ChangedSettings(snapshot.Baseline, plan.Members);
        var changed = rewritten.Select(edit => edit.Name).Union(settings, StringComparer.Ordinal).ToArray();
        var dialChanges = rewritten.Where(edit => !SubscriptionMerge.OnlyProxyOrderOrDefaultChanged(edit.Before!, edit.After))
            .Select(edit => edit.Name).ToHashSet(StringComparer.Ordinal);
        var reconnect = changed.Where(name => dialChanges.Contains(name) || settings.Contains(name)).ToArray();
        var result = new SubscriptionResult(added, changed.Length, plan.Missing.Count, changed) { Reconnect = reconnect };
        var catalogChanged = held?.RoutingCatalogRevision != next.RoutingCatalogRevision;
        var outcome = await WithRoutingAsync(result, snapshot.Baseline, plan.Members, catalogChanged, ct).ConfigureAwait(false);
        var leases = new List<IDisposable>();
        var applied = new Stack<CatalogEdit>();
        var committed = false;
        try
        {
            foreach (var edit in plan.Edits.OrderBy(one => one.Name, StringComparer.Ordinal))
            {
                if (edit.Before is null || !XrayClientProfile.IsConfig(edit.After))
                {
                    continue;
                }

                var generation = snapshot.ConfigsBefore.TryGetValue(edit.Name, out var item)
                    ? item.Generation : ServerOfferStore.CacheGeneration(store, edit.Name);
                var lease = await ServerOfferStore.EnterCacheWriteAsync(store, edit.Name, generation, ct).ConfigureAwait(false);
                if (lease is null)
                {
                    return Stale();
                }
                leases.Add(lease);
            }

            foreach (var (config, baseline) in snapshot.ConfigsBefore)
            {
                if (ServerOfferStore.CacheGeneration(store, config) != baseline.Generation
                    || await library.TextAsync(config, ct).ConfigureAwait(false) != baseline.Text)
                {
                    return Stale();
                }
            }

            foreach (var edit in plan.Edits)
            {
                ct.ThrowIfCancellationRequested();
                if (await library.TextAsync(edit.Name, ct).ConfigureAwait(false) != edit.Before)
                {
                    return Stale();
                }

                await WriteTextAsync(edit.Name, edit.Before, edit.After).ConfigureAwait(false);
                applied.Push(edit);
                if (edit is { Before: not null, After: not null } && XrayClientProfile.IsConfig(edit.After))
                {
                    await XrayOrigin.UpdateLinkAsync(store, edit.Name, edit.Before, edit.After, ct).ConfigureAwait(false);
                }
            }

            committed = await SubscriptionBatch.ReplaceAsync(store, held, next, snapshot.Baseline, plan.Members, ct).ConfigureAwait(false);
            if (!committed)
            {
                return Stale();
            }
        }
        finally
        {
            try
            {
                if (!committed)
                {
                    while (applied.TryPop(out var edit))
                    {
                        await WriteTextAsync(edit.Name, edit.After, edit.Before).ConfigureAwait(false);
                        if (edit is { Before: not null, After: not null } && XrayClientProfile.IsConfig(edit.After))
                        {
                            await XrayOrigin.UpdateLinkAsync(store, edit.Name, edit.After, edit.Before, CancellationToken.None).ConfigureAwait(false);
                        }
                    }
                }
            }
            finally
            {
                foreach (var lease in leases)
                {
                    lease.Dispose();
                }
            }
        }

        foreach (var name in plan.Missing)
        {
            if (snapshot.ConfigsBefore.TryGetValue(name, out var baseline))
            {
                await ServerOfferStore.ResetIfCurrentAsync(store, name, baseline.Generation, CancellationToken.None).ConfigureAwait(false);
            }
            await ConfigurationUpdates.ClearAsync(store, name, CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var edit in plan.Edits)
        {
            if (dialChanges.Contains(edit.Name) && !XrayClientProfile.IsConfig(edit.After))
            {
                await ServerOfferStore.ResetAsync(store, edit.Name, CancellationToken.None).ConfigureAwait(false);
            }

            await ConfigurationUpdates.ClearAsync(store, edit.Name, CancellationToken.None).ConfigureAwait(false);
        }

        await ApplyProxyCatalogsAsync(plan.AcceptedProfiles, CancellationToken.None).ConfigureAwait(false);
        return outcome;
    }

    private Task WriteTextAsync(string name, string? before, string? after)
    {
        if (after is null)
        {
            return library.DropAsync(name, CancellationToken.None);
        }

        return before is null
            ? library.AddAsync(name, after, CancellationToken.None)
            : library.EditAsync(name, after, CancellationToken.None);
    }
}
