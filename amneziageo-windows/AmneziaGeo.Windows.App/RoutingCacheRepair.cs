using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Resets persisted name resolutions and learned routes.
/// </summary>
internal static class RoutingCacheRepair
{
    /// <summary>
    /// Schedules a cache reset for the current library.
    /// </summary>
    public static async Task RequestAsync(IStateStore store, CancellationToken ct = default)
    {
        var names = await store.ListConfigNamesAsync(ct).ConfigureAwait(false);
        foreach (var name in names)
        {
            await store.SetSettingAsync(Key(name), "pending", ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Clears the requested session cache.
    /// </summary>
    public static async Task ApplyAsync(IStateStore store, string name, CancellationToken ct = default)
    {
        var key = Key(name);
        if (await store.GetSettingAsync(key, ct).ConfigureAwait(false) != "pending")
        {
            return;
        }

        await store.RemoveDomainResolutionsAsync(name, ct).ConfigureAwait(false);
        await store.RemoveRememberedRoutesAsync(name, ct).ConfigureAwait(false);
        await store.RemoveSettingAsync(key, ct).ConfigureAwait(false);
    }

    private static string Key(string name) => $"routing-cache-repair:{name}";
}
