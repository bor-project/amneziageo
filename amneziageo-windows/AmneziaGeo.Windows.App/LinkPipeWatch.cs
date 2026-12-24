using System.Text.Json;
using System.Threading.Channels;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class LinkPipeWatch : IAsyncDisposable
{
    private readonly Channel<LinkUpdate> _samples;
    private readonly CancellationTokenSource _stop;
    private readonly Task _sending;
    private List<IDisposable> _observations = [];
    private volatile string _id = string.Empty;
    private long _endsAt;

    /// <summary>
    /// ctor
    /// </summary>
    public LinkPipeWatch(
        Func<string, CancellationToken, Task> send,
        Func<bool> ownsTunnel,
        ILogger logger,
        CancellationToken ct)
    {
        var options = new BoundedChannelOptions(64)
        {
            SingleReader = true,
            FullMode = BoundedChannelFullMode.DropOldest
        };
        _samples = Channel.CreateBounded<LinkUpdate>(options);
        _stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        _sending = SendAsync(send, ownsTunnel, logger, _stop.Token);
    }

    public void Replace(
        string id,
        IEnumerable<string> names,
        Func<string, LinkLossProbe?> resolve)
    {
        var until = Environment.TickCount64 + IpcContract.LinkWatchLeaseMs;
        Interlocked.Exchange(ref _endsAt, until);
        _id = id;
        var added = new List<IDisposable>();
        foreach (var name in names)
        {
            var probe = resolve(name);
            if (probe is not null)
            {
                var observation = probe.Observe(reading =>
                {
                    var sample = new LinkUpdate(id, name, reading);
                    _samples.Writer.TryWrite(sample);
                });
                added.Add(observation);
            }
        }

        Drop();
        _observations = added;
    }

    public void Clear(string id)
    {
        _id = id;
        Drop();
        _observations.Clear();
    }

    private void Drop()
    {
        foreach (var observation in _observations)
        {
            observation.Dispose();
        }
    }

    private async Task SendAsync(
        Func<string, CancellationToken, Task> send,
        Func<bool> ownsTunnel,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            await foreach (var sample in _samples.Reader.ReadAllAsync(ct).ConfigureAwait(false))
            {
                if (sample.Watch != _id || Environment.TickCount64 >= Interlocked.Read(ref _endsAt) || !ownsTunnel())
                {
                    continue;
                }

                var message = new IpcEnvelope(IpcContract.LinkSampleType, Link: sample);
                var line = JsonSerializer.Serialize(message, IpcJson.Options);
                await send(line, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
        {
            logger.LogDebug(ex, "Link watcher disconnected");
        }
    }

    public async ValueTask DisposeAsync()
    {
        Drop();
        _stop.Cancel();
        await _sending.ConfigureAwait(false);
        _stop.Dispose();
    }
}
