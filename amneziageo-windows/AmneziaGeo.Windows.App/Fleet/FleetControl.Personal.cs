using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Windows.App.Fleet;

internal sealed partial class FleetControl
{
    private bool _holdingWithdrawal;
    private (Guid Issuer, Guid Subscription) _withdrawalSource;

    private readonly HashSet<string> _awaitingProfiles = new(StringComparer.Ordinal);
    private readonly HashSet<string> _inactiveProfiles = new(StringComparer.Ordinal);

    internal bool AwaitingProfiles
    {
        get
        {
            lock (_gate)
            {
                return _holdingWithdrawal || _awaitingProfiles.Count > 0;
            }
        }
    }

    internal bool HoldsSubscription((Guid Issuer, Guid Subscription) source)
    {
        lock (_gate)
        {
            return _holdingWithdrawal && _withdrawalSource == source;
        }
    }

    private void ClearRecoveryLocked()
    {
        _awaitingProfiles.Clear();
        _inactiveProfiles.Clear();
        _withdrawalSource = default;
    }

    internal override bool HoldingTraffic => live.Handoff || HoldingWithdrawal;

    internal bool HoldingWithdrawal
    {
        get
        {
            lock (_gate)
            {
                return _holdingWithdrawal;
            }
        }
    }

    internal int Slot(string name)
    {
        lock (_gate)
        {
            return SlotLocked(name);
        }
    }

    internal bool Recommend(
        IReadOnlyList<PersonalSlot> profiles,
        IReadOnlyList<string>? library = null)
    {
        if (profiles.Count == 0)
        {
            return false;
        }

        var roundTrips = live.RoundTrips();
        lock (_gate)
        {
            var previous = _order.ToArray();
            var previousChain = ChainLocked();
            if (library is not null)
            {
                AdoptLocked(library);
            }

            ApplyRecommendationsLocked(profiles);
            var currentChain = ChainLocked();
            if (previous.SequenceEqual(_order) && previousChain.SequenceEqual(currentChain))
            {
                return false;
            }

            _best = ReconsiderLocked(roundTrips);
            TouchLocked();
        }

        Signal();
        return true;
    }

    private void ApplyRecommendationsLocked(IReadOnlyList<PersonalSlot> profiles)
    {
        var inherited = profiles.Where(profile => profile.LocalSlot is null && !profile.PreserveOrder).ToArray();
        var ordered = inherited.OrderBy(profile => profile.Priority ?? int.MaxValue).ToArray();
        var shared = inherited.Select(profile => profile.Name).ToHashSet(StringComparer.Ordinal);
        foreach (var profile in profiles)
        {
            if (!_order.Contains(profile.Name))
            {
                _order.Add(profile.Name);
            }
        }

        var index = 0;
        for (var i = 0; i < _order.Count; i++)
        {
            if (shared.Contains(_order[i]))
            {
                var item = ordered[index++];
                _order[i] = item.Name;
                _roles[item.Name] = item.Priority.HasValue ? TunnelRoles.Reserve : TunnelRoles.Neutral;
            }
        }

        foreach (var item in profiles.Where(profile => profile.LocalSlot.HasValue).OrderBy(profile => profile.LocalSlot))
        {
            _order.Remove(item.Name);
            var slot = item.LocalSlot.GetValueOrDefault();
            _roles[item.Name] = slot > 0 ? TunnelRoles.Reserve : TunnelRoles.Neutral;
            var chain = ChainLocked();
            var position = slot > 0 ? Math.Min(slot - 1, chain.Count) : _order.Count;
            _order.Insert(position, item.Name);
        }

        NormalizeLocked();
    }

    internal bool ResumeBackup(
        (Guid Issuer, Guid Subscription) source,
        IReadOnlyList<PersonalSlot> backups)
    {
        var allowed = backups.Where(item => item.LocalSlot > 0 || item.LocalSlot is null
                && (item.PreserveOrder || item.Priority.HasValue))
            .Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            if (_withdrawalSource != source || (!_holdingWithdrawal && _awaitingProfiles.Count == 0))
            {
                return false;
            }

            var changed = false;
            foreach (var profile in backups)
            {
                if (_awaitingProfiles.Remove(profile.Name) && !_wanted.Contains(profile.Name))
                {
                    AddWantedLocked(profile.Name);
                    changed = true;
                }
            }

            if (_holdingWithdrawal && CarrierLocked() is null)
            {
                var backup = _order.FirstOrDefault(name => allowed.Contains(name)
                    && !_inactiveProfiles.Contains(name) && RoleLocked(name) != TunnelRoles.Neutral);
                if (backup is not null)
                {
                    AddWantedLocked(backup);
                    changed = true;
                }
            }

            if (!_holdingWithdrawal && _awaitingProfiles.Count == 0)
            {
                ClearRecoveryLocked();
            }

            if (!changed)
            {
                return false;
            }

            TouchLocked();
        }

        Signal();
        return true;
    }

    internal bool Withdraw(
        IReadOnlyList<string> names,
        IReadOnlyList<PersonalSlot> backups,
        IReadOnlySet<string> guarded,
        (Guid Issuer, Guid Subscription) source = default)
    {
        var withdrawn = names.ToHashSet(StringComparer.Ordinal);
        var remaining = backups.Where(profile => !withdrawn.Contains(profile.Name)).ToArray();
        var allowed = remaining.Select(item => item.Name).ToHashSet(StringComparer.Ordinal);
        lock (_gate)
        {
            var carrier = CarrierLocked();
            var replace = carrier is not null && withdrawn.Contains(carrier);
            var hold = replace && guarded.Contains(carrier!);
            if (hold)
            {
                if (_withdrawalSource != source)
                {
                    ClearRecoveryLocked();
                }

                _withdrawalSource = source;
                _holdingWithdrawal = true;
            }

            var remember = (hold || _awaitingProfiles.Count > 0) && _withdrawalSource == source;
            var changed = false;
            foreach (var name in withdrawn)
            {
                _unavailableCarriers.Remove(name);
                var requested = _wanted.Remove(name);
                if (remember)
                {
                    RememberWithdrawalLocked(name, requested);
                }

                changed |= requested;
                changed |= _resume.Remove(name);
                changed |= _order.Remove(name);
                changed |= _roles.Remove(name);
                changed |= FleetTargets.ForgetServer(_targets, name);
                if (_best == name)
                {
                    _best = string.Empty;
                    _quiet = 0;
                }
            }

            if (!changed)
            {
                return false;
            }

            ApplyRecommendationsLocked(remaining);
            if (replace && CarrierLocked() is null)
            {
                var backup = _order.FirstOrDefault(name => allowed.Contains(name) && RoleLocked(name) != TunnelRoles.Neutral);
                if (backup is not null)
                {
                    AddWantedLocked(backup);
                }
            }

            TouchLocked();
        }

        Signal();
        return true;
    }

    private void RememberWithdrawalLocked(string name, bool requested)
    {
        if (requested)
        {
            _awaitingProfiles.Add(name);
            _inactiveProfiles.Remove(name);
        }
        else if (!_awaitingProfiles.Contains(name))
        {
            _inactiveProfiles.Add(name);
        }
    }

    internal void ReplacementReady()
    {
        lock (_gate)
        {
            if (CarrierLocked() is not null)
            {
                _holdingWithdrawal = false;
                if (_awaitingProfiles.Count == 0)
                {
                    ClearRecoveryLocked();
                }
            }
        }
    }
}

internal sealed record PersonalSlot(string Name, int? Priority, int? LocalSlot)
{
    internal bool PreserveOrder { get; init; }
}
