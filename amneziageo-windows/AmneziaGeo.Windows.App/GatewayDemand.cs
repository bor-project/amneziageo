namespace AmneziaGeo.Windows.App;

internal enum GatewayUse
{
    None,
    Substitution,
    Sharing,
}

internal sealed class GatewayDemand
{
    internal const int StartupMs = 15_000;
    private readonly SemaphoreSlim _changes = new(0, 1);
    private readonly Lock _gate = new();
    private long _prepareUntil;

    internal void Prepare(long now)
    {
        var until = now + StartupMs;
        Interlocked.Exchange(ref _prepareUntil, until);
        Wake();
    }

    internal GatewayUse Current(long now, bool sharing, bool substitution)
    {
        if (sharing || now < Interlocked.Read(ref _prepareUntil))
        {
            return GatewayUse.Sharing;
        }

        return substitution ? GatewayUse.Substitution : GatewayUse.None;
    }

    internal void Wake()
    {
        lock (_gate)
        {
            if (_changes.CurrentCount == 0)
            {
                _changes.Release();
            }
        }
    }

    internal Task WaitAsync(int delayMs, CancellationToken ct) => _changes.WaitAsync(delayMs, ct);
}
