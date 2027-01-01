using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class ServerOffers
{
    private const string RequiredProfiles = "subscription-required-lists";

    public async Task ApplySubscriptionsAsync(ISubscriptionLibrary library, CancellationToken ct)
    {
        if (_geo is null)
        {
            return;
        }

        try
        {
            var pending = await ReconcileCatalogsAsync(library, _geo, ct).ConfigureAwait(false);
            if (pending.Count > 0)
            {
                if (_take is not null)
                {
                    await _take(pending, ct).ConfigureAwait(false);
                }
                else
                {
                    await ApplyReadOnlyAsync(_geo, pending, ct).ConfigureAwait(false);
                }
            }
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _note?.Invoke("Could not apply the subscription routing catalog.", ex);
        }
    }

    private async Task<IReadOnlyList<long>> ReconcileCatalogsAsync(
        ISubscriptionLibrary library,
        GeoConfigurator geo,
        CancellationToken ct)
    {
        await _listing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            var active = subscriptions.Where(source => source.Personal?.RoutingCatalog is not null
                || source.RoutingCatalogPayload.Length > 0).ToArray();
            var assignments = new List<SubscriptionLists>();
            var sources = new List<OfferedSource>();
            if (active.Length > 0)
            {
                var members = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
                var groups = members.Where(item => item.Present).ToLookup(item => item.Subscription, StringComparer.Ordinal);
                foreach (var source in active)
                {
                    var catalog = SubscriptionRoutingCatalog.Read(source);
                    if (catalog is null)
                    {
                        continue;
                    }

                    var assigned = false;
                    foreach (var member in groups[source.Name])
                    {
                        var text = await library.TextAsync(member.ConfigName, ct).ConfigureAwait(false);
                        if (catalog.For(member, text) is { } lists)
                        {
                            assignments.Add(lists);
                            assigned = true;
                        }
                    }

                    if (assigned)
                    {
                        sources.AddRange(catalog.Sources);
                    }
                }
            }

            var unique = sources.DistinctBy(source => source.Url, StringComparer.OrdinalIgnoreCase).ToArray();
            var taken = await OfferedLists.TakeSourcesAsync(_store, unique, geo, ct).ConfigureAwait(false);
            await AdoptOffersAsync(assignments, ct).ConfigureAwait(false);
            var presets = assignments.SelectMany(row => row.Presets)
                .GroupBy(item => item.Id, StringComparer.Ordinal).Select(SharedVersion).ToArray();
            var result = await OfferedLists.TakePresetsAsync(_store, geo, string.Empty, presets, true, ct).ConfigureAwait(false);
            var origins = await _store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
            var current = presets.Select(item => item.Id).ToHashSet(StringComparer.Ordinal);
            var installed = new Dictionary<string, long>(StringComparer.Ordinal);
            foreach (var origin in origins)
            {
                if (current.Contains(origin.PresetId))
                {
                    installed[origin.PresetId] = origin.ListId;
                }
                else if ((origin.ReadOnly || origin.Pending is not null) && SubscriptionRoutingCatalog.Owns(origin.PresetId))
                {
                    var released = origin with { ReadOnly = false, Pending = null };
                    await _store.SetRoutingListOriginAsync(released, ct).ConfigureAwait(false);
                }
            }

            if (await ApplySelectionsAsync(assignments, installed, ct).ConfigureAwait(false))
            {
                _rerouted?.Invoke();
            }

            if (taken.Any && _fetch is not null)
            {
                try
                {
                    var files = taken.Fetch;
                    _fetch(files);
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    _note?.Invoke("Could not queue subscription geo databases.", ex);
                }
            }

            return result.TakeNow;
        }
        finally
        {
            _listing.Release();
        }
    }

    private async Task AdoptOffersAsync(List<SubscriptionLists> assignments, CancellationToken ct)
    {
        if (assignments.Count == 0)
        {
            return;
        }

        var origins = await _store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
        var known = origins.Select(item => item.PresetId).ToHashSet(StringComparer.Ordinal);
        foreach (var origin in origins)
        {
            var owner = assignments.FirstOrDefault(item => item.Config == origin.Config);
            if (owner is null || !owner.PreviousIds.TryGetValue(origin.PresetId, out var current) || !known.Add(current))
            {
                continue;
            }

            var pending = origin.Pending is null ? null : origin.Pending with { Id = current };
            var updated = origin with { PresetId = current, Pending = pending };
            await _store.SetRoutingListOriginAsync(updated, ct).ConfigureAwait(false);
        }
    }

    private static OfferedPreset SharedVersion(IGrouping<string, OfferedPreset> versions)
    {
        var newest = versions.OrderByDescending(row => row.Updated).ThenBy(row => row.Source, StringComparer.Ordinal).First();
        var locked = versions.Any(row => row.ReadOnly);
        return newest with { ReadOnly = locked };
    }

    private async Task<bool> ApplySelectionsAsync(
        List<SubscriptionLists> assignments,
        Dictionary<string, long> installed,
        CancellationToken ct)
    {
        var raw = await _store.GetSettingAsync(RequiredProfiles, ct).ConfigureAwait(false);
        var prior = string.IsNullOrEmpty(raw) ? [] : JsonSerializer.Deserialize<string[]>(raw) ?? [];
        var required = assignments.Where(row => row.Only).Select(row => row.Config)
            .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
        var changed = false;
        foreach (var name in prior.Except(required, StringComparer.Ordinal))
        {
            changed |= await ProfileRoutingChoice.ApplyAsync(_store, name, false, ct).ConfigureAwait(false);
        }

        foreach (var assignment in assignments)
        {
            var name = assignment.Config;
            var offered = assignment.Presets;
            if (offered.Length == 0)
            {
                continue;
            }

            var selected = await ConfigRouting.SelectedListAsync(_store, name, ct).ConfigureAwait(false);
            var recommendation = offered.FirstOrDefault(row => row.Default);
            if (assignment.Only)
            {
                await ProfileRoutingChoice.ApplyAsync(_store, name, true, ct).ConfigureAwait(false);
                var transport = await _store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
                if (transport is { UseRouting: false })
                {
                    var enabled = transport with { UseRouting = true };
                    await _store.SetConfigTransportAsync(enabled, ct).ConfigureAwait(false);
                    changed = true;
                }

                if (offered.Any(row => installed[row.Id] == selected))
                {
                    continue;
                }

                recommendation ??= offered[0];
            }
            else if (recommendation is null || selected is not null)
            {
                continue;
            }
            else
            {
                var key = ConfigRouting.SelectionKey(name);
                var choice = await _store.GetSettingAsync(key, ct).ConfigureAwait(false);
                if (choice == string.Empty)
                {
                    continue;
                }
            }

            var target = installed[recommendation.Id];
            await ConfigRouting.SelectListAsync(_store, name, target, ct).ConfigureAwait(false);
            changed = true;
        }

        if (!required.SequenceEqual(prior, StringComparer.Ordinal))
        {
            var value = JsonSerializer.Serialize(required);
            await _store.SetSettingAsync(RequiredProfiles, value, ct).ConfigureAwait(false);
        }

        return changed;
    }

    private async Task ApplyReadOnlyAsync(
        GeoConfigurator geo,
        IReadOnlyList<long> pending,
        CancellationToken ct)
    {
        foreach (var id in pending)
        {
            var update = await OfferedLists.WaitingAsync(_store, id, ct).ConfigureAwait(false);
            if (update is null)
            {
                continue;
            }

            await geo.ApplyToRoutingListAsync(id, update.Name, update.Rules, ct).ConfigureAwait(false);
            var mode = update.Full ? "full" : "split";
            var settings = new RoutingSettings(id, update.Exclusions, update.AllUdp, mode, update.Full);
            await _store.SetRoutingSettingsAsync(settings, ct).ConfigureAwait(false);
            await OfferedLists.SettleAsync(_store, id, ct).ConfigureAwait(false);
        }
    }
}
