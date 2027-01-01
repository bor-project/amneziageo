using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// The tunnels of the set that are up right now, each with its own state. The window reads their readings off
/// these; the set itself says only what is asked for.
/// </summary>
internal sealed class FleetLive
{
    // How long a tunnel that lost the link keeps the rules addressed to it: a reconnect is not a move of them.
    private const long HoldMs = 20_000;

    private readonly Lock _gate = new();
    private readonly Dictionary<string, (AgentControl Control, TunnelDuties Duties)> _up = new(StringComparer.Ordinal);

    // The tunnels that have stood at least once, and when the ones standing no longer lost the link.
    private readonly HashSet<string> _stood = new(StringComparer.Ordinal);
    private readonly Dictionary<string, long> _fell = new(StringComparer.Ordinal);
    private CancellationTokenSource _change = new();
    private long _settledRevision = -1;
    private bool _handoff;
    private AgentControl? _retained;
    private AgentControl? _pending;
    private AgentControl? _unconfirmedOwner;
    private (string Name, string Replacement, AgentControl Owner, long Started)? _departure;
    private long? _preparingSince;
    private TaskCompletionSource _settlement = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// Fires when a tunnel of the set stands up or gives up.
    /// </summary>
    public CancellationToken ChangeToken
    {
        get
        {
            lock (_gate)
            {
                return _change.Token;
            }
        }
    }

    /// <summary>
    /// Marks a revision reconciled.
    /// </summary>
    public void Turned(long revision)
    {
        lock (_gate)
        {
            if (revision > _settledRevision)
            {
                _settledRevision = revision;
                SignalSettlementLocked();
            }
        }
    }

    public async Task<bool> WaitForSettlementAsync(
        FleetControl fleet,
        long revision,
        bool waitForConnections,
        TimeSpan budget,
        CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(budget);
        while (!deadline.IsCancellationRequested)
        {
            var (current, changed) = fleet.Changes();
            if (current != revision)
            {
                return false;
            }

            var (settled, next) = Settlement();
            if (settled == revision && (!waitForConnections || AllConnected(fleet.Wanted)) && !next.IsCompleted)
            {
                ct.ThrowIfCancellationRequested();
                return !deadline.IsCancellationRequested && fleet.Changes().Revision == revision;
            }

            using var wake = CancellationTokenSource.CreateLinkedTokenSource(deadline.Token, changed);
            try
            {
                await next.WaitAsync(wake.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (wake.IsCancellationRequested)
            {
            }
        }

        ct.ThrowIfCancellationRequested();
        return false;
    }

    private bool AllConnected(IReadOnlyList<string> wanted)
    {
        lock (_gate)
        {
            return wanted.All(name => _up.TryGetValue(name, out var member) && member.Control.Connected);
        }
    }

    private (long Revision, Task Next) Settlement()
    {
        lock (_gate)
        {
            return (_settledRevision, _settlement.Task);
        }
    }

    private void SignalSettlementLocked()
    {
        var waiting = _settlement;
        _settlement = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting.TrySetResult();
    }

    /// <summary>
    /// Says a tunnel of the set moved between standing and not.
    /// </summary>
    public void Stirred()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            old = _change;
            _change = new CancellationTokenSource();
            SignalSettlementLocked();
        }

        old.Cancel();
        old.Dispose();
    }

    /// <summary>
    /// Puts a raised tunnel on the list.
    /// </summary>
    public void Publish(
        string name,
        AgentControl control,
        TunnelDuties? duties = null,
        bool staging = false)
    {
        lock (_gate)
        {
            _up[name] = (control, duties ?? TunnelDuties.None);
            if (staging)
            {
                _pending = control;
                _preparingSince = null;
            }
        }
    }

    /// <summary>
    /// Takes a tunnel off the list.
    /// </summary>
    public void Drop(string name)
    {
        lock (_gate)
        {
            if (_up.Remove(name, out var member))
            {
                if (member.Control == _departure?.Owner)
                {
                    _departure = null;
                }

                if (member.Control == _retained)
                {
                    _retained = null;
                }

                if (member.Control == _unconfirmedOwner)
                {
                    _unconfirmedOwner = null;
                }

                if (member.Control == _pending)
                {
                    _pending = null;
                    _preparingSince = null;
                }
            }

            _stood.Remove(name);
            _fell.Remove(name);
        }
    }

    /// <summary>
    /// Lists a tunnel under the name its configuration is called now.
    /// </summary>
    public void Retarget(string oldName, string newName)
    {
        lock (_gate)
        {
            if (_up.Remove(oldName, out var member))
            {
                _up[newName] = member;
            }

            if (_stood.Remove(oldName))
            {
                _stood.Add(newName);
            }

            if (_fell.Remove(oldName, out var since))
            {
                _fell[newName] = since;
            }
        }
    }

    /// <summary>
    /// Empties the list.
    /// </summary>
    public void Clear()
    {
        lock (_gate)
        {
            _up.Clear();
            _unconfirmedOwner = null;
            _departure = null;
            _retained = null;
            _pending = null;
            _preparingSince = null;
            _handoff = false;
            _stood.Clear();
            _fell.Clear();
            _settledRevision = -1;
            SignalSettlementLocked();
        }
    }

    /// <summary>
    /// Lists the members that cannot carry their rules.
    /// </summary>
    public IReadOnlySet<string> Fallen()
    {
        var now = Environment.TickCount64;
        return Fallen(now);
    }

    internal IReadOnlySet<string> FallenFor(string preparing)
    {
        var now = Environment.TickCount64;
        return Fallen(now, preparing);
    }

    internal IReadOnlySet<string> Fallen(long now, string? preparing = null)
    {
        lock (_gate)
        {
            var fallen = new HashSet<string>(StringComparer.Ordinal);
            foreach (var pair in _up)
            {
                var control = pair.Value.Control;
                if (control.ConnectFailed || control.ServiceLost)
                {
                    _fell.Remove(pair.Key);
                    fallen.Add(pair.Key);
                    continue;
                }

                if (control.Connected)
                {
                    _stood.Add(pair.Key);
                }

                if (control.CanCarry)
                {
                    _fell.Remove(pair.Key);
                    continue;
                }

                if (!_stood.Contains(pair.Key))
                {
                    _fell.Remove(pair.Key);
                    if (pair.Key != preparing)
                    {
                        fallen.Add(pair.Key);
                    }

                    continue;
                }

                if (!_fell.TryGetValue(pair.Key, out var since))
                {
                    since = now;
                    _fell[pair.Key] = since;
                }

                if (now - since >= HoldMs)
                {
                    fallen.Add(pair.Key);
                }
            }

            return fallen;
        }
    }

    /// <summary>
    /// The round trip of every tunnel that has one measured; the balancer picks by these.
    /// </summary>
    public IReadOnlyDictionary<string, int> RoundTrips()
    {
        lock (_gate)
        {
            var readings = new Dictionary<string, int>(StringComparer.Ordinal);
            foreach (var pair in _up)
            {
                var rtt = pair.Value.Control.Link.RttMs;
                if (rtt >= 0)
                {
                    readings[pair.Key] = rtt;
                }
            }

            return readings;
        }
    }

    /// <summary>
    /// Whether a tunnel of the set holds saved settings it takes on a reconnect.
    /// </summary>
    public bool RestartRequired
    {
        get
        {
            lock (_gate)
            {
                return _up.Values.Any(member => member.Control.RestartRequired);
            }
        }
    }

    /// <summary>
    /// The tunnels on the list with their states.
    /// </summary>
    public IReadOnlyList<KeyValuePair<string, AgentControl>> All()
    {
        lock (_gate)
        {
            return [.. _up.Select(pair => KeyValuePair.Create(pair.Key, pair.Value.Control))];
        }
    }

    /// <summary>
    /// The state of one tunnel of the set, or null while it is not up.
    /// </summary>
    public AgentControl? Of(string name)
    {
        lock (_gate)
        {
            return _up.GetValueOrDefault(name).Control;
        }
    }

    internal bool Handoff
    {
        get
        {
            lock (_gate)
            {
                return _handoff;
            }
        }
    }

    internal void SetHandoff(bool active)
    {
        lock (_gate)
        {
            _handoff = active;
            if (active)
            {
                _departure = null;
                _retained = null;
            }
        }
    }

    // Retains the connected resolver until the replacement confirms ownership.
    internal string? RetainCarrier(
        string? next,
        IReadOnlyList<string> wanted)
    {
        lock (_gate)
        {
            if (next is not null && _pending is null && _unconfirmedOwner is not null
                && Of(next) == _unconfirmedOwner)
            {
                _pending = _unconfirmedOwner;
                _unconfirmedOwner = null;
                _preparingSince = null;
            }

            if (!_handoff && next is not null && wanted.Contains(next))
            {
                foreach (var name in wanted)
                {
                    if (name != next && RouteOwnerLocked(name) is { } current
                        && (_retained is null || _retained == current))
                    {
                        _retained = current;
                        return name;
                    }
                }
            }

            _retained = null;
            return null;
        }
    }

    private AgentControl? RouteOwnerLocked(string name)
    {
        if (_up.TryGetValue(name, out var member) && member.Duties == TunnelDuties.Sole
            && member.Control != _pending && member.Control is { Running: true, Connected: true })
        {
            return member.Control;
        }

        return null;
    }

    internal bool ShouldStage(
        string next,
        IEnumerable<string> wanted)
    {
        lock (_gate)
        {
            if (Pending(next) || Departing(next) is not null)
            {
                return true;
            }

            return !_handoff && _retained is not null
                && wanted.Any(name => name != next && RouteOwnerLocked(name) == _retained);
        }
    }

    internal void BeginDeparture(
        string outgoing,
        string incoming,
        long now)
    {
        lock (_gate)
        {
            if (_handoff || _pending is not null || outgoing == incoming
                || Carrier(outgoing) is not { } owner || Of(incoming) is not { CanCarry: true })
            {
                return;
            }

            _departure = (outgoing, incoming, owner, now);
        }
    }

    internal bool CancelDeparture(string? name = null)
    {
        lock (_gate)
        {
            if (_departure is not { } stop || name is not null && stop.Name != name)
            {
                return false;
            }

            _departure = null;
            return true;
        }
    }

    internal string? Departing(string? next)
    {
        lock (_gate)
        {
            return _departure is { } stop && stop.Replacement == next && stop.Owner == Carrier(stop.Name)
                ? stop.Name
                : null;
        }
    }

    internal void ExpireDeparture(
        long now,
        TimeSpan limit)
    {
        lock (_gate)
        {
            if (_departure is { } stop && now - stop.Started >= limit.TotalMilliseconds)
            {
                _departure = null;
            }
        }
    }

    internal string? Serving(
        string? next,
        IEnumerable<string> wanted)
    {
        lock (_gate)
        {
            if (Departing(next) is { } outgoing)
            {
                return outgoing;
            }

            if (next is not null && _retained is not null && !_handoff)
            {
                foreach (var name in wanted)
                {
                    if (Carrier(name) == _retained)
                    {
                        return name;
                    }
                }
            }

            return next;
        }
    }

    internal bool HasRemainingOwner(IReadOnlyCollection<string> changing)
    {
        lock (_gate)
        {
            return _up.Keys.Any(name => !changing.Contains(name) && RouteOwnerLocked(name) is not null);
        }
    }

    internal string? SupersededCandidate(
        string? selected,
        bool keepLastRoute)
    {
        lock (_gate)
        {
            if (_pending is null)
            {
                return null;
            }

            foreach (var pair in _up)
            {
                if (pair.Value.Control == _pending && pair.Key != selected)
                {
                    if (keepLastRoute && selected is not null && _pending is { Running: true, Connected: true }
                        && _unconfirmedOwner is null && !HasRemainingOwner([pair.Key]))
                    {
                        _unconfirmedOwner = _pending;
                        _pending = null;
                        _preparingSince = null;
                        return null;
                    }

                    return pair.Key;
                }
            }

            return null;
        }
    }

    internal bool StageStandby(
        FleetMember candidate,
        uint pid)
    {
        lock (_gate)
        {
            if (pid == 0 || _pending is not null || _departure is not null
                || !_up.TryGetValue(candidate.Name, out var member) || member.Control != candidate.Control
                || member.Duties != TunnelDuties.None || candidate.Duties != TunnelDuties.None
                || !member.Control.CanCarry || candidate.Stop.IsCancellationRequested || candidate.Run.IsCompleted)
            {
                return false;
            }

            candidate.PreparePromotion(pid);
            _pending = member.Control;
            _preparingSince = Environment.TickCount64;
            _up[candidate.Name] = (member.Control, candidate.Duties);
            return true;
        }
    }

    internal bool DemoteCarrier(FleetMember outgoing, uint pid)
    {
        lock (_gate)
        {
            if (pid == 0 || outgoing.PromotedPid != pid || !_up.TryGetValue(outgoing.Name, out var member)
                || member.Control != outgoing.Control || member.Duties != TunnelDuties.Sole
                || member.Control == _pending)
            {
                return false;
            }

            outgoing.Demote(pid);
            _up[outgoing.Name] = (member.Control, outgoing.Duties);
            return true;
        }
    }

    internal bool Pending(string name)
    {
        lock (_gate)
        {
            return _pending is not null && _up.TryGetValue(name, out var member) && member.Control == _pending;
        }
    }

    internal bool PreparationExpired(
        string name,
        long now,
        TimeSpan limit)
    {
        lock (_gate)
        {
            if (!Pending(name) || _pending?.CanCarry != true)
            {
                return false;
            }

            _preparingSince ??= now;
            return now - _preparingSince.Value >= limit.TotalMilliseconds;
        }
    }

    internal void ReleaseCarrier()
    {
        lock (_gate)
        {
            _departure = null;
            _retained = null;
            _pending = null;
            _preparingSince = null;
        }
    }

    public AgentControl? Carrier(string name) => FindCarrier(name, requireReleased: true);

    internal AgentControl? ConnectedCarrier(string name) => FindCarrier(name, requireReleased: false);

    private AgentControl? FindCarrier(string name, bool requireReleased)
    {
        lock (_gate)
        {
            if (requireReleased && _handoff)
            {
                return null;
            }

            if (_up.TryGetValue(name, out var member) && member.Duties == TunnelDuties.Sole
                && (!requireReleased || member.Control != _pending && member.Control != _unconfirmedOwner)
                && member.Control.CanCarry)
            {
                return member.Control;
            }

            return null;
        }
    }
}
