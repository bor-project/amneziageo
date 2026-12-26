namespace AmneziaGeo.Decl;

/// <summary>
/// Persistent store for tunnel configs, geo settings, and geo file metadata.
/// </summary>
public interface IStateStore
{
    /// <summary>
    /// Ensures the backing schema exists.
    /// </summary>
    Task InitializeAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns the config's own geo settings, ignoring any live routing projection.
    /// </summary>
    Task<TunnelGeo?> GetTunnelGeoAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the geo set the running tunnel should apply: the live projection if present, else the config's own split.
    /// </summary>
    Task<TunnelGeo?> GetActiveTunnelGeoAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates the config's own geo settings. Leaves any live routing projection untouched.
    /// </summary>
    Task SaveTunnelGeoAsync(TunnelGeo geo, CancellationToken ct = default);

    /// <summary>
    /// Stores a routing projection and marks it live. routingListId is the source list (null for full-tunnel / no-list).
    /// </summary>
    Task SaveTunnelProjectionAsync(string name, bool split, IReadOnlyList<string> routes, IReadOnlyList<GeoDomain> domains, IReadOnlyList<string> apps, IReadOnlyList<string> directRoutes, IReadOnlyList<GeoDomain> directDomains, IReadOnlyList<string> blockRoutes, IReadOnlyList<GeoDomain> blockDomains, long? routingListId, CancellationToken ct = default);

    /// <summary>
    /// Drops the live routing projection, reverting to the config's own split. No-op when no row exists.
    /// </summary>
    Task ClearTunnelProjectionAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the routing list id of the tunnel's live projection, or null when none or full-tunnel.
    /// </summary>
    Task<long?> GetActiveRoutingListIdAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns all tunnel names that have geo settings.
    /// </summary>
    Task<IReadOnlyList<string>> ListTunnelGeoNamesAsync(CancellationToken ct = default);

    /// <summary>
    /// Removes the geo settings for a tunnel.
    /// </summary>
    Task RemoveTunnelGeoAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the config's transport settings, or null when none (plain UDP).
    /// </summary>
    Task<ConfigTransport?> GetConfigTransportAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a config's transport settings.
    /// </summary>
    Task SetConfigTransportAsync(ConfigTransport transport, CancellationToken ct = default);

    /// <summary>
    /// Removes a config's transport settings.
    /// </summary>
    Task RemoveConfigTransportAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the common transport proxy catalog.
    /// </summary>
    Task<TransportProxyState> GetTransportProxyStateAsync(CancellationToken ct = default) =>
        TransportProxyStateFallback.ReadAsync(this, ct);

    /// <summary>
    /// Replaces the catalog at the expected revision.
    /// </summary>
    Task<bool> TrySaveTransportProxyStateAsync(TransportProxyState state, long expectedRevision, CancellationToken ct = default) =>
        TransportProxyStateFallback.SaveAsync(this, state, expectedRevision, ct);

    /// <summary>
    /// Returns the config's preferred DNS, or null when none (auto-detect).
    /// </summary>
    Task<ConfigDns?> GetConfigDnsAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a config's preferred DNS settings.
    /// </summary>
    Task SetConfigDnsAsync(ConfigDns dns, CancellationToken ct = default);

    /// <summary>
    /// Removes a config's preferred DNS settings.
    /// </summary>
    Task RemoveConfigDnsAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the config's bypass exclusions, or null when none (built-in defaults with auto-exclude-LAN).
    /// </summary>
    Task<ConfigExclusions?> GetConfigExclusionsAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a config's bypass exclusions.
    /// </summary>
    Task SetConfigExclusionsAsync(ConfigExclusions exclusions, CancellationToken ct = default);

    /// <summary>
    /// Removes a config's bypass exclusions.
    /// </summary>
    Task RemoveConfigExclusionsAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns whether a stored configuration (wg-quick text) with the given name exists.
    /// </summary>
    Task<bool> ConfigExistsAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the stored wg-quick text of a configuration, or null if absent.
    /// </summary>
    Task<string?> GetConfigTextAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the names of all stored configurations, in the order the user set them, then by name.
    /// </summary>
    Task<IReadOnlyList<string>> ListConfigNamesAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores the order the configurations are listed in. Names left out keep their own place.
    /// </summary>
    Task SetConfigOrderAsync(IReadOnlyList<string> names, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates the wg-quick text of a configuration.
    /// </summary>
    Task SaveConfigAsync(string name, string text, CancellationToken ct = default);

    /// <summary>
    /// Renames a stored configuration's row. The destination name must be free.
    /// </summary>
    Task RenameConfigAsync(string oldName, string newName, CancellationToken ct = default);

    /// <summary>
    /// Removes a stored configuration by name.
    /// </summary>
    Task RemoveConfigAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a geo download source.
    /// </summary>
    Task SaveGeoSourceAsync(GeoSource source, CancellationToken ct = default);

    /// <summary>
    /// Returns all geo download sources ordered by position.
    /// </summary>
    Task<IReadOnlyList<GeoSource>> ListGeoSourcesAsync(CancellationToken ct = default);

    /// <summary>
    /// Removes a geo download source by name.
    /// </summary>
    Task RemoveGeoSourceAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns every subscription, by name.
    /// </summary>
    Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a subscription by its name.
    /// </summary>
    Task SaveSubscriptionAsync(Subscription subscription, CancellationToken ct = default);

    /// <summary>
    /// Drops a subscription together with the membership of its configs. The configs themselves stay.
    /// </summary>
    Task RemoveSubscriptionAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the configs a subscription brought in, or every one of them when no subscription is named.
    /// </summary>
    Task<IReadOnlyList<SubscriptionMember>> ListSubscriptionMembersAsync(string? subscription = null, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates one membership, keyed by the subscription and the node remark.
    /// </summary>
    Task SaveSubscriptionMemberAsync(SubscriptionMember member, CancellationToken ct = default);

    /// <summary>
    /// Drops one membership. The config itself stays.
    /// </summary>
    Task RemoveSubscriptionMemberAsync(string subscription, string remark, CancellationToken ct = default);

    /// <summary>
    /// Follows a config rename in every membership that points at it.
    /// </summary>
    Task RenameSubscriptionMemberAsync(string configName, string newConfigName, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates the resolved IPs for a tunnel's domain, tagged with the routing list it came from
    /// (0 = none/unknown). The list id lets a list's cached resolutions be cleaned when the list is removed.
    /// </summary>
    Task SaveDomainResolutionAsync(string tunnel, DomainResolution resolution, long listId, CancellationToken ct = default);

    /// <summary>
    /// Replaces a domain's stored routes with timestamped addresses.
    /// </summary>
    Task SaveRoutingAnswersAsync(
        string tunnel,
        string domain,
        IReadOnlyList<(string Ip, DateTimeOffset ResolvedAt)> addresses,
        long listId,
        CancellationToken ct = default);

    /// <summary>
    /// Returns all saved domain resolutions for a tunnel.
    /// </summary>
    Task<IReadOnlyList<DomainResolution>> ListDomainResolutionsAsync(string tunnel, CancellationToken ct = default);

    /// <summary>
    /// Returns answers grouped by domain, address family and resolution time for one routing list.
    /// </summary>
    Task<IReadOnlyList<DomainResolution>> ListRoutingAnswersAsync(
        string tunnel,
        long listId,
        CancellationToken ct = default);

    /// <summary>
    /// Removes all saved domain resolutions for a tunnel.
    /// </summary>
    Task RemoveDomainResolutionsAsync(string tunnel, CancellationToken ct = default);

    /// <summary>
    /// Removes a single domain's cached resolution for a tunnel (domain left the routing lists).
    /// </summary>
    Task DeleteDomainResolutionAsync(string tunnel, string domain, CancellationToken ct = default);

    /// <summary>
    /// Returns a single tunnel/domain's cached resolution, or null when none is stored. Backs the on-demand
    /// cache hydrate: a queried domain's last-good IPs are restored without a re-resolve. The lookup is served
    /// by the (tunnel, domain) prefix of the UNIQUE(tunnel, domain, ip) index, so it stays a point read.
    /// </summary>
    Task<DomainResolution?> GetDomainResolutionAsync(string tunnel, string domain, CancellationToken ct = default);

    /// <summary>
    /// Replaces the destinations remembered for a tunnel with these ones. They are what the routing cache used
    /// most recently, so the next session starts from them instead of an empty table.
    /// </summary>
    Task SaveRememberedRoutesAsync(string tunnel, IReadOnlyList<RememberedRoute> routes, CancellationToken ct = default);

    /// <summary>
    /// Returns the destinations remembered for a tunnel, freshest first.
    /// </summary>
    Task<IReadOnlyList<RememberedRoute>> ListRememberedRoutesAsync(string tunnel, CancellationToken ct = default);

    /// <summary>
    /// Removes everything remembered for a tunnel.
    /// </summary>
    Task RemoveRememberedRoutesAsync(string tunnel, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a routing list. Returns the row id.
    /// </summary>
    Task<long> SaveRoutingListAsync(RoutingList list, CancellationToken ct = default);

    /// <summary>
    /// Updates the materialized buckets if the persisted list still matches the input rules.
    /// </summary>
    Task<bool> TryUpdateRoutingBucketsAsync(
        RoutingListStamp expected,
        RoutingList materialized,
        CancellationToken ct = default);

    /// <summary>
    /// Returns the routing list by id, or null if absent.
    /// </summary>
    Task<RoutingList?> GetRoutingListAsync(long id, CancellationToken ct = default);

    /// <summary>
    /// Returns a routing list's generation and rules without deserializing its materialized buckets, so a
    /// caller that only has to tell the list apart from its previous state skips the large read. Null if absent.
    /// </summary>
    Task<RoutingListStamp?> GetRoutingListStampAsync(long id, CancellationToken ct = default);

    /// <summary>
    /// Returns the first routing list by name in the order of the catalogue, or null if absent.
    /// </summary>
    Task<RoutingList?> GetRoutingListByNameAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the routing list by its lasting id, or null if absent.
    /// </summary>
    Task<RoutingList?> GetRoutingListByUidAsync(string uid, CancellationToken ct = default);

    /// <summary>
    /// Returns all stored routing lists, in the order the user set them, then by name.
    /// </summary>
    Task<IReadOnlyList<RoutingList>> ListRoutingListsAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns the catalogue line of every routing list - counts and policy flags - without deserializing the
    /// rule rows or the materialized JSON. Backs the status snapshot, which needs only the summary.
    /// </summary>
    Task<IReadOnlyList<RoutingListSummary>> ListRoutingListSummariesAsync(CancellationToken ct = default);

    /// <summary>
    /// Stores the order the routing lists are listed in. Lists left out keep their own place.
    /// </summary>
    Task SetRoutingListOrderAsync(IReadOnlyList<long> ids, CancellationToken ct = default);

    /// <summary>
    /// Removes a routing list by id. The global selection is cleared when it named this list.
    /// </summary>
    Task RemoveRoutingListAsync(long id, CancellationToken ct = default);

    /// <summary>
    /// Returns where the routing lists taken from servers came from.
    /// </summary>
    Task<IReadOnlyList<RoutingListOrigin>> ListRoutingListOriginsAsync(CancellationToken ct = default);

    /// <summary>
    /// Returns where a routing list came from, or null for a list made on the device.
    /// </summary>
    Task<RoutingListOrigin?> GetRoutingListOriginAsync(long listId, CancellationToken ct = default);

    /// <summary>
    /// Stores where a routing list came from.
    /// </summary>
    Task SetRoutingListOriginAsync(RoutingListOrigin origin, CancellationToken ct = default);

    /// <summary>
    /// Returns the current materialized set and generation of the routing list projected onto a tunnel, or null when none.
    /// </summary>
    Task<ActiveRoutingListMaterialization?> GetActiveRoutingListMaterializationAsync(string tunnel, CancellationToken ct = default);

    /// <summary>
    /// Returns just the generation of the routing list projected onto a tunnel (no route/domain deserialization),
    /// so the change poll can skip the full materialization read when nothing changed. Null when none is projected.
    /// </summary>
    Task<long?> GetActiveRoutingListGenerationAsync(string tunnel, CancellationToken ct = default);

    /// <summary>
    /// Returns a routing list's traffic settings, or null when none (defaults: split mode, no all-UDP).
    /// </summary>
    Task<RoutingSettings?> GetRoutingSettingsAsync(long routingListId, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates a routing list's traffic settings.
    /// </summary>
    Task SetRoutingSettingsAsync(RoutingSettings settings, CancellationToken ct = default);

    /// <summary>
    /// Removes a routing list's traffic settings.
    /// </summary>
    Task RemoveRoutingSettingsAsync(long routingListId, CancellationToken ct = default);

    /// <summary>
    /// Returns the globally selected routing list id, or null when routing is off.
    /// </summary>
    Task<long?> GetSelectedRoutingListAsync(CancellationToken ct = default);

    /// <summary>
    /// Sets the globally selected routing list id, or null to turn routing off.
    /// </summary>
    Task SetSelectedRoutingListAsync(long? routingListId, CancellationToken ct = default);

    /// <summary>
    /// Returns metadata for a geo file, or null if absent.
    /// </summary>
    Task<GeoFileMetadata?> GetGeoFileAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates geo file metadata.
    /// </summary>
    Task SaveGeoFileAsync(GeoFileMetadata metadata, CancellationToken ct = default);

    /// <summary>
    /// Returns metadata for all stored geo files.
    /// </summary>
    Task<IReadOnlyList<GeoFileMetadata>> ListGeoFilesAsync(CancellationToken ct = default);

    /// <summary>
    /// Records what the last update check found for a geo file. Does nothing for a file never downloaded.
    /// </summary>
    Task SetGeoUpdateAvailableAsync(string name, bool available, CancellationToken ct = default);

    /// <summary>
    /// Returns a stored application setting value, or null if absent.
    /// </summary>
    Task<string?> GetSettingAsync(string key, CancellationToken ct = default);

    /// <summary>
    /// Returns all application settings as a key/value map, so a caller reading several settings does one query.
    /// </summary>
    Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(CancellationToken ct = default);

    /// <summary>
    /// Inserts or updates an application setting value.
    /// </summary>
    Task SetSettingAsync(string key, string value, CancellationToken ct = default);

    /// <summary>
    /// Removes an application setting.
    /// </summary>
    Task RemoveSettingAsync(string key, CancellationToken ct = default) => SetSettingAsync(key, string.Empty, ct);

    /// <summary>
    /// Removes the saved hello and endpoint address for one configuration.
    /// </summary>
    async Task ClearServerCacheAsync(string name, CancellationToken ct = default)
    {
        await RemoveSettingAsync(ServerOfferStore.Key(name), ct).ConfigureAwait(false);
        await RemoveSettingAsync(ServerOfferStore.EndpointKey(name), ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Inserts or updates the live runtime state for a config.
    /// </summary>
    Task SaveTunnelStateAsync(TunnelState state, CancellationToken ct = default);

    /// <summary>
    /// Returns the live runtime state for a config, or null if absent.
    /// </summary>
    Task<TunnelState?> GetTunnelStateAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Returns the live runtime state for every config.
    /// </summary>
    Task<IReadOnlyList<TunnelState>> ListTunnelStatesAsync(CancellationToken ct = default);

    /// <summary>
    /// Removes the live runtime state for a config. No-op when no row exists.
    /// </summary>
    Task RemoveTunnelStateAsync(string name, CancellationToken ct = default);

    /// <summary>
    /// Writes a consistent snapshot of the database to the given destination path.
    /// </summary>
    Task BackupToAsync(string destinationPath, CancellationToken ct = default);

    /// <summary>
    /// Holds new database work off, waits for the work in flight and releases the pooled connections until
    /// the returned handle is disposed.
    /// </summary>
    Task<IAsyncDisposable> SuspendAsync(CancellationToken ct = default);
}
