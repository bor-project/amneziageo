using System.Text.Json;

namespace AmneziaGeo.Decl;

/// <summary>
/// Сохраняет локальный выбор на время обязательной маршрутизации.
/// </summary>
public static class ProfileRoutingChoice
{
    private sealed record Choice(bool Enabled, long? List);

    private static string Key(string config) => "profile-routing-choice:" + config;

    public static async Task<bool> ApplyAsync(
        IStateStore store,
        string config,
        bool required,
        CancellationToken ct)
    {
        var key = Key(config);
        var raw = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        if (!required && string.IsNullOrEmpty(raw))
        {
            return false;
        }

        var transport = await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
        var selected = await ConfigRouting.SelectedListAsync(store, config, ct).ConfigureAwait(false);
        if (required)
        {
            if (string.IsNullOrEmpty(raw))
            {
                var snapshot = new Choice(transport?.UseRouting ?? true, selected);
                var value = JsonSerializer.Serialize(snapshot);
                await store.SetSettingAsync(key, value, ct).ConfigureAwait(false);
            }

            return false;
        }

        var saved = JsonSerializer.Deserialize<Choice>(raw!);
        if (saved is null)
        {
            return false;
        }

        var changed = false;
        if (transport is not null && saved.Enabled != transport.UseRouting)
        {
            var restored = transport with { UseRouting = saved.Enabled };
            await store.SetConfigTransportAsync(restored, ct).ConfigureAwait(false);
            changed = true;
        }

        if (saved.List != selected && (saved.List is not { } id
            || await store.GetRoutingListStampAsync(id, ct).ConfigureAwait(false) is not null))
        {
            await ConfigRouting.SelectListAsync(store, config, saved.List, ct).ConfigureAwait(false);
            changed = true;
        }

        await store.RemoveSettingAsync(key, ct).ConfigureAwait(false);
        return changed;
    }

    internal static async Task MoveAsync(
        IStateStore store,
        string config,
        string? destination,
        CancellationToken ct)
    {
        var key = Key(config);
        var value = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
        if (value is null)
        {
            return;
        }

        if (destination is not null)
        {
            var next = Key(destination);
            await store.SetSettingAsync(next, value, ct).ConfigureAwait(false);
        }

        await store.RemoveSettingAsync(key, ct).ConfigureAwait(false);
    }
}
