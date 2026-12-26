using System.IO.Pipes;
using System.Security.Principal;
using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Connects to the agent's status pipe, receives snapshots, sends commands, and reconnects when the link drops.
/// </summary>
public sealed class StatusPipeClient
{
    private static readonly TimeSpan _reconnectDelay = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _defaultCommandTimeout = TimeSpan.FromSeconds(30);

    private readonly SemaphoreSlim _writeLock = new(1, 1);
    // Serializes the request->ack cycle: only one command may be in flight at a time.
    private readonly SemaphoreSlim _commandLock = new(1, 1);
    private readonly AckTurns _turns = new();
    private readonly SemaphoreSlim? _retryNow;
    private readonly Lock _retrySignal = new();
    private StatusPipeRetryDelay _retryDelay;
    private volatile StreamWriter? _writer;
    private int _connectionId;

    /// <summary>
    /// ctor
    /// </summary>
    public StatusPipeClient() : this(false)
    {
    }

    /// <summary>
    /// ctor
    /// </summary>
    public StatusPipeClient(bool backoffOnUnavailable)
    {
        _retryNow = backoffOnUnavailable ? new SemaphoreSlim(0, 1) : null;
    }

    /// <summary>
    /// Raised when the client connects to the agent.
    /// </summary>
    public event Action? Connected;

    /// <summary>
    /// Raised when the link to the agent drops.
    /// </summary>
    public event Action? Disconnected;

    /// <summary>
    /// Raised when a status snapshot is received from the agent.
    /// </summary>
    public event Action<StatusSnapshot>? SnapshotReceived;

    /// <summary>
    /// Raised when a watched link sample arrives.
    /// </summary>
    public event Action<LinkUpdate>? LinkSampleReceived;

    /// <summary>
    /// Raised when the journal changes.
    /// </summary>
    public event Action? LogChanged;

    /// <summary>
    /// Identifies the current pipe connection, or zero when disconnected.
    /// </summary>
    public int ConnectionId => _writer is null ? 0 : Volatile.Read(ref _connectionId);

    /// <summary>
    /// Whether the client is currently connected to the agent.
    /// </summary>
    public bool IsConnected => _writer is not null;

    /// <summary>
    /// When true, the client announces itself as a presence-holding UI session on every (re)connect, so
    /// the tunnel stays up only while such a session is connected. The UI sets this; transient command
    /// clients leave it false.
    /// </summary>
    public bool AnnounceUi { get; init; }

    /// <summary>
    /// How long a command waits for its acknowledgement. Geo downloads outlast the default.
    /// </summary>
    public TimeSpan CommandTimeout { get; init; } = _defaultCommandTimeout;

    /// <summary>
    /// Requests an immediate connection attempt.
    /// </summary>
    public void RetryNow()
    {
        if (_retryNow is not { } signal)
        {
            return;
        }

        lock (_retrySignal)
        {
            if (_writer is null && signal.CurrentCount == 0)
            {
                signal.Release();
            }
        }
    }

    /// <summary>
    /// Connects and reads messages until cancellation, reconnecting after drops.
    /// </summary>
    public async Task RunAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await ReadLoopAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                break;
            }
            catch (Exception)
            {
                // fall through to reconnect
            }

            Disconnected?.Invoke();
            try
            {
                if (_retryNow is { } signal)
                {
                    var delay = _retryDelay.Next();
                    await signal.WaitAsync(delay, ct).ConfigureAwait(false);
                }
                else
                {
                    await Task.Delay(_reconnectDelay, ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
                break;
            }
        }
    }

    /// <summary>
    /// Sends a command to the agent and awaits its acknowledgement.
    /// </summary>
    public async Task<IpcAck> SendCommandAsync(IpcCommand command, CancellationToken ct)
    {
        var writer = _writer;
        if (writer is null)
        {
            RetryNow();
            return new IpcAck(false, "not connected to agent");
        }

        var line = JsonSerializer.Serialize(new IpcEnvelope(IpcContract.CommandType, Command: command), IpcJson.Options);

        // One command in flight at a time: holding _commandLock across the write and the ack wait keeps
        // each request/response pair intact.
        await _commandLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var tcs = _turns.Expect();
            await _writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                await writer.WriteLineAsync(line.AsMemory(), ct).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is IOException or ObjectDisposedException)
            {
                _turns.Withdraw(tcs);
                return new IpcAck(false, $"send failed: {ex.Message}");
            }
            finally
            {
                _writeLock.Release();
            }

            using (var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct))
            {
                timeout.CancelAfter(CommandTimeout);
                try
                {
                    return await tcs.Task.WaitAsync(timeout.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    // The agent still answers in its turn; that ack must not become the reply to the next command.
                    return _turns.Abandon(tcs)
                        ? new IpcAck(false, "command timed out")
                        : await tcs.Task.ConfigureAwait(false);
                }
            }
        }
        finally
        {
            _commandLock.Release();
        }
    }

    private async Task ReadLoopAsync(CancellationToken ct)
    {
        // Impersonation level: the agent resolves which user's library the connection speaks for from the client token.
        using (var pipe = new NamedPipeClientStream(
                   ".", IpcContract.PipeName, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Impersonation))
        {
            if (_retryNow is null)
            {
                await pipe.ConnectAsync(ct).ConfigureAwait(false);
            }
            else
            {
                await pipe.ConnectAsync(0, ct).ConfigureAwait(false);
            }

            var encoding = new UTF8Encoding(false);
            using (var writer = new StreamWriter(pipe, encoding, 1024, leaveOpen: true) { AutoFlush = true })
            using (var reader = new StreamReader(pipe, encoding, false, 1024, leaveOpen: true))
            {
                Interlocked.Increment(ref _connectionId);
                _writer = writer;
                _retryNow?.Wait(0);

                // Announce presence through the correlated command path (fire-and-forget) so its ack is
                // matched to its own waiter. Written out of band, its ack could be consumed by a real
                // command's waiter and shift every following response by one (a routing load then showed
                // the settings JSON as a rule).
                if (AnnounceUi)
                {
                    _ = AnnounceUiAsync(ct);
                }

                Connected?.Invoke();

                try
                {
                    while (!ct.IsCancellationRequested)
                    {
                        var line = await reader.ReadLineAsync(ct).ConfigureAwait(false);
                        if (line is null)
                        {
                            break;
                        }

                        if (line.Length == 0)
                        {
                            continue;
                        }

                        Dispatch(line);
                    }
                }
                finally
                {
                    _writer = null;
                    _turns.Fail(new IpcAck(false, "disconnected"));
                }
            }
        }
    }

    private async Task AnnounceUiAsync(CancellationToken ct)
    {
        try
        {
            await SendCommandAsync(new IpcCommand(IpcContract.OpAttachUi, []), ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
    }

    private void Dispatch(string line)
    {
        var envelope = JsonSerializer.Deserialize<IpcEnvelope>(line, IpcJson.Options);
        if (envelope is { Type: IpcContract.SnapshotType, Snapshot: not null })
        {
            _retryDelay.Reset();
            SnapshotReceived?.Invoke(envelope.Snapshot);
        }
        else if (envelope is { Type: IpcContract.AckType, Ack: not null })
        {
            _turns.Deliver(envelope.Ack);
        }
        else if (envelope is { Type: IpcContract.LinkSampleType, Link: not null })
        {
            LinkSampleReceived?.Invoke(envelope.Link);
        }
        else if (envelope is { Type: IpcContract.LogChangedType })
        {
            LogChanged?.Invoke();
        }
    }
}
