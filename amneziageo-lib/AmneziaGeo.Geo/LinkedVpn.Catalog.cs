using System.Globalization;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public static partial class LinkedVpn
{
    internal sealed record Catalog(VpnPriorityEntry[] Rows, string PreviousPrimary, string Primary);

    internal static async Task<Catalog?> CatalogAsync(
        IStateStore store,
        string name,
        string text,
        IpcCommand command,
        CancellationToken ct)
    {
        var op = command.Op;
        var args = command.Args;
        var editing = op is IpcContract.OpRenameVpnNode or IpcContract.OpMoveVpnNode;
        var changing = op == IpcContract.OpSelectVpnNode;
        var priority = op == IpcContract.OpPrioritizeVpnNode;
        var writing = editing || changing || priority;
        var generation = ServerOfferStore.CacheGeneration(store, name);
        using var lease = writing
            ? await ServerOfferStore.EnterCacheWriteAsync(store, name, generation, ct).ConfigureAwait(false)
            : null;
        if (writing && lease is null)
        {
            return null;
        }

        var verified = await ReadAsync(store, name, text, ct).ConfigureAwait(false);
        var order = await OrderAsync(store, verified, ct).ConfigureAwait(false);
        var nodes = Ordered(text, verified, order);
        var entries = nodes.Select(node => new VpnPriorityEntry(node.Id, node.Host, node.Port)).ToArray();
        if (!entries.All(VpnPriorityEntry.Usable))
        {
            return null;
        }

        if (verified is null)
        {
            return writing ? null : new Catalog(entries, Original, Original);
        }

        var catalog = TransportProxyCatalog.For(store);
        var proxy = await catalog.SelectionAsync(name, ct).ConfigureAwait(false);
        var direct = !proxy.Enabled || proxy.Reference is null && !proxy.Automatic;
        var previousPrimary = direct ? entries[0].Id : Original;
        var key = verified.OrderKey + ":display";
        var saved = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        var display = ReadDisplay(verified, saved);
        if (editing)
        {
            if (!EditDisplay(display, op, args[1], args[2]))
            {
                return null;
            }

            var lines = display.Select(pair => $"{pair.Key}\t{pair.Value}");
            var value = string.Join('\n', lines);
            await store.SetSettingAsync(key, value, ct).ConfigureAwait(false);
        }

        if (priority)
        {
            var id = args[1];
            if (id is not { Length: > 0 and <= 52 }
                || !int.TryParse(args[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index)
                || index < 0 || index >= entries.Length)
            {
                return null;
            }

            var sorted = entries.ToList();
            var position = sorted.FindIndex(entry => entry.Id == id);
            if (position < 0)
            {
                return null;
            }

            sorted.RemoveAt(position);
            sorted.Insert(index, entries[position]);
            entries = [.. sorted];
            var ids = entries.Select(entry => entry.Id);
            var value = string.Join('\n', ids);
            await store.SetSettingAsync(verified.OrderKey, value, ct).ConfigureAwait(false);
        }

        if (editing || priority)
        {
            ServerOfferStore.MarkVpnCatalogChanged(store, name);
        }

        if (changing)
        {
            ct.ThrowIfCancellationRequested();
            var id = args[1];
            if (!direct || !display.ContainsKey(id))
            {
                return null;
            }

            var choices = VpnNodeSelections.For(store);
            var choice = new VpnNodeSelection(id);
            choices.Set(name, choice);
        }

        var positions = display.Keys.Select((id, index) => (id, index)).ToDictionary(x => x.id, x => x.index);
        for (var index = 0; index < entries.Length; index++)
        {
            var entry = entries[index];
            entries[index] = entry with
            {
                Alias = display[entry.Id],
                DisplayOrder = positions[entry.Id],
                CanSelect = direct,
            };
        }

        var primary = direct ? entries[0].Id : Original;
        return new Catalog(entries, previousPrimary, primary);
    }

    private static OrderedDictionary<string, string?> ReadDisplay(Verified verified, string? saved)
    {
        var allowed = verified.Choices.Select(choice => choice.Node.Id).Prepend(Original).ToArray();
        var result = new OrderedDictionary<string, string?>(StringComparer.Ordinal);
        if (!string.IsNullOrEmpty(saved))
        {
            foreach (var line in saved.Split('\n', 129))
            {
                var fields = line.Split('\t', 2);
                if (fields.Length != 2 || !allowed.Contains(fields[0]) || !ValidAlias(fields[1]))
                {
                    continue;
                }

                var alias = fields[1].Length > 0 ? fields[1] : null;
                result.TryAdd(fields[0], alias);
            }
        }

        foreach (var id in allowed)
        {
            result.TryAdd(id, null);
        }

        return result;
    }

    private static bool ValidAlias(string value) =>
        value.Length <= 80 && !value.Any(char.IsControl);

    private static bool EditDisplay(
        OrderedDictionary<string, string?> display,
        string op,
        string id,
        string value)
    {
        if (!display.TryGetValue(id, out var previous))
        {
            return false;
        }

        if (op == IpcContract.OpRenameVpnNode)
        {
            if (!ValidAlias(value))
            {
                return false;
            }

            var alias = value.Trim();
            display[id] = alias.Length == 0 ? null : alias;
            return true;
        }

        if (!int.TryParse(value, NumberStyles.None, CultureInfo.InvariantCulture, out var index)
            || index < 0 || index >= display.Count)
        {
            return false;
        }

        display.Remove(id);
        display.Insert(index, id, previous);
        return true;
    }
}
