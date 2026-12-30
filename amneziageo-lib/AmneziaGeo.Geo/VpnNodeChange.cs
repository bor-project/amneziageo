using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class VpnNodeChange
{
    public static bool NeedsDial(
        string op,
        bool requested,
        string? activeId,
        string? previousPrimary,
        string? primary,
        VpnNodeSelection? selection)
    {
        if (op == IpcContract.OpSelectVpnNode)
        {
            return selection is not null && (!requested || selection.Id != activeId);
        }

        return op == IpcContract.OpPrioritizeVpnNode && selection is null && requested
            && primary is not null && primary != previousPrimary && primary != activeId;
    }

    public static async Task<(IpcAck Ack, bool Dial)> ApplyAsync(
        IStateStore store,
        IpcCommand command,
        bool requested,
        string? activeId,
        CancellationToken ct,
        Func<string, string?>? read = null)
    {
        var result = await VpnPriorityCommands.ExecuteWithRowsAsync(store, command, ct, read).ConfigureAwait(false);
        if (!result.Ack.Ok || result.Catalog is not { } catalog)
        {
            return (result.Ack, false);
        }

        var choices = VpnNodeSelections.For(store);
        var selection = choices.Get(command.Args[0]);
        var dial = NeedsDial(command.Op, requested, activeId, catalog.PreviousPrimary, catalog.Primary, selection);
        return (result.Ack, dial);
    }
}
