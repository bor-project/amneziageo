using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Which supervisor drives the machine: the set of tunnels, or the single one. Read when the agent starts and
/// on every move of the flag.
/// </summary>
internal sealed class AgentMode
{
    internal const string ChangeName = @"Global\AmneziaGeo.MultiServer.Changed";
    private TaskCompletionSource _stood = new(TaskCreationOptions.RunContinuationsAsynchronously);

    internal IDisposable? Listen(ILogger logger, string name = ChangeName)
    {
        try
        {
            return new Listener(name, this);
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            logger.LogWarning(ex, "Mode notifications unavailable, using periodic reconciliation");
            return null;
        }
    }

    internal static void Notify(string name = ChangeName)
    {
        try
        {
            if (EventWaitHandle.TryOpenExisting(name, out var signal))
            {
                using (signal)
                {
                    signal.Set();
                }
            }
        }
        catch (Exception ex) when (ex is UnauthorizedAccessException or IOException or WaitHandleCannotBeOpenedException)
        {
            System.Diagnostics.Trace.TraceWarning("Mode notification failed: {0}", ex);
        }
    }

    private sealed class Listener : IDisposable
    {
        private readonly EventWaitHandle _signal;
        private readonly RegisteredWaitHandle _registration;

        /// <summary>
        /// ctor
        /// </summary>
        internal Listener(string name, AgentMode mode)
        {
            _signal = new EventWaitHandle(false, EventResetMode.AutoReset, name);
            _registration = ThreadPool.RegisterWaitForSingleObject(
                _signal, (_, _) => mode.Wake(), null, Timeout.Infinite, false);
        }

        public void Dispose()
        {
            _registration.Unregister(null);
            _signal.Dispose();
        }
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
            var waiting = _stood;
            _stood = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            waiting.TrySetResult();
        }
    }

    /// <summary>
    /// Marks the machine as changing over to the other supervisor.
    /// </summary>
    public void Leaving()
    {
        _standing = false;
    }

    /// <summary>
    /// Asks for the flag to be read now.
    /// </summary>
    public void Wake()
    {
        lock (_wakeLock)
        {
            Interlocked.Increment(ref _revision);
            if (_wake.CurrentCount == 0)
            {
                _wake.Release();
            }
        }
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
    internal async Task<bool> WaitForModeAsync(bool wanted, TimeSpan budget, CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(budget);
        try
        {
            while (true)
            {
                var ready = NextStandingAsync(wanted);
                if (ready is null)
                {
                    return true;
                }

                await ready.WaitAsync(timeout.Token).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return false;
        }
    }

    private Task? NextStandingAsync(bool wanted)
    {
        lock (_wakeLock)
        {
            return _multiServer == wanted && _standing ? null : _stood.Task;
        }
    }
}
