using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Which supervisor drives the machine: the set of tunnels, or the single one. Read when the agent starts and
/// on every move of the flag.
/// </summary>
internal sealed class AgentMode
{
    internal const string ChangeName = @"Global\AmneziaGeo.MultiServer.Changed";
    private TaskCompletionSource _progress = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private long _startingRevision;
    private long _standingRevision = -1;

    internal IDisposable? Listen(ILogger logger, string name = ChangeName)
    {
        return SettingChangeSignal.Listen(name, Wake, logger);
    }

    private readonly SemaphoreSlim _wake = new(0, 1);
    private readonly Lock _wakeLock = new();
    private long _revision;
    internal long Revision => Interlocked.Read(ref _revision);
    private volatile bool _multiServer;
    private volatile bool _standing;

    /// <summary>
    /// Whether the machine keeps several tunnels up.
    /// </summary>
    public bool MultiServer
    {
        get => _multiServer;
        set => _multiServer = value;
    }

    /// <summary>
    /// Whether the flag moved under a running machine. A set remembered from before it moved comes back up
    /// without waiting for 'stay connected after a restart' to allow it.
    /// </summary>
    public bool Switched { get; set; }

    /// <summary>
    /// Whether the machine stood on its single tunnel when the flag last moved. A set that remembers none of
    /// its own stands up on that tunnel, and the single one goes back on it when the flag moves back.
    /// </summary>
    public bool SoleWasUp { get; set; }

    /// <summary>
    /// Marks the supervisor of the mode as up and taking requests.
    /// </summary>
    public void Stood()
    {
        lock (_wakeLock)
        {
            _standing = true;
            _standingRevision = _startingRevision;
            SignalProgressLocked();
        }
    }

    /// <summary>
    /// Marks the machine as changing over to the other supervisor.
    /// </summary>
    public void Leaving(long revision)
    {
        lock (_wakeLock)
        {
            _standing = false;
            _startingRevision = revision;
        }
    }

    internal void ConfirmCurrent(long revision)
    {
        lock (_wakeLock)
        {
            if (_revision != revision)
            {
                return;
            }

            _startingRevision = revision;
            if (_standing && _standingRevision != revision)
            {
                _standingRevision = revision;
                SignalProgressLocked();
            }
        }
    }

    /// <summary>
    /// Asks for the flag to be read now.
    /// </summary>
    public void Wake()
    {
        Request();
    }

    internal long Request()
    {
        lock (_wakeLock)
        {
            var revision = Interlocked.Increment(ref _revision);
            SignalProgressLocked();
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }

            return revision;
        }
    }

    private void SignalProgressLocked()
    {
        var waiting = _progress;
        _progress = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        waiting.TrySetResult();
    }

    /// <summary>
    /// Waits out the period between reads of the flag, or less when woken.
    /// </summary>
    public async Task NapAsync(TimeSpan period, CancellationToken ct)
    {
        await _wake.WaitAsync(period, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Waits for the requested supervisor to start.
    /// </summary>
    internal async Task<bool> WaitForModeAsync(
        bool wanted,
        long revision,
        TimeSpan budget,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        try
        {
            while (true)
            {
                timeout.Token.ThrowIfCancellationRequested();
                var (current, confirmed, next) = StandingOf(wanted, revision);
                if (!current || confirmed)
                {
                    return confirmed;
                }

                await next.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private (bool Current, bool Confirmed, Task Next) StandingOf(bool wanted, long revision)
    {
        lock (_wakeLock)
        {
            var current = _revision == revision;
            var confirmed = current && _standingRevision == revision && _multiServer == wanted && _standing;
            return (current, confirmed, _progress.Task);
        }
    }
}
