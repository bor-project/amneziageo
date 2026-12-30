using System.Runtime.CompilerServices;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed class VpnNodeSelections
{
    private static readonly ConditionalWeakTable<IStateStore, VpnNodeSelections> Stores = new();
    private readonly Dictionary<string, VpnNodeSelection> _choices = new(StringComparer.Ordinal);
    private readonly Lock _gate = new();

    public static VpnNodeSelections For(IStateStore store) => Stores.GetOrCreateValue(store);

    public VpnNodeSelection? Get(string name)
    {
        lock (_gate)
        {
            return _choices.GetValueOrDefault(name);
        }
    }

    public void Set(string name, VpnNodeSelection? selection)
    {
        lock (_gate)
        {
            if (selection is null)
            {
                _choices.Remove(name);
            }
            else
            {
                _choices[name] = selection;
            }
        }
    }

    public void Clear(string name) => Set(name, null);

    public void ClearManual(string name, VpnNodeSelection? expected)
    {
        lock (_gate)
        {
            if (expected is not null && _choices.TryGetValue(name, out var current)
                && ReferenceEquals(current, expected))
            {
                _choices.Remove(name);
            }
        }
    }

    public void Rename(string oldName, string newName)
    {
        lock (_gate)
        {
            if (_choices.Remove(oldName, out var choice))
            {
                _choices[newName] = choice;
            }
        }
    }
}
