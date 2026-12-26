using System.Diagnostics;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal partial class AgentStatusBroker
{
    private static readonly TimeSpan _logFollowLimit = TimeSpan.FromSeconds(30);

    internal async Task HandleLogFollowAsync(NamedPipeServerStream stream, CancellationToken ct)
    {
        using var pipe = stream;
        var encoding = new UTF8Encoding(false);
        using var reader = new StreamReader(pipe, encoding, false, 1024, leaveOpen: true);
        using var connectionStop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var stopping = connectionStop.Token;
        string? table = null;
        LogChangeFeed? feed = null;
        var read = reader.ReadLineAsync(stopping).AsTask();
        LogFollowState? last = null;
        try
        {
            while (await read.ConfigureAwait(false) is { } line)
            {
                var message = JsonSerializer.Deserialize<IpcEnvelope>(line, IpcJson.Options);
                if (message is not { Type: IpcContract.CommandType, Command: { Op: IpcContract.OpWaitLog } command }
                    || !TryReadLogOptions(command.Args, out var query) || query.BeforeId is not null)
                {
                    var invalid = new IpcAck(false, "invalid journal request");
                    await ReplyLogFollowAsync(pipe, invalid, stopping).ConfigureAwait(false);
                    return;
                }

                if (table != query.Table)
                {
                    ReleaseLogFollower(table, feed);
                    table = query.Table;
                    feed = null;
                    last = null;
                }

                if (feed is null)
                {
                    lock (_gate)
                    {
                        feed = GetLogFeed(query.Table, ct);
                        if (feed is not null)
                        {
                            feed.Followers++;
                        }
                    }
                }

                using var requestStop = CancellationTokenSource.CreateLinkedTokenSource(stopping);
                read = reader.ReadLineAsync(stopping).AsTask();
                var result = WaitLogFollowAsync(query, feed, last, _logFollowLimit, requestStop.Token);
                var finished = await Task.WhenAny(read, result).ConfigureAwait(false);
                if (finished == read)
                {
                    requestStop.Cancel();
                    await result.ConfigureAwait(false);
                    return;
                }

                var next = await result.ConfigureAwait(false);
                last = next.State;
                var ack = EncodeLogWindow(next.Window);
                await ReplyLogFollowAsync(pipe, ack, stopping).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException or JsonException)
        {
            logger.LogDebug(ex, "Journal connection closed");
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Journal read failed");
        }
        finally
        {
            connectionStop.Cancel();
            try
            {
                await read.ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException or OperationCanceledException)
            {
                logger.LogDebug(ex, "Journal input closed");
            }

            ReleaseLogFollower(table, feed);
        }
    }

    private void ReleaseLogFollower(string? table, LogChangeFeed? feed)
    {
        lock (_gate)
        {
            if (feed is not null)
            {
                feed.Followers--;
            }

            StopLogFeedIfIdle(table);
        }
    }

    private static ValueTask ReplyLogFollowAsync(Stream stream, IpcAck ack, CancellationToken ct)
    {
        var response = new IpcEnvelope(IpcContract.AckType, Ack: ack);
        var json = JsonSerializer.Serialize(response, IpcJson.Options);
        var line = Encoding.UTF8.GetBytes(json + "\n");
        return stream.WriteAsync(line, ct);
    }

    private readonly record struct LogFollowState(LogReadOptions Query, long NewestId, Task? Change);

    private async Task<(LogWindow Window, LogFollowState State)> WaitLogFollowAsync(
        LogReadOptions query,
        LogChangeFeed? feed,
        LogFollowState? last,
        TimeSpan limit,
        CancellationToken ct)
    {
        var started = Stopwatch.GetTimestamp();
        var newestId = query.Tail?.NewestId ?? 0;
        var change = feed?.Observe();
        var continued = last is { } state && state.NewestId == newestId
            && state.Query.Table == query.Table && state.Query.Search == query.Search
            && state.Query.Level == query.Level && state.Query.Limit == query.Limit;
        if (continued && last?.Change == change)
        {
            await WaitForJournalAsync(change, limit, ct).ConfigureAwait(false);
            change = feed?.Observe();
        }

        var window = await QueryLogWindowAsync(query, ct).ConfigureAwait(false);
        if (!continued && window.Lines.Count == 0 && (newestId == 0 || window.IsDelta))
        {
            var remaining = limit - Stopwatch.GetElapsedTime(started);
            if (remaining > TimeSpan.Zero)
            {
                await WaitForJournalAsync(change, remaining, ct).ConfigureAwait(false);
                change = feed?.Observe();
                window = await QueryLogWindowAsync(query, ct).ConfigureAwait(false);
            }
        }

        var latest = window.Ids is { Count: > 0 } ids ? ids[0] : window.IsDelta ? newestId : 0;
        var next = new LogFollowState(query, latest, change);
        return (window, next);
    }

    private static async Task WaitForJournalAsync(Task? change, TimeSpan limit, CancellationToken ct)
    {
        if (change is null)
        {
            await Task.Delay(limit, ct).ConfigureAwait(false);
            return;
        }

        try
        {
            await change.WaitAsync(limit, ct).ConfigureAwait(false);
        }
        catch (TimeoutException)
        {
        }
    }
}
