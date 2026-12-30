using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Linux.App;

internal sealed partial class LinuxAgent
{
    private async Task<IpcAck> ExecuteVpnNodeAsync(IpcCommand command, CancellationToken ct)
    {
        if (command.Args.Count == 0 || string.IsNullOrWhiteSpace(command.Args[0]))
        {
            return new IpcAck(false, "vpn-priority-invalid");
        }

        var name = command.Args[0];
        var requested = _desiredConnected && _boundTarget == name;
        var activeId = requested && _boundStatus == ConnectionStatus.Connected
            ? ActiveVpnId ?? LinkedVpn.Original
            : null;
        var choices = VpnNodeSelections.For(_store);
        var previous = choices.Get(name);
        var change = await VpnNodeChange.ApplyAsync(_store, command, requested, activeId, ct).ConfigureAwait(false);
        if (!change.Ack.Ok || command.Op == IpcContract.OpListVpnNodes)
        {
            return change.Ack;
        }

        if (change.Dial)
        {
            if (_tunnel.Running && _hold.Active && !await _handoff.BeginAsync().ConfigureAwait(false))
            {
                choices.Set(name, previous);
                var reason = IpcMessage.Key("MainVm_NoticeConnectFailed_NoHandshake");
                return new IpcAck(false, reason);
            }

            var started = await SetConnectionAsync("connect", ct, name).ConfigureAwait(false);
            if (!started.Ok)
            {
                choices.Set(name, previous);
                return started;
            }

            if (!requested && _selectedTarget != name)
            {
                await StoreSelectedTargetAsync(name, ct).ConfigureAwait(false);
            }
        }
        else
        {
            await PushAsync(ct).ConfigureAwait(false);
        }

        return change.Ack;
    }
}
