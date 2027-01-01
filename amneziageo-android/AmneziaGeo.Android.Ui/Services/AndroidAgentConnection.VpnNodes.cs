using AmneziaGeo.Android.Engine;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Android.Ui.Services;

internal sealed partial class AndroidAgentConnection
{
    private readonly SemaphoreSlim _vpnNodeGate = new(1, 1);
    private VpnPriorityEntry? _activeVpnNode;
    private bool _vpnNodeFallback;
    private int _connectionVersion;
    private string? _restorePending;

    private void RestoreVpnNode(string? previous = null)
    {
        if ((_boundTarget ?? previous) is not { } config)
        {
            _activeVpnNode = null;
            return;
        }

        var request = VpnBridge.ReadRequest();
        _activeVpnNode = _boundStatus == ConnectionStatus.Connected && request?.Name == config
            && request.Config == _configs.GetValueOrDefault(config)
            ? VpnBridge.ReadRunningVpnNode(request)
            : null;
        if (_vpnNodeGate.CurrentCount == 0)
        {
            Interlocked.Exchange(ref _restorePending, config);
            if (_vpnNodeGate.CurrentCount == 0)
            {
                return;
            }
        }

        if (request?.Name != config)
        {
            return;
        }

        var accepted = VpnBridge.ReadRunningSession(config);
        if (accepted is not null && request.SessionId != accepted.SessionId)
        {
            return;
        }

        var choices = VpnNodeSelections.For(_store);
        choices.Set(config, request.VpnSelection);
    }

    public event Action<string>? VpnCatalogUpdated;

    private void OnVpnCatalogUpdated(string config)
    {
        VpnCatalogUpdated?.Invoke(config);
    }

    private void OnVpnOfferReceived(string config)
    {
        if (_disposed || !_active || _boundTarget != config || _boundStatus != ConnectionStatus.Connected)
        {
            return;
        }

        if (_activeVpnNode is { Id: not LinkedVpn.Original } node)
        {
            var version = Volatile.Read(ref _connectionVersion);
            _ = CheckVpnNodeAsync(config, node.Id, version, _geoChecks.Token);
        }
        else if (_activeVpnNode is null)
        {
            _ = RefreshRunningTransportLaterAsync(linkedOnly: true);
        }
    }

    private void PublishConfirmedNode(VpnRequest request, int version)
    {
        bool Current() => !_disposed && _active && _boundStatus == ConnectionStatus.Connected
            && _boundTarget == request.Name && request.Config == _configs.GetValueOrDefault(request.Name)
            && version == Volatile.Read(ref _connectionVersion) && _activeVpnNode is null;

        if (!Current() || VpnBridge.ReadRunningVpnNode(request) is not { } node
            || VpnBridge.ReadRunningSession(request.Name)?.SessionId != request.SessionId || !Current())
        {
            return;
        }

        if (Interlocked.CompareExchange(ref _activeVpnNode, node, null) is null)
        {
            PushSnapshot();
        }
    }

    private async Task CheckVpnNodeAsync(
        string config,
        string activeId,
        int version,
        CancellationToken ct)
    {
        bool Current() => !_disposed && _active && _boundTarget == config && _boundStatus == ConnectionStatus.Connected
            && version == Volatile.Read(ref _connectionVersion) && _activeVpnNode?.Id == activeId;

        try
        {
            await _vpnNodeGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (!Current() || VpnBridge.ReadRequest() is not { } request || request.Name != config
                    || request.Config != _configs.GetValueOrDefault(config))
                {
                    return;
                }

                var removed = await LinkedVpn.IsRemovedAsync(_store, config, activeId, ct, request.Config).ConfigureAwait(false);
                if (!removed || !Current() || request.Config != _configs.GetValueOrDefault(config)
                    || VpnBridge.ReadRunningSession(config)?.SessionId != request.SessionId
                    || VpnBridge.ReadRunningVpnNode(request)?.Id != activeId
                    || request.VpnSelection is { } manual && manual.Id != activeId
                    || !VpnBridge.ChangeVpnSelection(request.SessionId, request.VpnSelection, null))
                {
                    return;
                }

                var choices = VpnNodeSelections.For(_store);
                choices.Clear(config);
                var started = await SetConnectionAsync("connect", config).ConfigureAwait(false);
                if (!started.Ok)
                {
                    RequireRestart();
                }
            }
            finally
            {
                ReleaseVpnNodeGate();
            }
        }
        catch (System.OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _log.Error("agent", "could not check the active VPN node", ex);
        }
    }

    private async Task<IpcAck> ExecuteVpnNodeAsync(IpcCommand command)
    {
        await EnsureInitAsync().ConfigureAwait(false);
        var ct = _geoChecks.Token;
        await _vpnNodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (command.Args.Count == 0 || string.IsNullOrWhiteSpace(command.Args[0]))
            {
                return new IpcAck(false, "vpn-priority-invalid");
            }

            var name = command.Args[0];
            var version = Volatile.Read(ref _connectionVersion);
            var text = _configs.GetValueOrDefault(name);
            var requested = _active && _boundTarget == name;
            var activeId = requested && _boundStatus == ConnectionStatus.Connected
                ? _activeVpnNode?.Id ?? LinkedVpn.Original
                : null;
            var choices = VpnNodeSelections.For(_store);
            var previous = choices.Get(name);
            var change = await Task.Run(
                () => VpnNodeChange.ApplyAsync(_store, command, requested, activeId, ct, _ => text), ct).ConfigureAwait(false);
            if (!change.Ack.Ok || command.Op == IpcContract.OpListVpnNodes)
            {
                return change.Ack;
            }

            var selecting = command.Op == IpcContract.OpSelectVpnNode;
            if (version != Volatile.Read(ref _connectionVersion) || text != _configs.GetValueOrDefault(name))
            {
                if (selecting)
                {
                    var restore = _active && _boundTarget == name ? previous : null;
                    choices.Set(name, restore);
                    RestoreVpnNode();
                }

                return new IpcAck(false, "vpn-priority-invalid");
            }

            if (!selecting)
            {
                OnVpnCatalogUpdated(name);
            }

            if (change.Dial)
            {
                if (!requested)
                {
                    RememberSelection(name);
                }

                var started = await SetConnectionAsync("connect", name).ConfigureAwait(false);
                if (!started.Ok || started.Message == "cancelled")
                {
                    if (selecting && version + 1 == Volatile.Read(ref _connectionVersion))
                    {
                        choices.Set(name, previous);
                    }

                    RestoreVpnNode();
                    PushSnapshot();
                    return started;
                }
            }
            else if (selecting && requested)
            {
                var selection = choices.Get(name);
                var request = VpnBridge.ReadRequest();
                var accepted = VpnBridge.ReadRunningSession(name);
                if (request?.Name != name || accepted?.SessionId != request.SessionId
                    || !VpnBridge.ChangeVpnSelection(request.SessionId, previous, selection))
                {
                    choices.Set(name, previous);
                    RestoreVpnNode();
                    return new IpcAck(false, "vpn-priority-invalid");
                }
            }
            else if (command.Op == IpcContract.OpPrioritizeVpnNode && requested && _boundTarget == name)
            {
                await RefreshRunningTransportAsync().ConfigureAwait(false);
            }

            PushSnapshot();
            return change.Ack;
        }
        finally
        {
            ReleaseVpnNodeGate();
        }
    }

    private void ReleaseVpnNodeGate()
    {
        _vpnNodeGate.Release();
        if (Interlocked.Exchange(ref _restorePending, null) is { } pending)
        {
            RestoreVpnNode(pending);
            PushSnapshot();
        }
    }
}
