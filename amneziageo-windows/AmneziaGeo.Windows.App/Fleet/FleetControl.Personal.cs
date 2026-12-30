using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Windows.App.Fleet;

internal sealed partial class FleetControl
{
    private bool _holdingWithdrawal;
    private (Guid Issuer, Guid Subscription) _withdrawalSource;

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
            if (!_holdingWithdrawal || _withdrawalSource != source || CarrierLocked() is not null)
            {
                return false;
            }

            var backup = _order.FirstOrDefault(name => allowed.Contains(name) && RoleLocked(name) != TunnelRoles.Neutral);
            if (backup is null)
            {
                return false;
            }

            _wanted.Add(backup);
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
            var changed = false;
            foreach (var name in withdrawn)
            {
                _unavailableCarriers.Remove(name);
                changed |= _wanted.Remove(name);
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
            if (replace && guarded.Contains(carrier!))
            {
                _holdingWithdrawal = true;
                _withdrawalSource = source;
            }

            if (replace && CarrierLocked() is null)
            {
                var backup = _order.FirstOrDefault(name => allowed.Contains(name) && RoleLocked(name) != TunnelRoles.Neutral);
                if (backup is not null)
                {
                    _wanted.Add(backup);
                }
            }

            TouchLocked();
        }

        Signal();
        return true;
    }

    internal void ReplacementReady()
    {
        lock (_gate)
        {
            if (CarrierLocked() is not null)
            {
                _holdingWithdrawal = false;
            }
        }
    }
}

internal sealed record PersonalSlot(string Name, int? Priority, int? LocalSlot)
{
    internal bool PreserveOrder { get; init; }
}
