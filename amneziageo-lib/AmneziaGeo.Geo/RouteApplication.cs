using System.Runtime.CompilerServices;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

internal sealed class RouteApplication : IDisposable
{
    private static readonly ConditionalWeakTable<IStateStore, Dictionary<string, Task>> Operations = new();
    private readonly Dictionary<string, Task> _operations;
    private readonly string _name;
    private readonly TaskCompletionSource _completed = new(TaskCreationOptions.RunContinuationsAsynchronously);

    /// <summary>
    /// ctor
    /// </summary>
    internal RouteApplication(IStateStore store, string name)
    {
        _operations = Operations.GetOrCreateValue(store);
        _name = name;
        lock (_operations)
        {
            _operations.Add(name, _completed.Task);
        }
    }

    internal static Task? Current(IStateStore store, string name)
    {
        if (!Operations.TryGetValue(store, out var operations))
        {
            return null;
        }

        lock (operations)
        {
            return operations.GetValueOrDefault(name);
        }
    }

    internal static async Task<bool> AffectsTunnelAsync(IStateStore store, string name, CancellationToken ct)
    {
        var settings = await ClientProfileSettings.TransportAsync(store, name, ct).ConfigureAwait(false);
        return !ConfigRouting.Allowed(settings) || settings?.XrayTun?.FakeDns == XrayFakeDnsMode.Server;
    }

    public void Dispose()
    {
        lock (_operations)
        {
            _operations.Remove(_name);
            _completed.TrySetResult();
        }
    }
}
