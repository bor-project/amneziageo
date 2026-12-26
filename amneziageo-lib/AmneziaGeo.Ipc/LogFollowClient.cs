using System.Globalization;
using System.IO.Pipes;
using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Ipc;

/// <summary>
/// A request for changes to a journal window.
/// </summary>
public readonly record struct LogFollowQuery(
    string Table,
    int Limit,
    string Level,
    string Search,
    long OldestId,
    long NewestId)
{
    internal IpcCommand Command()
    {
        var culture = CultureInfo.InvariantCulture;
        return new IpcCommand(IpcContract.OpWaitLog,
        [
            Table, Limit.ToString(culture), "0", Level, Search,
            OldestId.ToString(culture), NewestId.ToString(culture)
        ]);
    }
}

/// <summary>
/// A journal window ordered by descending row ID.
/// </summary>
public sealed record LogWindow
{
    public IReadOnlyList<string> Lines { get; init; } = [];
    public IReadOnlyList<long>? Ids { get; init; }
    public long FirstId { get; init; }
    public bool IsDelta { get; init; }
    public bool HasOlder { get; init; }
    public int MatchCount { get; init; }
}

/// <summary>
/// Waits for a change to the journal window.
/// </summary>
public interface ILogFollowSession : IDisposable
{
    Task<LogWindow> WaitAsync(LogFollowQuery query, CancellationToken ct);
}

/// <summary>
/// Waits for journal rows on a separate pipe.
/// </summary>
public sealed class LogFollowClient : ILogFollowSession
{
    private readonly NamedPipeClientStream _pipe;
    private readonly StreamReader _reader;

    /// <summary>
    /// ctor
    /// </summary>
    private LogFollowClient(NamedPipeClientStream pipe)
    {
        _pipe = pipe;
        var encoding = new UTF8Encoding(false);
        _reader = new StreamReader(pipe, encoding, false, 1024, leaveOpen: true);
    }

    /// <summary>
    /// Opens a journal connection.
    /// </summary>
    public static async Task<LogFollowClient> ConnectAsync(
        CancellationToken ct,
        string pipeName = IpcContract.LogFollowPipe)
    {
        var pipe = new NamedPipeClientStream(".", pipeName, PipeDirection.InOut, PipeOptions.Asynchronous);
        try
        {
            await pipe.ConnectAsync(2000, ct).ConfigureAwait(false);
            return new LogFollowClient(pipe);
        }
        catch
        {
            await pipe.DisposeAsync().ConfigureAwait(false);
            throw;
        }
    }

    /// <summary>
    /// Reads the next change with one outstanding request. Reconnects require a new client after cancellation or failure.
    /// </summary>
    public async Task<LogWindow> WaitAsync(LogFollowQuery query, CancellationToken ct)
    {
        var command = query.Command();
        var request = new IpcEnvelope(IpcContract.CommandType, Command: command);
        var line = JsonSerializer.Serialize(request, IpcJson.Options);
        var bytes = Encoding.UTF8.GetBytes(line + "\n");
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var replyLimit = TimeSpan.FromSeconds(45);
        timeout.CancelAfter(replyLimit);
        try
        {
            await _pipe.WriteAsync(bytes, timeout.Token).ConfigureAwait(false);
            var reply = await _reader.ReadLineAsync(timeout.Token).ConfigureAwait(false);
            if (reply is null)
            {
                throw new EndOfStreamException("The journal connection closed");
            }

            var envelope = JsonSerializer.Deserialize<IpcEnvelope>(reply, IpcJson.Options);
            if (envelope is not { Type: IpcContract.AckType, Ack: { } ack } || !ack.Ok)
            {
                throw new IOException(envelope?.Ack?.Message ?? "Invalid journal reply");
            }

            return JsonSerializer.Deserialize<LogWindow>(ack.Message, IpcJson.Options)
                ?? throw new IOException("Missing journal window");
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TimeoutException("The journal did not respond", ex);
        }
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _pipe.Dispose();
        _reader.Dispose();
    }
}
