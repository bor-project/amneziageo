using System.Diagnostics;
using System.Threading.Channels;

namespace AmneziaGeo.Geo;

/// <summary>
/// Publishes download progress when it changes.
/// </summary>
public sealed class GeoProgressPublisher
{
    private static readonly TimeSpan _interval = TimeSpan.FromMilliseconds(700);

    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(1);
    private readonly Func<Task> _publish;
    private readonly Action<Exception> _onError;

    /// <summary>
    /// ctor
    /// </summary>
    public GeoProgressPublisher(Func<Task> publish, Action<Exception> onError)
    {
        _publish = publish;
        _onError = onError;
    }

    public void Notify()
    {
        _changes.Writer.TryWrite(0);
    }

    public async Task RunAsync(CancellationToken ct)
    {
        var lastSent = Stopwatch.GetTimestamp() - Stopwatch.Frequency;
        try
        {
            while (await _changes.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var delay = _interval - Stopwatch.GetElapsedTime(lastSent);
                if (delay > TimeSpan.Zero)
                {
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }

                _changes.Reader.TryRead(out _);
                await PublishAsync(ct).ConfigureAwait(false);
                lastSent = Stopwatch.GetTimestamp();
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    public async Task PublishAsync(CancellationToken ct = default)
    {
        if (ct.IsCancellationRequested || await TryPublishAsync().ConfigureAwait(false))
        {
            return;
        }

        try
        {
            await Task.Delay(_interval, ct).ConfigureAwait(false);
            await TryPublishAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
    }

    private async Task<bool> TryPublishAsync()
    {
        try
        {
            await _publish().ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            _onError(ex);
            return false;
        }
    }
}
