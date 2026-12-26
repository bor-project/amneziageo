using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;

namespace AmneziaGeo.Linux.Ui.Services;

/// <summary>
/// Holds the agent connection and surfaces status snapshots.
/// </summary>
internal sealed class AgentConnection : IAgentConnection, IQuicCapabilitySource, ILinkSampleSource, ILogChangeSource
{
    private readonly StatusPipeClient _client = new(backoffOnUnavailable: true) { AnnounceUi = true };
    private readonly CancellationTokenSource _cts = new();
    private readonly QuicCapabilityCheck _quicCapability;
    private Task? _loop;
    private bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    public AgentConnection()
    {
        _quicCapability = new QuicCapabilityCheck(SendCommandRawAsync);
    }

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
        _loop = _client.RunAsync(_cts.Token);
    }

    public void RetryNow() => _client.RetryNow();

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
    /// Sends a command and returns the raw reply.
    /// </summary>
    public async Task<IpcAck> SendCommandRawAsync(IpcCommand command)
    {
        var ack = await _client.SendCommandAsync(command, _cts.Token).ConfigureAwait(false);
        if (!ack.Ok && command.Op == IpcContract.OpWatchLink
            && IpcMessage.TryParse(ack.Message, out var key, out var args)
            && key == "Linux_OpNotWired" && args is [IpcContract.OpWatchLink])
        {
            return ack with { Message = $"unknown command: {IpcContract.OpWatchLink}" };
        }

        return ack;
    }

    public bool? QuicSupported => _quicCapability.Supported;

    public Task<bool?> CheckQuicSupportAsync() => _quicCapability.CheckAsync();

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _cts.Cancel();
        _cts.Dispose();
    }
}
