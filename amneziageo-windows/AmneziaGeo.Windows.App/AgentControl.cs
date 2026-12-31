using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Control surface shared between the IPC broker and the config runner.
/// </summary>
internal sealed class AgentControl
{
    /// <summary>
    /// Store key for the selected config.
    /// </summary>
    public const string SelectedTargetKey = StateKeys.SelectedTarget;

    private readonly Lock _gate = new();
    private volatile bool _running;
    private volatile string? _withdrawnTarget;
    private volatile bool _stood;
    private sealed record AwaitingBackup((Guid Issuer, Guid Subscription) Source);
    private AwaitingBackup? _awaitingBackup;

    internal bool HoldingWithdrawal => _running && _withdrawnTarget is not null && _runningTarget is null;

    internal bool HoldsSubscription((Guid Issuer, Guid Subscription) source)
    {
        var pending = Volatile.Read(ref _awaitingBackup);
        return pending?.Source == source && HoldingWithdrawal;
    }

    internal bool Withdrawing(string name) => name == _withdrawnTarget;

    internal bool Resume((Guid Issuer, Guid Subscription) source, string backup)
    {
        var pending = Volatile.Read(ref _awaitingBackup);
        if (pending is null || pending.Source != source || !HoldingWithdrawal)
        {
            return false;
        }

        var claimed = Interlocked.CompareExchange(ref _awaitingBackup, null, pending);
        if (!ReferenceEquals(claimed, pending))
        {
            return false;
        }

        _target ??= backup;
        _runningTarget = backup;
        Signal();
        SignalStatus();
        return true;
    }

    internal void Withdraw(
        string name,
        string? backup,
        bool hold,
        (Guid Issuer, Guid Subscription) source = default)
    {
        if (!_running || _runningTarget != name)
        {
            return;
        }

        if (_target == name)
        {
            _target = backup;
        }

        if (backup is null && (!hold || !_stood))
        {
            SetRunning(false);
            return;
        }

        _awaitingBackup = hold && backup is null ? new AwaitingBackup(source) : null;
        _withdrawnTarget = hold ? name : null;
        _runningTarget = backup;
        _restartRequired = false;
        _retryAttempt = 0;
        SetConnected(false);
        Signal();
        SignalStatus();
    }

    private volatile bool _connected;
    private volatile bool _retryingWintun;
    private volatile bool _trafficHeld;
    private volatile bool _serviceLost;
    private ActiveVpnPeer? _activeVpnPeer;
    private TaskCompletionSource _vpnNodeSwitch = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal Task VpnNodeSwitch => Volatile.Read(ref _vpnNodeSwitch).Task;

    internal void ApplyVpnSelection(bool redial)
    {
        if (redial && !_connected)
        {
            Invalidate();
            return;
        }

        if (redial)
        {
            var signal = Volatile.Read(ref _vpnNodeSwitch);
            signal.TrySetResult();
        }

        SignalStatus();
    }

    internal void ResetVpnNodeSwitch()
    {
        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        Interlocked.Exchange(ref _vpnNodeSwitch, next);
    }

    private sealed record ActiveVpnPeer(string Config, VpnPriorityEntry? Node);
    private volatile bool _restartRequired;
    private volatile string? _target;
    private volatile string? _runningTarget;
    private volatile bool _connectFailed;
    private volatile ConnectFailureReason _connectFailReason;
    private volatile string? _connectFailDetail;
    private volatile bool _disconnectFailed;
    private volatile string? _disconnectFailDetail;
    private volatile int _retryAttempt;
    private volatile int _handshakeAge = -1;
    private volatile LinkReading _link = LinkReading.Empty;
    private volatile LinkLossProbe? _probe;
    private volatile bool _awaitingRetry;
    private bool _waitingForNetwork;
    private volatile DnsFailure? _dnsFailure;
    private ProtectionWarning? _protection;
    private volatile bool _wakePending;
    private CancellationTokenSource _change = new();
    private CancellationTokenSource _wake = new();
    private CancellationTokenSource _status = new();

    internal event Action? NetworkChanged;

    internal void SignalNetworkChange()
    {
        NetworkChanged?.Invoke();
    }

    internal ProtectionWarning? ProtectionFor(string? target)
    {
        var current = Volatile.Read(ref _protection);
        return (Running || ConnectFailed) && current?.Target == target ? current : null;
    }

    internal bool SetProtection(string target, ProtectionWarning? warning, CancellationToken ct)
    {
        lock (_gate)
        {
            if (ct.IsCancellationRequested || !_running || _runningTarget != target || _protection == warning
                || (warning is not null && warning.Target != target))
            {
                return false;
            }

            Volatile.Write(ref _protection, warning);
        }

        SignalStatus();
        return true;
    }

    /// <summary>
    /// Whether the agent keeps a tunnel up.
    /// </summary>
    public bool Running => _running;

    /// <summary>
    /// Whether the server has answered the running tunnel.
    /// </summary>
    public bool Connected => _connected;

    internal bool TrafficHeld => _trafficHeld;
    internal bool ServiceLost => _serviceLost;

    internal Fleet.CarrierPromotion Promotion { get; } = new();

    internal void LostService()
    {
        SetConnected(false);
        _serviceLost = true;
        SignalStatus();
    }

    internal bool CanCarry => _running && _connected && !_trafficHeld;

    internal void HoldTraffic()
    {
        _trafficHeld = true;
    }

    internal VpnPriorityEntry? ActiveVpnNodeFor(string? config)
    {
        var peer = Volatile.Read(ref _activeVpnPeer);
        return _connected && peer?.Config == config ? peer?.Node : null;
    }

    internal async Task ConfirmOriginalAsync(
        string config,
        Func<CancellationToken, Task<VpnPriorityEntry?>> read,
        CancellationToken ct)
    {
        var pending = Volatile.Read(ref _activeVpnPeer);
        if (ct.IsCancellationRequested || !_connected || pending is null || pending.Config != config || pending.Node is not null)
        {
            return;
        }

        var node = await read(ct).ConfigureAwait(false);
        if (node is null || ct.IsCancellationRequested || !_connected)
        {
            return;
        }

        var confirmed = pending with { Node = node };
        var current = Interlocked.CompareExchange(ref _activeVpnPeer, confirmed, pending);
        if (ReferenceEquals(pending, current))
        {
            SignalStatus();
        }
    }

    /// <summary>
    /// Records whether the tunnel stands.
    /// </summary>
    public void SetConnected(bool value, string? config = null, VpnPriorityEntry? activeVpnNode = null)
    {
        if (value && _withdrawnTarget is not null && (_runningTarget is null || config != _runningTarget))
        {
            return;
        }

        var resuming = value && _connected && _trafficHeld && activeVpnNode is null
            && Volatile.Read(ref _activeVpnPeer)?.Config == config;
        if (!resuming)
        {
            var peer = value && config is not null ? new ActiveVpnPeer(config, activeVpnNode) : null;
            Volatile.Write(ref _activeVpnPeer, peer);
        }

        _connected = value;
        _retryingWintun = false;
        _trafficHeld = false;
        if (value)
        {
            _serviceLost = false;
            _connectFailed = false;
            _stood = true;
            _withdrawnTarget = null;
        }

        if (!value)
        {
            _dnsFailure = null;
        }
    }

    /// <summary>
    /// How long ago the running tunnel's peer last answered, in reporting steps; -1 before it ever has.
    /// </summary>
    public int HandshakeAge => _handshakeAge;

    /// <summary>
    /// Records the handshake age for the window.
    /// </summary>
    public void SetHandshakeAge(int seconds)
    {
        _handshakeAge = seconds;
    }

    /// <summary>
    /// The running tunnel's throughput and handshake rate.
    /// </summary>
    public LinkReading Link => _link;

    /// <summary>
    /// Records link metrics for the window.
    /// </summary>
    public void SetLink(LinkReading reading)
    {
        _link = reading;
    }

    /// <summary>
    /// What the screen shows of the running tunnel right now.
    /// </summary>
    public LinkNow Now => _probe?.Now ?? LinkNow.Unknown;

    internal LinkLossProbe? Probe => _probe;

    /// <summary>
    /// Hands over the probe the running tunnel is measured by; null once the session is over.
    /// </summary>
    public void SetProbe(LinkLossProbe? probe)
    {
        _probe = probe;
    }

    /// <summary>
    /// Keeps the echoes of the running tunnel at the watched pace and says what the screen shows of it; null while
    /// nothing measures it.
    /// </summary>
    public LinkNow? Watch()
    {
        if (_probe is not { } probe)
        {
            return null;
        }

        probe.Watch();
        return probe.Now;
    }

    /// <summary>
    /// Failure of the DNS check.
    /// </summary>
    public DnsFailure? DnsFailure => _dnsFailure;

    /// <summary>
    /// Records the DNS failure.
    /// </summary>
    public bool SetDnsFailure(DnsFailure? failure) => Interlocked.Exchange(ref _dnsFailure, failure) != failure;

    /// <summary>
    /// A connected tunnel must be reconnected to apply a changed setting.
    /// </summary>
    public bool RestartRequired => _restartRequired;

    /// <summary>
    /// The user-selected config (radio).
    /// </summary>
    public string? Target => _target;

    /// <summary>
    /// The config the running tunnel is bound to.
    /// </summary>
    public string? RunningTarget => _runningTarget;

    /// <summary>
    /// One-shot flag: the last connect attempt gave up.
    /// </summary>
    public bool ConnectFailed => _connectFailed;

    /// <summary>
    /// Structured reason for the last failed connect.
    /// </summary>
    public ConnectFailureReason ConnectFailReason => _connectFailReason;

    /// <summary>
    /// Short cause label for the last failed connect.
    /// </summary>
    public string? ConnectFailDetail => _connectFailDetail;

    /// <summary>
    /// One-shot flag: the last disconnect left the tunnel service running.
    /// </summary>
    public bool DisconnectFailed => _disconnectFailed;

    /// <summary>
    /// Short cause label for the last failed disconnect (service state).
    /// </summary>
    public string? DisconnectFailDetail => _disconnectFailDetail;

    /// <summary>
    /// Transient-failure retry count for the current dial; 0 when not retrying.
    /// </summary>
    public int RetryAttempt => _retryAttempt;

    public volatile RetryPathStatus? RetryPath;

    internal sealed class RetryPathStatus(string target, CancellationToken session = default)
    {
        public bool Cancelled => session.IsCancellationRequested;
        public volatile string Target = target;
        public volatile DialPathIssue Issue;
        public volatile int Failures;
    }

    /// <summary>
    /// Fires when the desired state or persisted configuration changes.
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
    /// Fires when a status change should be pushed to UI clients, without waking the supervisor.
    /// </summary>
    public CancellationToken StatusToken
    {
        get
        {
            lock (_gate)
            {
                return _status.Token;
            }
        }
    }

    /// <summary>
    /// Completes on the next status change; throws only on shutdown.
    /// </summary>
    public async Task WaitForStatusAsync(CancellationToken status, CancellationToken ct)
    {
        using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, status))
        {
            try
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (linked.IsCancellationRequested)
            {
            }
        }

        ct.ThrowIfCancellationRequested();
    }

    internal void BeginWintunRetry() => _retryingWintun = true;

    internal void EndWintunRetry()
    {
        if (_retryingWintun)
        {
            _retryingWintun = false;
            SignalStatus();
        }
    }

    public async Task WaitForConnectOutcomeAsync(
        TimeSpan timeout,
        TimeSpan wintunLimit,
        TimeProvider clock,
        CancellationToken ct)
    {
        var started = clock.GetTimestamp();
        while (!ct.IsCancellationRequested)
        {
            var update = StatusToken;
            if (Connected || ConnectFailed || RetryAttempt > 0)
            {
                return;
            }

            var elapsed = clock.GetElapsedTime(started);
            var limit = elapsed >= timeout && _retryingWintun ? wintunLimit : timeout;
            var remaining = limit - elapsed;
            if (remaining <= TimeSpan.Zero)
            {
                return;
            }

            using var wake = CancellationTokenSource.CreateLinkedTokenSource(ct, update);
            try
            {
                await Task.Delay(remaining, clock, wake.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (wake.IsCancellationRequested)
            {
            }
        }
    }

    /// <summary>
    /// Completes once a tunnel is desired, idling on the change signal until then.
    /// </summary>
    public async Task WaitUntilRunningAsync(CancellationToken ct)
    {
        while (true)
        {
            var token = ChangeToken;
            if (_running)
            {
                return;
            }

            ct.ThrowIfCancellationRequested();
            using (var linked = CancellationTokenSource.CreateLinkedTokenSource(ct, token))
            {
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, linked.Token);
                }
                catch (OperationCanceledException)
                {
                }
            }
        }
    }

    /// <summary>
    /// Sets the desired connection state and signals the runner.
    /// </summary>
    public void SetRunning(bool value)
    {
        Interlocked.Exchange(ref _awaitingBackup, null);
        _withdrawnTarget = null;
        _stood = false;
        _serviceLost = false;
        _running = value;
        ResetVpnNodeSwitch();
        Volatile.Write(ref _protection, null);
        SetConnected(false);
        _connectFailed = false;
        _connectFailReason = ConnectFailureReason.Unknown;
        _connectFailDetail = null;
        _disconnectFailed = false;
        _disconnectFailDetail = null;
        _retryAttempt = 0;
        _wakePending = false;
        if (value)
        {
            _runningTarget = _target;
        }

        _restartRequired = false;
        Signal();
        SignalStatus();
    }

    /// <summary>
    /// Leaves the tunnel of the selected target standing and wakes its pending retry; answers whether one runs.
    /// </summary>
    public bool KeepRunning()
    {
        if (!_running || _restartRequired || _connectFailed || string.IsNullOrEmpty(_runningTarget)
            || !string.Equals(_runningTarget, _target, StringComparison.Ordinal))
        {
            return false;
        }

        _retryAttempt = 0;
        if (!_connected)
        {
            WakeIfRetrying();
        }

        SignalStatus();
        return true;
    }

    /// <summary>
    /// Selects the active target config without changing running state.
    /// </summary>
    public void SetTarget(string name)
    {
        // No signal: selecting does not switch a live tunnel.
        if (_target != name)
        {
            Volatile.Write(ref _protection, null);
        }

        _target = name;
    }

    /// <summary>
    /// Clears the selected target.
    /// </summary>
    public void ClearTarget()
    {
        Volatile.Write(ref _protection, null);
        _target = null;
    }

    /// <summary>
    /// Drops the running binding after a clean teardown.
    /// </summary>
    public void ClearRunningTarget()
    {
        _runningTarget = null;
    }

    /// <summary>
    /// Follows a config rename in the live binding and dials the running tunnel again under the new name.
    /// </summary>
    public void RetargetName(string oldName, string newName)
    {
        if (string.Equals(_target, oldName, StringComparison.Ordinal))
        {
            _target = newName;
        }

        if (!string.Equals(_runningTarget, oldName, StringComparison.Ordinal))
        {
            return;
        }

        Volatile.Write(ref _protection, null);
        _runningTarget = newName;
        if (_running)
        {
            _restartRequired = false;
            Signal();
            SignalStatus();
        }
    }

    /// <summary>
    /// Signals that persisted configuration changed and must be re-applied.
    /// </summary>
    public void Invalidate()
    {
        Signal();
        SignalStatus();
    }

    internal void FailHeld(ConnectFailureReason reason, string? detail)
    {
        if (!_running)
        {
            return;
        }

        _connectFailReason = reason;
        _connectFailDetail = detail;
        _connectFailed = true;
        _retryAttempt = 0;
        SignalStatus();
    }

    /// <summary>
    /// Latches a failed connect with its classified reason and drops to stopped.
    /// </summary>
    public void FailConnect(ConnectFailureReason reason, string? detail)
    {
        _connectFailReason = reason;
        _connectFailDetail = detail;
        _connectFailed = true;
        _running = false;
        _runningTarget = null;
        _restartRequired = false;
        _retryAttempt = 0;
        Signal();
        SignalStatus();
    }

    /// <summary>
    /// Latches a failed disconnect: the teardown left the tunnel service running, so the connected state is
    /// kept and the user can retry.
    /// </summary>
    public void FailDisconnect(string? detail)
    {
        // A concurrent connect (SetRunning(true)) supersedes the disconnect, so don't latch a failure the user
        // no longer wants - it would otherwise stick through the whole healthy session.
        if (_running)
        {
            return;
        }

        _disconnectFailDetail = detail;
        _disconnectFailed = true;
    }

    /// <summary>
    /// Clears a latched disconnect failure after a clean teardown.
    /// </summary>
    public void ClearDisconnectFail()
    {
        _disconnectFailed = false;
        _disconnectFailDetail = null;
    }

    /// <summary>
    /// Flags a connected tunnel as needing reconnect.
    /// </summary>
    public void SetRestartRequired()
    {
        _restartRequired = true;
    }

    /// <summary>
    /// Advances the transient-failure retry count and returns the new value.
    /// </summary>
    public int NextRetry()
    {
        lock (_gate)
        {
            return ++_retryAttempt;
        }
    }

    /// <summary>
    /// Clears the retry count after a successful connect.
    /// </summary>
    public void ClearRetry()
    {
        _retryAttempt = 0;
        _awaitingRetry = false;
        _wakePending = false;
    }

    /// <summary>
    /// Opens a retry backoff and returns the token that ends the wait early.
    /// </summary>
    public CancellationToken BeginRetryWait(bool waitingForNetwork = false)
    {
        lock (_gate)
        {
            _wake = new CancellationTokenSource();
            _awaitingRetry = true;
            _waitingForNetwork = waitingForNetwork;
            if (_wakePending)
            {
                _wakePending = false;
                _wake.Cancel();
            }

            return _wake.Token;
        }
    }

    /// <summary>
    /// Closes the retry backoff.
    /// </summary>
    public void EndRetryWait()
    {
        lock (_gate)
        {
            _awaitingRetry = false;
            _waitingForNetwork = false;
        }
    }

    /// <summary>
    /// Ends the backoff wait early on a network change. Deliberately not a change signal: a wake shortens the
    /// wait without aborting an in-flight connect attempt, re-entering the supervisor or tearing down a tunnel.
    /// </summary>
    public void WakeIfRetrying()
    {
        var wake = TakeWake();
        wake?.Cancel();
    }

    internal void WakeNetworkWait()
    {
        var wake = TakeWake(networkWaitOnly: true);
        wake?.Cancel();
    }

    private CancellationTokenSource? TakeWake(bool networkWaitOnly = false)
    {
        lock (_gate)
        {
            if (!_running || (networkWaitOnly && (!_waitingForNetwork || !_awaitingRetry)))
            {
                return null;
            }

            if (!_awaitingRetry)
            {
                _wakePending = true;
                return null;
            }

            return _wake;
        }
    }

    private void Signal()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            old = _change;
            _change = new CancellationTokenSource();
        }

        old.Cancel();
        old.Dispose();
    }

    /// <summary>
    /// Wakes status waiters after a state change, without re-entering the supervisor.
    /// </summary>
    public void SignalStatus()
    {
        CancellationTokenSource old;
        lock (_gate)
        {
            old = _status;
            _status = new CancellationTokenSource();
        }

        old.Cancel();
        old.Dispose();
    }
}
