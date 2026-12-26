using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Windows.Ui.Services;

/// <summary>
/// Holds the agent connection and surfaces status snapshots.
/// </summary>
internal sealed class AgentConnection : IAgentConnection, IQuicCapabilitySource, ILinkSampleSource, ILogChangeSource, ILogFollowSource
{
    // Real UI presence; the agent keeps the tunnel up only while a UI is attached.
    private readonly StatusPipeClient _client = new(backoffOnUnavailable: true) { AnnounceUi = true };
    private readonly CancellationTokenSource _cts = new();
    private readonly Lock _quicCheckGate = new();
    private Task<bool?>? _quicCheck;
    private Task? _loop;
    private bool _disposed;

    /// <summary>
    /// Raised when the connection to the agent opens.
    /// </summary>
    public event Action? Connected;

    /// <summary>
    /// Raised when the connection to the agent drops.
    /// </summary>
    public event Action? Disconnected;

    /// <summary>
    /// Raised when a status snapshot arrives.
    /// </summary>
    public event Action<StatusSnapshot>? SnapshotReceived;

    /// <inheritdoc/>
    public event Action<LinkUpdate>? LinkSampleReceived;

    /// <inheritdoc/>
    public event Action? LogChanged;

    /// <summary>
    /// Starts the background connection loop.
    /// </summary>
    public void Start()
    {
        _client.Connected += () => Connected?.Invoke();
        _client.Disconnected += () => Disconnected?.Invoke();
        _client.SnapshotReceived += snapshot => SnapshotReceived?.Invoke(snapshot);
        _client.LinkSampleReceived += sample => LinkSampleReceived?.Invoke(sample);
        _client.LogChanged += () => LogChanged?.Invoke();
        _client.Connected += () => ClientLog.Attach(SendLogAsync);
        _client.Disconnected += ClientLog.Detach;
        _loop = _client.RunAsync(_cts.Token);
    }

    /// <summary>
    /// Requests an immediate connection attempt.
    /// </summary>
    public void RetryNow()
    {
        _client.RetryNow();
    }

    /// <summary>
    /// Sends a command and localizes the reply.
    /// </summary>
    public async Task<IpcAck> SendCommandAsync(IpcCommand command)
    {
        var ack = await _client.SendCommandAsync(command, _cts.Token);
        return IpcMessage.TryParse(ack.Message, out var key, out var args)
            ? ack with { Message = Loc.Instance.Get(key, args) }
            : ack;
    }

    /// <summary>
    /// Sends a command and returns the raw reply, keeping its localization key so the caller can branch on it.
    /// </summary>
    public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => _client.SendCommandAsync(command, _cts.Token);

    public bool? QuicSupported => Volatile.Read(ref _quicCheck) is { IsCompletedSuccessfully: true } check ? check.Result : null;

    public Task<bool?> CheckQuicSupportAsync()
    {
        lock (_quicCheckGate)
        {
            if (_quicCheck is { IsCompleted: false } pending)
            {
                return pending;
            }

            if (QuicSupported is bool supported)
            {
                return Task.FromResult<bool?>(supported);
            }

            var check = QueryQuicSupportAsync();
            Volatile.Write(ref _quicCheck, check);
            return check;
        }
    }

    private async Task<bool?> QueryQuicSupportAsync()
    {
        try
        {
            var command = new IpcCommand(IpcContract.OpCheckQuicSupport, []);
            var ack = await SendCommandRawAsync(command).ConfigureAwait(false);
            return ack.Ok && bool.TryParse(ack.Message, out var supported) ? supported : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            return null;
        }
    }

    public async Task<ILogFollowSession> OpenLogFollowAsync(CancellationToken ct) =>
        await LogFollowClient.ConnectAsync(ct).ConfigureAwait(false);

    // Hands a client log row to the agent.
    private async Task<bool> SendLogAsync(ClientLogRow row)
    {
        var ack = await _client.SendCommandAsync(new IpcCommand(IpcContract.OpLogClient, row.Args()), _cts.Token).ConfigureAwait(false);
        return ack.Ok;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        ClientLog.Detach();
        _cts.Cancel();
        _cts.Dispose();
    }
}
