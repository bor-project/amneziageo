using System.Collections.Concurrent;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Builds composite stores that pair the shared machine store with a per-user store.
/// </summary>
internal sealed class ScopedStoreFactory
{
    private readonly IStateStore _machine;
    private readonly UserStoreRegistry _registry;
    private readonly Action? _relaySubscriptionChange;
    private readonly AsyncLocal<bool> _watchingSubscriptions = new();
    private readonly ConcurrentDictionary<string, ScopedStateStore> _scopes = new(StringComparer.OrdinalIgnoreCase);

    /// <summary>
    /// ctor
    /// </summary>
    public ScopedStoreFactory(IStateStore machine, UserStoreRegistry registry, Action? relaySubscriptionChange = null)
    {
        _machine = machine;
        _registry = registry;
        _relaySubscriptionChange = relaySubscriptionChange;
    }

    internal event Action? SubscriptionSourcesChanged;

    /// <summary>
    /// The shared machine store.
    /// </summary>
    public IStateStore Machine => _machine;

    /// <summary>
    /// Returns the composite store for a user data root.
    /// </summary>
    public IStateStore For(string userRoot)
    {
        var key = Normalize(userRoot);
        return _scopes.GetOrAdd(key, OpenScope);
    }

    internal async Task<DateTimeOffset?> WatchSubscriptionRoundAsync(Func<Task<DateTimeOffset?>> round)
    {
        var previous = _watchingSubscriptions.Value;
        _watchingSubscriptions.Value = true;
        try
        {
            return await round().ConfigureAwait(false);
        }
        finally
        {
            _watchingSubscriptions.Value = previous;
        }
    }

    private ScopedStateStore OpenScope(string root)
    {
        var user = _registry.GetOrOpen(root);
        var scope = new ScopedStateStore(_machine, user);
        scope.SubscriptionSourcesChanged += SignalSubscriptionSources;
        if (!_watchingSubscriptions.Value)
        {
            SubscriptionSourcesChanged?.Invoke();
        }
        return scope;
    }

    private void SignalSubscriptionSources()
    {
        if (!_watchingSubscriptions.Value)
        {
            SubscriptionSourcesChanged?.Invoke();
            _relaySubscriptionChange?.Invoke();
        }
    }

    private static string Normalize(string root)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(root));
    }
}
