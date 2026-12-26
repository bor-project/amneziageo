using AmneziaGeo.Ipc;

namespace AmneziaGeo.Ui.Services;

/// <summary>
/// Checks QUIC support in the agent.
/// </summary>
public sealed class QuicCapabilityCheck
{
    private readonly Func<IpcCommand, Task<IpcAck>> _send;
    private readonly Lock _quicCheckGate = new();
    private Task<bool?>? _quicCheck;

    /// <summary>
    /// ctor
    /// </summary>
    public QuicCapabilityCheck(Func<IpcCommand, Task<IpcAck>> send)
    {
        _send = send;
    }

    public bool? Supported => Volatile.Read(ref _quicCheck) is { IsCompletedSuccessfully: true } check ? check.Result : null;

    public Task<bool?> CheckAsync()
    {
        lock (_quicCheckGate)
        {
            if (_quicCheck is { IsCompleted: false } pending)
            {
                return pending;
            }

            if (Supported is bool supported)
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
            var ack = await _send(command).ConfigureAwait(false);
            return ack.Ok && bool.TryParse(ack.Message, out var supported) ? supported : null;
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            return null;
        }
    }
}
