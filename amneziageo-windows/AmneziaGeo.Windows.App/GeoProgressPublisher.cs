using System.Diagnostics;
using System.Threading.Channels;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Publishes download progress when it changes.
/// </summary>
internal sealed class GeoProgressPublisher
{
    private static readonly TimeSpan _interval = TimeSpan.FromMilliseconds(700);

    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(1);
    private readonly Func<Task> _publish;
    private readonly ILogger _logger;

    /// <summary>
    /// ctor
    /// </summary>
    public GeoProgressPublisher(Func<Task> publish, ILogger logger)
    {
        _publish = publish;
        _logger = logger;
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

        await Task.Delay(_interval, ct).ConfigureAwait(false);
        await TryPublishAsync().ConfigureAwait(false);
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
            _logger.LogWarning(ex, "the rule database download status could not be sent");
            return false;
        }
    }
}
