using System.Globalization;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class VpnPriorityCommands
{
    public static async Task<IpcAck> ExecuteAsync(IStateStore store, IpcCommand command, CancellationToken ct,
        Func<string, string?>? read = null)
    {
        var args = command.Args;
        var change = command.Op == IpcContract.OpPrioritizeVpnNode;
        if ((!change && command.Op != IpcContract.OpListVpnNodes) || args.Count != (change ? 3 : 1)
            || string.IsNullOrWhiteSpace(args[0]))
        {
            return new IpcAck(false, "vpn-priority-invalid");
        }

        var name = args[0];
        var text = read is null ? await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) : read(name);
        if (string.IsNullOrWhiteSpace(text))
        {
            return new IpcAck(false, "unknown-config");
        }

        if (change && (args[1] is not { Length: > 0 and <= 52 }
            || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || !await LinkedVpn.PrioritizeAsync(store, name, text, args[1], index, ct).ConfigureAwait(false)))
        {
            return new IpcAck(false, "vpn-priority-invalid");
        }

        var nodes = await LinkedVpn.ListAsync(store, name, text, ct).ConfigureAwait(false);
        var rows = nodes.Select(node => new VpnPriorityEntry(node.Id, node.Host, node.Port)).ToArray();
        return rows.All(VpnPriorityEntry.Usable)
            ? new IpcAck(true, JsonSerializer.Serialize(rows, IpcJson.Options))
            : new IpcAck(false, "vpn-priority-invalid");
    }
}
