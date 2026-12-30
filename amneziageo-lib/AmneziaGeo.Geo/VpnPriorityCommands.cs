using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static class VpnPriorityCommands
{
    public static async Task<IpcAck> ExecuteAsync(
        IStateStore store,
        IpcCommand command,
        CancellationToken ct,
        Func<string, string?>? read = null)
    {
        var result = await ExecuteWithRowsAsync(store, command, ct, read).ConfigureAwait(false);
        return result.Ack;
    }

    internal static async Task<(IpcAck Ack, LinkedVpn.Catalog? Catalog)> ExecuteWithRowsAsync(
        IStateStore store,
        IpcCommand command,
        CancellationToken ct,
        Func<string, string?>? read)
    {
        var args = command.Args;
        var expected = command.Op switch
        {
            IpcContract.OpListVpnNodes => 1,
            IpcContract.OpSelectVpnNode => 2,
            IpcContract.OpPrioritizeVpnNode
                or IpcContract.OpMoveVpnNode or IpcContract.OpRenameVpnNode => 3,
            _ => -1,
        };
        if (args.Count != expected || string.IsNullOrWhiteSpace(args[0]) || args.Any(value => value is null))
        {
            return (new IpcAck(false, "vpn-priority-invalid"), null);
        }

        var name = args[0];
        var text = read is null ? await store.GetConfigTextAsync(name, ct).ConfigureAwait(false) : read(name);
        if (string.IsNullOrWhiteSpace(text))
        {
            return (new IpcAck(false, "unknown-config"), null);
        }

        var catalog = await LinkedVpn.CatalogAsync(store, name, text, command, ct).ConfigureAwait(false);
        if (catalog is null)
        {
            return (new IpcAck(false, "vpn-priority-invalid"), null);
        }

        var payload = JsonSerializer.Serialize(catalog.Rows, IpcJson.Options);
        return (new IpcAck(true, payload), catalog);
    }
}
