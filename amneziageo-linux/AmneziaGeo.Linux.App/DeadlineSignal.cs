namespace AmneziaGeo.Linux.App;

internal sealed class DeadlineSignal
{
    private readonly Lock _gate = new();
    private readonly SemaphoreSlim _pending = new(0, 1);

    public void Wake()
    {
        lock (_gate)
        {
            if (_pending.CurrentCount == 0)
            {
                _pending.Release();
            }
        }
    }

    public Task<bool> WaitAsync(TimeSpan timeout, CancellationToken ct) => _pending.WaitAsync(timeout, ct);
}
