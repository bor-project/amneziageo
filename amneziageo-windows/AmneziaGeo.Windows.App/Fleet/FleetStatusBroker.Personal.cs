using System.Globalization;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App.Fleet;

internal sealed partial class FleetStatusBroker
{
    protected override async Task RecommendAsync(
        BrokerScope scope,
        IReadOnlyList<(string Name, int? Priority)> profiles,
        CancellationToken ct)
    {
        if (profiles.Count == 0)
        {
            return;
        }

        var store = scope.Store;
        var slots = await PersonalPriorities.ResolveAsync(store, profiles, ct).ConfigureAwait(false);
        var library = await scope.ConfigRepo.ListAsync(ct).ConfigureAwait(false);
        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (mode.MultiServer && owner.IsOwnedBy(scope.UserRoot, scope.Sid))
            {
                fleet.Recommend(slots, library);
            }
            else
            {
                await EditStoredSetAsync(store, set => set.Recommend(slots, library), ct).ConfigureAwait(false);
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private Task RememberPriorityAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        var scope = CurrentScope;
        if (!owner.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            return Task.CompletedTask;
        }

        return PersonalPriorities.RememberAsync(scope.Store, fleet, names, ct);
    }

    protected override bool AwaitingReplacement => mode.MultiServer ? fleet.HoldingWithdrawal : base.AwaitingReplacement;

    protected override async Task ResumeAsync(
        BrokerScope scope,
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<PersonalSlot> backups,
        CancellationToken ct)
    {
        if (!mode.MultiServer)
        {
            await base.ResumeAsync(scope, source, backups, ct).ConfigureAwait(false);
            return;
        }

        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (owner.IsOwnedBy(scope.UserRoot, scope.Sid))
            {
                fleet.ResumeBackup(source, backups);
            }
        }
        finally
        {
            _connectGate.Release();
        }
    }

    protected override async Task WithdrawAsync(
        BrokerScope scope,
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<string> names,
        IReadOnlyList<PersonalSlot> backups,
        IReadOnlySet<string> guarded,
        CancellationToken ct)
    {
        var store = scope.Store;
        if (!mode.MultiServer || !owner.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            await EditStoredSetAsync(store, set => set.Withdraw(names, backups, guarded, source), ct).ConfigureAwait(false);
            await base.WithdrawAsync(scope, source, names, backups, guarded, ct).ConfigureAwait(false);
            return;
        }

        fleet.Withdraw(names, backups, guarded, source);
        var selected = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct).ConfigureAwait(false);
        if (selected is not null && names.Contains(selected))
        {
            await store.SetSettingAsync(AgentControl.SelectedTargetKey, string.Empty, ct).ConfigureAwait(false);
        }

        if (Control.Target is { } target && names.Contains(target))
        {
            Control.ClearTarget();
        }
    }
}

internal static class PersonalPriorities
{
    internal static string? First(IReadOnlyList<PersonalSlot> slots)
    {
        var chain = slots.Where(item => item.LocalSlot is null && item.Priority.HasValue)
            .OrderBy(item => item.Priority).Select(item => item.Name).ToList();
        foreach (var item in slots.Where(profile => profile.LocalSlot > 0).OrderBy(profile => profile.LocalSlot))
        {
            var slot = item.LocalSlot.GetValueOrDefault();
            var position = Math.Min(slot - 1, chain.Count);
            chain.Insert(position, item.Name);
        }

        return chain.FirstOrDefault();
    }

    private static string Key(SubscriptionMember member)
    {
        return $"personal-slot:{member.Issuer}:{member.SourceId}:{member.MemberId}";
    }

    internal static async Task RememberAsync(
        IStateStore store,
        FleetControl fleet,
        IReadOnlyList<string> names,
        CancellationToken ct)
    {
        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        foreach (var member in members)
        {
            if (!member.Present || member.Profile?.Personal is null)
            {
                continue;
            }

            var key = Key(member);
            var prior = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
            if (prior is null && !names.Contains(member.ConfigName))
            {
                continue;
            }

            var slot = fleet.Slot(member.ConfigName);
            var value = slot.ToString(CultureInfo.InvariantCulture);
            if (value != prior)
            {
                await store.SetSettingAsync(key, value, ct).ConfigureAwait(false);
            }
        }
    }

    internal static async Task<IReadOnlyList<PersonalSlot>> ResolveAsync(
        IStateStore store,
        IReadOnlyList<(string Name, int? Priority)> profiles,
        CancellationToken ct)
    {
        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var byName = members.Where(item => item.Present && item.Profile?.Personal is not null).ToLookup(item => item.ConfigName);
        var slots = new List<PersonalSlot>(profiles.Count);
        foreach (var profile in profiles)
        {
            var member = byName[profile.Name].FirstOrDefault();
            if (member is null)
            {
                continue;
            }

            var key = Key(member);
            var held = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
            var manual = int.TryParse(held, NumberStyles.None, CultureInfo.InvariantCulture, out var slot);
            var local = manual ? slot : default(int?);
            var entry = new PersonalSlot(profile.Name, profile.Priority, local)
            {
                PreserveOrder = member.Profile?.Personal?.PreserveOrder == true,
            };
            slots.Add(entry);
        }

        return slots;
    }
}
