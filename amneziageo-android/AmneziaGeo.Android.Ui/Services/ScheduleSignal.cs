using System.Threading.Channels;

namespace AmneziaGeo.Android.Ui.Services;

/// <summary>
/// Wakes a background schedule on changed inputs or a deadline.
/// </summary>
internal sealed class ScheduleSignal
{
    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(1);

    internal void Notify() => _changes.Writer.TryWrite(0);

    internal void Consume() => _changes.Reader.TryRead(out _);

    internal async Task WaitAsync(DateTimeOffset? deadline, CancellationToken ct)
    {
        if (deadline is null)
        {
            await _changes.Reader.ReadAsync(ct).ConfigureAwait(false);
            return;
        }

        var delay = deadline.Value - DateTimeOffset.UtcNow;
        if (delay <= TimeSpan.Zero)
        {
            return;
        }

        using var wait = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var limit = TimeSpan.FromMilliseconds(uint.MaxValue - 1);
        wait.CancelAfter(delay < limit ? delay : limit);
        try
        {
            await _changes.Reader.ReadAsync(wait.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
        }
    }
}
