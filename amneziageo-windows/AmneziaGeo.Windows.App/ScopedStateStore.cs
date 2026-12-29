using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Composite state store: routes shared geo assets and machine settings to the machine store, and the user
/// library (configs, routing, projections, resolutions, per-user settings) to a per-user store.
/// </summary>
internal sealed class ScopedStateStore(IStateStore machine, IStateStore user) : IStateStore, ISubscriptionBatchStore, IPersonalProfileStore, IPersonalAdoptionStore, IPersonalRouteSource
{
    // Settings keys owned by the machine store: the tunable app settings plus the internal geo counters.
    private static readonly HashSet<string> MachineSettingKeys = BuildMachineSettingKeys();

    internal event Action? SubscriptionSourcesChanged;

    private static HashSet<string> BuildMachineSettingKeys()
    {
        var keys = new HashSet<string>(SettingsStore.Keys(), StringComparer.Ordinal)
        {
            XrayOrigin.InstallationKey,
            PersonalSubscriptionState.InstallationKey,
            GatewayDiagnostics.IncidentKey,
            "geo-last-refresh",
            "geo-resolve-epoch",
            StateKeys.OfferedSourceAddresses,
            StateKeys.ProjectGeoCatalog,
            "last-owner-root",
            "last-owner-target",
        };
        keys.UnionWith(SettingsStore.OriginKeys);
        return keys;
    }

    /// <summary>
    /// Returns whether a settings key belongs to the machine store.
    /// </summary>
    public static bool IsMachineSettingKey(string key)
    {
        return MachineSettingKeys.Contains(key);
    }

    /// <summary>
    /// The settings keys owned by the machine store.
    /// </summary>
    public static IReadOnlyCollection<string> MachineKeys => MachineSettingKeys;

    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await machine.InitializeAsync(ct);
        await user.InitializeAsync(ct);
    }

    // Machine store: shared geo download sources and downloaded file metadata.
    /// <inheritdoc/>
    public Task SaveGeoSourceAsync(GeoSource source, CancellationToken ct = default) => machine.SaveGeoSourceAsync(source, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<GeoSource>> ListGeoSourcesAsync(CancellationToken ct = default) => machine.ListGeoSourcesAsync(ct);

    /// <inheritdoc/>
    public Task RemoveGeoSourceAsync(string name, CancellationToken ct = default) => machine.RemoveGeoSourceAsync(name, ct);

    // Пользовательская библиотека: подписки идут за конфигурациями.
    /// <inheritdoc/>
    public Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(CancellationToken ct = default) => user.ListSubscriptionsAsync(ct);

    /// <inheritdoc/>
    public async Task<bool> AdoptAsync(
        Subscription destination,
        IReadOnlyList<PersonalAdoption> adoptions,
        CancellationToken ct)
    {
        if (user is not IPersonalAdoptionStore profiles)
        {
            return false;
        }

        var result = await profiles.AdoptAsync(destination, adoptions, ct).ConfigureAwait(false);
        if (result)
        {
            SubscriptionSourcesChanged?.Invoke();
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task<bool> ReplaceSubscriptionAsync(
        Subscription? expected,
        Subscription? next,
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after,
        CancellationToken ct)
    {
        if (user is not ISubscriptionBatchStore batch)
        {
            throw new InvalidOperationException("Subscription transaction unavailable");
        }

        var result = await batch.ReplaceSubscriptionAsync(expected, next, before, after, ct).ConfigureAwait(false);
        if (result)
        {
            SubscriptionSourcesChanged?.Invoke();
        }

        return result;
    }

    /// <inheritdoc/>
    public Task SaveSubscriptionAsync(Subscription subscription, CancellationToken ct = default)
    {
        var write = user.SaveSubscriptionAsync(subscription, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task RemoveSubscriptionAsync(string name, CancellationToken ct = default)
    {
        var write = user.RemoveSubscriptionAsync(name, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task<SubscriptionMember?> RouteMemberAsync(string config, CancellationToken ct) =>
        PersonalRouteSource.FindAsync(user, config, ct);

    public Task<IReadOnlyList<SubscriptionMember>> ListSubscriptionMembersAsync(string? subscription = null, CancellationToken ct = default) => user.ListSubscriptionMembersAsync(subscription, ct);

    /// <inheritdoc/>
    public Task SaveSubscriptionMemberAsync(SubscriptionMember member, CancellationToken ct = default)
    {
        var write = user.SaveSubscriptionMemberAsync(member, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task RemoveSubscriptionMemberAsync(string subscription, string remark, CancellationToken ct = default)
    {
        var write = user.RemoveSubscriptionMemberAsync(subscription, remark, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task RenameSubscriptionMemberAsync(string configName, string newConfigName, CancellationToken ct = default)
    {
        var write = user.RenameSubscriptionMemberAsync(configName, newConfigName, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task<GeoFileMetadata?> GetGeoFileAsync(string name, CancellationToken ct = default) => machine.GetGeoFileAsync(name, ct);

    /// <inheritdoc/>
    public Task SaveGeoFileAsync(GeoFileMetadata metadata, CancellationToken ct = default) => machine.SaveGeoFileAsync(metadata, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<GeoFileMetadata>> ListGeoFilesAsync(CancellationToken ct = default) => machine.ListGeoFilesAsync(ct);

    /// <inheritdoc/>
    public Task SetGeoUpdateAvailableAsync(string name, bool available, CancellationToken ct = default) => machine.SetGeoUpdateAvailableAsync(name, available, ct);

    // Settings: routed per key between the machine and user stores.
    /// <inheritdoc/>
    public Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        return MachineSettingKeys.Contains(key) ? machine.GetSettingAsync(key, ct) : user.GetSettingAsync(key, ct);
    }

    /// <inheritdoc/>
    public Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        var target = MachineSettingKeys.Contains(key) ? machine : user;
        var write = target.SetSettingAsync(key, value, ct);
        return key is AmneziaGeo.Ipc.SettingKeys.SubscriptionAutoRefresh or AmneziaGeo.Ipc.SettingKeys.SubscriptionRefreshInterval
            || key.StartsWith(ServerOfferStore.Prefix, StringComparison.Ordinal)
            ? SignalAfterWriteAsync(write)
            : write;
    }

    private async Task SignalAfterWriteAsync(Task write)
    {
        await write.ConfigureAwait(false);
        SubscriptionSourcesChanged?.Invoke();
    }

    /// <inheritdoc/>
    public Task ClearServerCacheAsync(string name, CancellationToken ct = default)
    {
        var write = user.ClearServerCacheAsync(name, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(CancellationToken ct = default)
    {
        var userSettings = await user.GetSettingsAsync(ct);
        var machineSettings = await machine.GetSettingsAsync(ct);
        var merged = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var pair in userSettings)
        {
            if (!MachineSettingKeys.Contains(pair.Key))
            {
                merged[pair.Key] = pair.Value;
            }
        }

        foreach (var pair in machineSettings)
        {
            if (MachineSettingKeys.Contains(pair.Key))
            {
                merged[pair.Key] = pair.Value;
            }
        }

        return merged;
    }

    // User store: the per-user library and its runtime state.
    /// <inheritdoc/>
    public Task<TunnelGeo?> GetTunnelGeoAsync(string name, CancellationToken ct = default) => user.GetTunnelGeoAsync(name, ct);

    /// <inheritdoc/>
    public Task<TunnelGeo?> GetActiveTunnelGeoAsync(string name, CancellationToken ct = default) => user.GetActiveTunnelGeoAsync(name, ct);

    /// <inheritdoc/>
    public Task SaveTunnelGeoAsync(TunnelGeo geo, CancellationToken ct = default) => user.SaveTunnelGeoAsync(geo, ct);

    /// <inheritdoc/>
    public Task SaveTunnelProjectionAsync(string name, bool split, IReadOnlyList<string> routes, IReadOnlyList<GeoDomain> domains, IReadOnlyList<string> apps, IReadOnlyList<string> directRoutes, IReadOnlyList<GeoDomain> directDomains, IReadOnlyList<string> blockRoutes, IReadOnlyList<GeoDomain> blockDomains, long? routingListId, CancellationToken ct = default)
        => user.SaveTunnelProjectionAsync(name, split, routes, domains, apps, directRoutes, directDomains, blockRoutes, blockDomains, routingListId, ct);

    /// <inheritdoc/>
    public Task ClearTunnelProjectionAsync(string name, CancellationToken ct = default) => user.ClearTunnelProjectionAsync(name, ct);

    /// <inheritdoc/>
    public Task<long?> GetActiveRoutingListIdAsync(string name, CancellationToken ct = default) => user.GetActiveRoutingListIdAsync(name, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> ListTunnelGeoNamesAsync(CancellationToken ct = default) => user.ListTunnelGeoNamesAsync(ct);

    /// <inheritdoc/>
    public Task RemoveTunnelGeoAsync(string name, CancellationToken ct = default) => user.RemoveTunnelGeoAsync(name, ct);

    /// <inheritdoc/>
    public Task<ConfigTransport?> GetConfigTransportAsync(string name, CancellationToken ct = default) => user.GetConfigTransportAsync(name, ct);

    /// <inheritdoc/>
    public Task SetConfigTransportAsync(ConfigTransport transport, CancellationToken ct = default) => user.SetConfigTransportAsync(transport, ct);

    /// <inheritdoc/>
    public Task RemoveConfigTransportAsync(string name, CancellationToken ct = default) => user.RemoveConfigTransportAsync(name, ct);

    /// <inheritdoc/>
    public Task<TransportProxyState> GetTransportProxyStateAsync(CancellationToken ct = default) => user.GetTransportProxyStateAsync(ct);

    /// <inheritdoc/>
    public Task<bool> TrySaveTransportProxyStateAsync(TransportProxyState state, long expectedRevision, CancellationToken ct = default)
        => user.TrySaveTransportProxyStateAsync(state, expectedRevision, ct);

    /// <inheritdoc/>
    public Task<ConfigDns?> GetConfigDnsAsync(string name, CancellationToken ct = default) => user.GetConfigDnsAsync(name, ct);

    /// <inheritdoc/>
    public Task SetConfigDnsAsync(ConfigDns dns, CancellationToken ct = default) => user.SetConfigDnsAsync(dns, ct);

    /// <inheritdoc/>
    public Task RemoveConfigDnsAsync(string name, CancellationToken ct = default) => user.RemoveConfigDnsAsync(name, ct);

    /// <inheritdoc/>
    public Task<ConfigExclusions?> GetConfigExclusionsAsync(string name, CancellationToken ct = default) => user.GetConfigExclusionsAsync(name, ct);

    /// <inheritdoc/>
    public Task SetConfigExclusionsAsync(ConfigExclusions exclusions, CancellationToken ct = default) => user.SetConfigExclusionsAsync(exclusions, ct);

    /// <inheritdoc/>
    public Task RemoveConfigExclusionsAsync(string name, CancellationToken ct = default) => user.RemoveConfigExclusionsAsync(name, ct);

    /// <inheritdoc/>
    public Task<bool> ConfigExistsAsync(string name, CancellationToken ct = default) => user.ConfigExistsAsync(name, ct);

    /// <inheritdoc/>
    public Task<string?> GetConfigTextAsync(string name, CancellationToken ct = default) => user.GetConfigTextAsync(name, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<string>> ListConfigNamesAsync(CancellationToken ct = default) => user.ListConfigNamesAsync(ct);

    /// <inheritdoc/>
    public Task SetConfigOrderAsync(IReadOnlyList<string> names, CancellationToken ct = default) => user.SetConfigOrderAsync(names, ct);

    /// <inheritdoc/>
    public Task SaveConfigAsync(string name, string text, CancellationToken ct = default)
    {
        var write = user.SaveConfigAsync(name, text, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task RenameConfigAsync(string oldName, string newName, CancellationToken ct = default)
    {
        var write = user.RenameConfigAsync(oldName, newName, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task WithdrawConfigAsync(string name, CancellationToken ct)
    {
        if (user is not IPersonalProfileStore profiles)
        {
            throw new InvalidOperationException("Personal profile storage unavailable");
        }

        var write = profiles.WithdrawConfigAsync(name, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task RemoveConfigAsync(string name, CancellationToken ct = default)
    {
        var write = user.RemoveConfigAsync(name, ct);
        return SignalAfterWriteAsync(write);
    }

    /// <inheritdoc/>
    public Task SaveDomainResolutionAsync(string tunnel, DomainResolution resolution, long listId, CancellationToken ct = default)
        => user.SaveDomainResolutionAsync(tunnel, resolution, listId, ct);

    /// <inheritdoc />
    public Task SaveRoutingAnswersAsync(
        string tunnel,
        string domain,
        IReadOnlyList<(string Ip, DateTimeOffset ResolvedAt)> addresses,
        long listId,
        CancellationToken ct = default) => user.SaveRoutingAnswersAsync(tunnel, domain, addresses, listId, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<DomainResolution>> ListDomainResolutionsAsync(string tunnel, CancellationToken ct = default) => user.ListDomainResolutionsAsync(tunnel, ct);

    /// <inheritdoc />
    public Task<IReadOnlyList<DomainResolution>> ListRoutingAnswersAsync(
        string tunnel,
        long listId,
        CancellationToken ct = default) => user.ListRoutingAnswersAsync(tunnel, listId, ct);

    /// <inheritdoc/>
    public Task RemoveDomainResolutionsAsync(string tunnel, CancellationToken ct = default) => user.RemoveDomainResolutionsAsync(tunnel, ct);

    /// <inheritdoc/>
    public Task DeleteDomainResolutionAsync(string tunnel, string domain, CancellationToken ct = default) => user.DeleteDomainResolutionAsync(tunnel, domain, ct);

    /// <inheritdoc/>
    public Task<DomainResolution?> GetDomainResolutionAsync(string tunnel, string domain, CancellationToken ct = default) => user.GetDomainResolutionAsync(tunnel, domain, ct);

    /// <inheritdoc/>
    public Task SaveRememberedRoutesAsync(string tunnel, IReadOnlyList<RememberedRoute> routes, CancellationToken ct = default)
        => user.SaveRememberedRoutesAsync(tunnel, routes, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RememberedRoute>> ListRememberedRoutesAsync(string tunnel, CancellationToken ct = default) => user.ListRememberedRoutesAsync(tunnel, ct);

    /// <inheritdoc/>
    public Task RemoveRememberedRoutesAsync(string tunnel, CancellationToken ct = default) => user.RemoveRememberedRoutesAsync(tunnel, ct);

    /// <inheritdoc/>
    public Task<long> SaveRoutingListAsync(RoutingList list, CancellationToken ct = default) => user.SaveRoutingListAsync(list, ct);

    /// <inheritdoc/>
    public Task<bool> TryUpdateRoutingBucketsAsync(
        RoutingListStamp expected,
        RoutingList materialized,
        CancellationToken ct = default)
    {
        return user.TryUpdateRoutingBucketsAsync(expected, materialized, ct);
    }

    /// <inheritdoc/>
    public Task<RoutingList?> GetRoutingListAsync(long id, CancellationToken ct = default) => user.GetRoutingListAsync(id, ct);

    /// <inheritdoc/>
    public Task<RoutingList?> GetRoutingListByNameAsync(string name, CancellationToken ct = default) => user.GetRoutingListByNameAsync(name, ct);

    /// <inheritdoc/>
    public Task<RoutingList?> GetRoutingListByUidAsync(string uid, CancellationToken ct = default) => user.GetRoutingListByUidAsync(uid, ct);

    /// <inheritdoc/>
    public Task<RoutingListStamp?> GetRoutingListStampAsync(long id, CancellationToken ct = default) => user.GetRoutingListStampAsync(id, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RoutingList>> ListRoutingListsAsync(CancellationToken ct = default) => user.ListRoutingListsAsync(ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RoutingListSummary>> ListRoutingListSummariesAsync(CancellationToken ct = default)
        => user.ListRoutingListSummariesAsync(ct);

    /// <inheritdoc/>
    public Task SetRoutingListOrderAsync(IReadOnlyList<long> ids, CancellationToken ct = default) => user.SetRoutingListOrderAsync(ids, ct);

    /// <inheritdoc/>
    public Task RemoveRoutingListAsync(long id, CancellationToken ct = default) => user.RemoveRoutingListAsync(id, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<RoutingListOrigin>> ListRoutingListOriginsAsync(CancellationToken ct = default) => user.ListRoutingListOriginsAsync(ct);

    /// <inheritdoc/>
    public Task<RoutingListOrigin?> GetRoutingListOriginAsync(long listId, CancellationToken ct = default) => user.GetRoutingListOriginAsync(listId, ct);

    /// <inheritdoc/>
    public Task SetRoutingListOriginAsync(RoutingListOrigin origin, CancellationToken ct = default) => user.SetRoutingListOriginAsync(origin, ct);

    /// <inheritdoc/>
    public Task<ActiveRoutingListMaterialization?> GetActiveRoutingListMaterializationAsync(string tunnel, CancellationToken ct = default)
        => user.GetActiveRoutingListMaterializationAsync(tunnel, ct);

    /// <inheritdoc/>
    public Task<long?> GetActiveRoutingListGenerationAsync(string tunnel, CancellationToken ct = default) => user.GetActiveRoutingListGenerationAsync(tunnel, ct);

    /// <inheritdoc/>
    public Task<RoutingSettings?> GetRoutingSettingsAsync(long routingListId, CancellationToken ct = default) => user.GetRoutingSettingsAsync(routingListId, ct);

    /// <inheritdoc/>
    public Task SetRoutingSettingsAsync(RoutingSettings settings, CancellationToken ct = default) => user.SetRoutingSettingsAsync(settings, ct);

    /// <inheritdoc/>
    public Task RemoveRoutingSettingsAsync(long routingListId, CancellationToken ct = default) => user.RemoveRoutingSettingsAsync(routingListId, ct);

    /// <inheritdoc/>
    public Task<long?> GetSelectedRoutingListAsync(CancellationToken ct = default) => user.GetSelectedRoutingListAsync(ct);

    /// <inheritdoc/>
    public Task SetSelectedRoutingListAsync(long? routingListId, CancellationToken ct = default) => user.SetSelectedRoutingListAsync(routingListId, ct);

    /// <inheritdoc/>
    public Task SaveTunnelStateAsync(TunnelState state, CancellationToken ct = default) => user.SaveTunnelStateAsync(state, ct);

    /// <inheritdoc/>
    public Task<TunnelState?> GetTunnelStateAsync(string name, CancellationToken ct = default) => user.GetTunnelStateAsync(name, ct);

    /// <inheritdoc/>
    public Task<IReadOnlyList<TunnelState>> ListTunnelStatesAsync(CancellationToken ct = default) => user.ListTunnelStatesAsync(ct);

    /// <inheritdoc/>
    public Task RemoveTunnelStateAsync(string name, CancellationToken ct = default) => user.RemoveTunnelStateAsync(name, ct);

    /// <inheritdoc/>
    public Task BackupToAsync(string destinationPath, CancellationToken ct = default) => user.BackupToAsync(destinationPath, ct);

    /// <inheritdoc/>
    public Task<IAsyncDisposable> SuspendAsync(CancellationToken ct = default) => user.SuspendAsync(ct);
}
