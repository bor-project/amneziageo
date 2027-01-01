using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal partial class AgentStatusBroker
{
    private readonly SemaphoreSlim _vpnNodeGate = new(1, 1);

    private void OnVpnCatalogUpdated(string config)
    {
        _ = PublishVpnCatalogAsync();
    }

    private async Task PublishVpnCatalogAsync()
    {
        try
        {
            await Task.Yield();
            await BroadcastIfChangedAsync(CancellationToken.None, includeTray: false).ConfigureAwait(false);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "could not publish the linked VPN catalog");
        }
    }

    protected virtual bool AnotherVpnOwner => control.Running && !Owns(CurrentScope);

    protected virtual AgentControl? VpnMember(string name) =>
        control.Running && control.RunningTarget == name ? control : null;

    protected virtual async Task<IpcAck> ConnectNodeAsync(string name, CancellationToken ct)
    {
        var target = new[] { name };
        var selected = await SelectConfigAsync(target, ct).ConfigureAwait(false);
        if (!selected.Ok)
        {
            return selected;
        }

        var connect = new[] { "connect" };
        return await SetConnectionAsync(connect, ct).ConfigureAwait(false);
    }

    private async Task<IpcAck> ApplyVpnNodeAsync(IpcCommand command, CancellationToken ct)
    {
        await _vpnNodeGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var selecting = command.Op == IpcContract.OpSelectVpnNode;
            var count = selecting ? 2 : 3;
            var name = command.Args.Count == count ? command.Args[0] : null;
            if (string.IsNullOrWhiteSpace(name))
            {
                return new IpcAck(false, "vpn-priority-invalid");
            }

            if (selecting && AnotherVpnOwner)
            {
                var message = IpcMessage.Key("Agent_TunnelOwnedByOther");
                return new IpcAck(false, message);
            }

            var member = AnotherVpnOwner ? null : VpnMember(name);
            var activeId = member is { CanCarry: true }
                ? member.ActiveVpnNodeFor(name)?.Id ?? LinkedVpn.Original : null;
            var requested = member is not null;
            var (ack, needsDial) = await VpnNodeChange.ApplyAsync(store, command, requested, activeId, ct).ConfigureAwait(false);
            if (!ack.Ok || AnotherVpnOwner)
            {
                return ack;
            }

            member = VpnMember(name);
            if (member is not null)
            {
                if (!member.Running && selecting && needsDial)
                {
                    member.SetRunning(true);
                }

                member.ApplyVpnSelection(needsDial);
            }
            else if (needsDial && selecting && !requested)
            {
                var result = await ConnectNodeAsync(name, ct).ConfigureAwait(false);
                if (!result.Ok)
                {
                    var selections = VpnNodeSelections.For(store);
                    selections.Clear(name);
                    return result;
                }
            }

            return ack;
        }
        finally
        {
            _vpnNodeGate.Release();
        }
    }
}
