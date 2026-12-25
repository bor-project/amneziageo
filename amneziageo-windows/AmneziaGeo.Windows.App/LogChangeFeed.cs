using System.Text.Json;
using System.Threading.Channels;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class LogChangeFeed : IDisposable
{
    internal static string SignalName(string table) => $@"Global\AmneziaGeo.Journal.{table}.Changed";

    private readonly Channel<byte> _changes = Channel.CreateBounded<byte>(1);
    private readonly IDisposable? _signal;
    private TaskCompletionSource? _nextChange;

    internal int Followers { get; set; }

    internal Task Observe()
    {
        if (Volatile.Read(ref _nextChange) is { } current)
        {
            return current.Task;
        }

        var next = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        return (Interlocked.CompareExchange(ref _nextChange, next, null) ?? next).Task;
    }

    /// <summary>
    /// ctor
    /// </summary>
    private LogChangeFeed(
        string name,
        Func<PipeConnection[]> viewers,
        ILogger logger,
        CancellationToken ct)
    {
        _signal = SettingChangeSignal.Listen(name, Wake, logger);
        if (_signal is not null)
        {
            _ = PublishAsync(viewers, logger, ct);
        }
    }

    internal static LogChangeFeed? Open(
        string name,
        Func<PipeConnection[]> viewers,
        ILogger logger,
        CancellationToken ct)
    {
        var feed = new LogChangeFeed(name, viewers, logger, ct);
        return feed._signal is null ? null : feed;
    }

    internal static void Notify(string table)
    {
        var name = SignalName(table);
        SettingChangeSignal.Notify(name);
    }

    private void Wake() => _changes.Writer.TryWrite(0);

    private async Task PublishAsync(Func<PipeConnection[]> viewers, ILogger logger, CancellationToken ct)
    {
        var envelope = new IpcEnvelope(IpcContract.LogChangedType);
        var line = JsonSerializer.Serialize(envelope, IpcJson.Options);
        var next = 0L;
        try
        {
            while (await _changes.Reader.WaitToReadAsync(ct).ConfigureAwait(false))
            {
                var wait = next - Environment.TickCount64;
                if (wait > 0)
                {
                    var delay = TimeSpan.FromMilliseconds(wait);
                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }

                next = Environment.TickCount64 + 1000;
                _changes.Reader.TryRead(out _);
                Interlocked.Exchange(ref _nextChange, null)?.TrySetResult();
                var targets = viewers();
                foreach (var target in targets)
                {
                    try
                    {
                        await target.SendAsync(line, ct).ConfigureAwait(false);
                    }
                    catch (Exception ex) when (ex is IOException or ObjectDisposedException)
                    {
                        logger.LogDebug(ex, "Journal viewer disconnected");
                    }
                }
            }
        }
        catch (OperationCanceledException ex) when (ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Journal notifications stopped");
        }
    }

    public void Dispose()
    {
        _signal?.Dispose();
        _changes.Writer.TryComplete();
    }
}
