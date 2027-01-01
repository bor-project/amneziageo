using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Linux.App;

internal sealed partial class LinuxAgent
{
    private void OnVpnCatalogUpdated(string config)
    {
        if (!_disposed && StateChanged is { } notify)
        {
            _ = PublishVpnCatalogAsync(notify);
        }
    }

    private async Task PublishVpnCatalogAsync(Func<CancellationToken, Task> notify)
    {
        try
        {
            await Task.Yield();
            if (!_disposed)
            {
                await notify(CancellationToken.None).ConfigureAwait(false);
            }
        }
        catch (Exception ex)
        {
            _log.Error("agent", "could not publish the linked VPN catalog", ex);
        }
    }

    private void CheckPendingVpnNode()
    {
        if (_activeVpnNode is null && _boundTarget is { } config)
        {
            OnVpnOfferReceived(config);
        }
    }

    private void OnVpnOfferReceived(string config)
    {
        var node = _activeVpnNode;
        if (!_disposed && _desiredConnected && _boundTarget == config && _boundStatus == ConnectionStatus.Connected
            && node?.Id != LinkedVpn.Original && _tunnel.RunningTransport is { } transport)
        {
            _ = CheckVpnNodeAsync(config, node, transport);
        }
    }

    private async Task CheckVpnNodeAsync(
        string config,
        VpnPriorityEntry? node,
        RunningTransportProxy transport)
    {
        bool Current() => !_disposed && _desiredConnected && _boundTarget == config
            && _boundStatus == ConnectionStatus.Connected && _tunnel.Running
            && ReferenceEquals(node, _activeVpnNode) && ReferenceEquals(transport, _tunnel.RunningTransport);

        try
        {
            await GatedAsync(async () =>
            {
                if (!Current())
                {
                    return;
                }

                if (node is null)
                {
                    var confirmed = await LinkedVpn.ConfirmOriginalAsync(_store, config, transport, CancellationToken.None).ConfigureAwait(false);
                    if (confirmed is not null && Current())
                    {
                        _activeVpnNode = confirmed;
                        await PushAsync(CancellationToken.None).ConfigureAwait(false);
                    }

                    return;
                }

                var removed = await LinkedVpn.IsRemovedAsync(_store, config, node.Id, CancellationToken.None).ConfigureAwait(false);
                if (!removed || !Current() || !await BeginVpnSwitchAsync().ConfigureAwait(false))
                {
                    return;
                }

                ForgetFailedVpnSelection(config, node.Id);
                var ack = await SetConnectionAsync("connect", CancellationToken.None, config).ConfigureAwait(false);
                if (!ack.Ok)
                {
                    _log.Error("agent", "could not switch away from the removed VPN node");
                }
            }, CancellationToken.None).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            _log.Error("agent", "could not check the active VPN node", ex);
        }
    }

    private async Task<bool> BeginVpnSwitchAsync() =>
        !_tunnel.Running || !_hold.Active || await _handoff.BeginAsync().ConfigureAwait(false);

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
            if (!await BeginVpnSwitchAsync().ConfigureAwait(false))
            {
                choices.Set(name, previous);
                var reason = IpcMessage.Key("TrafficProtection_Unavailable");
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

        if (command.Op == IpcContract.OpSelectVpnNode && _selectedTarget == name)
        {
            _personalReconnect.Clear();
        }

        return change.Ack;
    }
}
