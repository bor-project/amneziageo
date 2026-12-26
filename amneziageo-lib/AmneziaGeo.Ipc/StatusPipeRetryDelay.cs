namespace AmneziaGeo.Ipc;

/// <summary>
/// Increases the delay between failed status-pipe attempts.
/// </summary>
public struct StatusPipeRetryDelay
{
    private int _step;

    /// <summary>
    /// Returns the delay before the next attempt.
    /// </summary>
    public TimeSpan Next(int initialSeconds = 2)
    {
        var seconds = Math.Min(initialSeconds << _step, 30);
        _step = Math.Min(_step + 1, 5);
        return TimeSpan.FromSeconds(seconds);
    }

    /// <summary>
    /// Restarts the delay sequence.
    /// </summary>
    public void Reset()
    {
        _step = 0;
    }
}
