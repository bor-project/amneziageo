using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Windows.App.Fleet;

namespace AmneziaGeo.Windows.App;

internal partial class AgentStatusBroker
{
    private bool Owns(BrokerScope scope) => activeScope.IsOwnedBy(scope.UserRoot, scope.Sid);

    private sealed partial class ScopeLibrary : IPersonalRuntime, IPersonalPriorities, IPersonalRecovery
    {
        public bool IsRunning(string name) => owner.Owns(scope) && owner.IsRunningMember(name);

        public Task RecommendAsync(
            IReadOnlyList<(string Name, int? Priority)> profiles,
            CancellationToken ct)
        {
            return owner.RecommendAsync(scope, profiles, ct);
        }

        public async Task ResumeAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            if (backups.Count == 0 || !owner.Owns(scope) || !owner.AwaitingReplacement)
            {
                return;
            }

            var usable = await AvailableAsync(backups, ct).ConfigureAwait(false);
            await owner.ResumeAsync(scope, source, usable, ct).ConfigureAwait(false);
        }

        private async Task<IReadOnlyList<PersonalSlot>> AvailableAsync(
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            var slots = await PersonalPriorities.ResolveAsync(scope.Store, backups, ct).ConfigureAwait(false);
            var usable = new List<PersonalSlot>();
            foreach (var slot in slots)
            {
                var config = await scope.Store.GetConfigTextAsync(slot.Name, ct).ConfigureAwait(false);
                if (config is not null && (XrayProcess.Available || !XrayClientProfile.IsConfig(config)))
                {
                    usable.Add(slot);
                }
            }

            return usable;
        }

        public async Task WithdrawAsync(
            (Guid Issuer, Guid Subscription) source,
            IReadOnlyList<string> names,
            IReadOnlyList<(string Name, int? Priority)> backups,
            CancellationToken ct)
        {
            if (scope.Store is not IPersonalProfileStore profiles)
            {
                throw new InvalidOperationException("Personal profile storage unavailable");
            }

            var guarded = new HashSet<string>(StringComparer.Ordinal);
            foreach (var name in names)
            {
                var options = await scope.Store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
                if (options?.HoldTraffic != false)
                {
                    guarded.Add(name);
                }
            }

            var remaining = backups.Where(entry => !names.Contains(entry.Name)).ToArray();
            var usable = await AvailableAsync(remaining, ct).ConfigureAwait(false);

            ct.ThrowIfCancellationRequested();
            var token = CancellationToken.None;
            var selections = VpnNodeSelections.For(scope.Store);
            foreach (var name in names)
            {
                await profiles.WithdrawConfigAsync(name, token).ConfigureAwait(false);
                selections.Clear(name);
                await scope.Store.RemoveTunnelStateAsync(name, token).ConfigureAwait(false);
            }

            await owner.WithdrawAsync(scope, source, names, usable, guarded, token).ConfigureAwait(false);
        }
    }

    protected virtual Task RecommendAsync(
        BrokerScope scope,
        IReadOnlyList<(string Name, int? Priority)> profiles,
        CancellationToken ct)
    {
        return Task.CompletedTask;
    }

    protected virtual bool AwaitingReplacement => control.HoldingWithdrawal;

    protected virtual async Task ResumeAsync(
        BrokerScope scope,
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<PersonalSlot> backups,
        CancellationToken ct)
    {
        var backup = PersonalPriorities.First(backups);
        if (backup is null || !Owns(scope) || !control.Resume(source, backup))
        {
            return;
        }

        if (control.Target == backup)
        {
            await scope.Store.SetSettingAsync(AgentControl.SelectedTargetKey, backup, ct).ConfigureAwait(false);
        }

        await scope.Store.SetSettingAsync("last-owner-target", backup, ct).ConfigureAwait(false);
    }

    protected virtual async Task WithdrawAsync(
        BrokerScope scope,
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<string> names,
        IReadOnlyList<PersonalSlot> backups,
        IReadOnlySet<string> guarded,
        CancellationToken ct)
    {
        var selected = await scope.Store.GetSettingAsync(AgentControl.SelectedTargetKey, ct).ConfigureAwait(false);
        var running = Owns(scope) && control.Running ? control.RunningTarget : null;
        var replace = running is not null && names.Contains(running);
        var next = replace ? PersonalPriorities.First(backups) : null;
        var current = selected is not null && names.Contains(selected);
        var target = next ?? string.Empty;
        if (current)
        {
            await scope.Store.SetSettingAsync(AgentControl.SelectedTargetKey, target, ct).ConfigureAwait(false);
        }

        if (!Owns(scope))
        {
            return;
        }

        if (replace)
        {
            var hold = guarded.Contains(running!);
            control.Withdraw(running!, next, hold, source);
            await scope.Store.SetSettingAsync("last-owner-target", target, ct).ConfigureAwait(false);
        }
        else if (control.Target is { } picked && names.Contains(picked))
        {
            control.ClearTarget();
        }
    }
}
