using System.Collections.Concurrent;
using System.Net;
using System.Runtime.CompilerServices;

namespace AmneziaGeo.Decl;

public static partial class ServerOfferStore
{
    private static readonly ConditionalWeakTable<IStateStore, ConcurrentDictionary<string, CacheState>> Caches = new();

    /// <summary>
    /// The key for the last endpoint address of a configuration.
    /// </summary>
    public static string EndpointKey(string config) => "endpoint-ip:" + config;

    /// <summary>
    /// Identifies the current cache for a request or dial.
    /// </summary>
    public static long CacheGeneration(IStateStore store, string config)
    {
        var cache = Cache(store, config);
        return Volatile.Read(ref cache.Generation);
    }

    /// <summary>
    /// Возвращает версию списка связанных VPN для интерфейса.
    /// </summary>
    public static long VpnCatalogVersion(IStateStore store, string config)
    {
        var cache = Cache(store, config);
        return Volatile.Read(ref cache.VpnCatalogVersion);
    }

    /// <summary>
    /// Отмечает изменение списка связанных VPN.
    /// </summary>
    public static void MarkVpnCatalogChanged(IStateStore store, string config)
    {
        var cache = Cache(store, config);
        Interlocked.Increment(ref cache.VpnCatalogVersion);
    }

    /// <summary>
    /// Holds the cache for a write if its generation is still current.
    /// </summary>
    public static async Task<IDisposable?> EnterCacheWriteAsync(IStateStore store, string config, long generation, CancellationToken ct = default)
    {
        var cache = Cache(store, config);
        await cache.Gate.WaitAsync(ct).ConfigureAwait(false);
        if (Volatile.Read(ref cache.Generation) != generation)
        {
            cache.Gate.Release();
            return null;
        }

        return new CacheWriteLease(cache.Gate);
    }

    /// <summary>
    /// Clears the saved hello and endpoint address for one configuration.
    /// </summary>
    public static Task ResetAsync(IStateStore store, string config, CancellationToken ct = default) =>
        ResetCoreAsync(store, config, null, ct, null);

    /// <summary>
    /// Resets the current cache and keeps any freshly validated reply under the new generation.
    /// </summary>
    public static Task<bool> ResetIfCurrentAsync(IStateStore store, string config, long generation, CancellationToken ct = default,
        Func<CancellationToken, Task>? keepFresh = null) =>
        ResetCoreAsync(store, config, generation, ct, keepFresh);

    private static async Task<bool> ResetCoreAsync(IStateStore store, string config, long? generation, CancellationToken ct,
        Func<CancellationToken, Task>? keepFresh)
    {
        var cache = Cache(store, config);
        await cache.Gate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (generation is { } expected && Volatile.Read(ref cache.Generation) != expected)
            {
                return false;
            }

            await ClearCacheAsync(store, config, cache, ct).ConfigureAwait(false);

            if (keepFresh is not null)
            {
                await keepFresh(ct).ConfigureAwait(false);
            }

            return true;
        }
        finally
        {
            cache.Gate.Release();
        }
    }

    internal static Task InvalidateUnderLeaseAsync(
        IStateStore store,
        string config,
        CancellationToken ct)
    {
        var cache = Cache(store, config);
        return ClearCacheAsync(store, config, cache, ct);
    }

    public static async Task RetainLinksUnderLeaseAsync(IStateStore store, string config, ServerOffer offer, string text)
    {
        await ClearCacheAsync(store, config, Cache(store, config), CancellationToken.None).ConfigureAwait(false);
        var now = DateTimeOffset.UtcNow;
        if (offer.Features.ContainsKey("xrayProfile"))
        {
            var signed = await XrayOrigin.TargetAsync(store, config, text, CancellationToken.None).ConfigureAwait(false);
            if (signed is SignedXrayTarget)
            {
                await WriteAsync(store, config, signed, offer, DateTimeOffset.UnixEpoch, CancellationToken.None).ConfigureAwait(false);
            }

            return;
        }

        if (ConfigServices.Target(text) is { } point && LinkedNodes.Read(offer, now) is { } linked
            && linked.ServerKey == point.ServerKey)
        {
            var retained = offer.Features.Where(pair => pair.Key is LinkedNodes.Feature or LinkedNodes.Access or LinkedNodes.VpnFeature
                or ServerOffer.SubscriptionFeature).ToDictionary(StringComparer.Ordinal);
            await WriteAsync(store, config, point, new ServerOffer(offer.Version, offer.Client, retained),
                DateTimeOffset.UnixEpoch, CancellationToken.None).ConfigureAwait(false);
        }
    }

    private static async Task ClearCacheAsync(IStateStore store, string config, CacheState cache, CancellationToken ct)
    {
        await store.ClearServerCacheAsync(config, ct).ConfigureAwait(false);
        Volatile.Write(ref cache.LastAddress, null);
        Interlocked.Increment(ref cache.Generation);
        Interlocked.Increment(ref cache.VpnCatalogVersion);
    }

    /// <summary>
    /// A working address on a given underlay.
    /// </summary>
    public sealed record AddressHint(string Network, string Host, bool Proxied, IPAddress Address);

    /// <summary>
    /// Reads the remembered address for one configuration.
    /// </summary>
    public static AddressHint? ReadAddressHint(IStateStore store, string config)
    {
        var cache = Cache(store, config);
        return Volatile.Read(ref cache.LastAddress);
    }

    /// <summary>
    /// Remembers the address while the caller holds the cache.
    /// </summary>
    public static void KeepAddressHint(IStateStore store, string config, AddressHint address)
    {
        var cache = Cache(store, config);
        Volatile.Write(ref cache.LastAddress, address);
    }

    private static CacheState Cache(IStateStore store, string config) =>
        Caches.GetValue(store, static _ => new(StringComparer.Ordinal)).GetOrAdd(config, static _ => new());

    private sealed class CacheState
    {
        public readonly SemaphoreSlim Gate = new(1, 1);

        public long Generation;
        public long VpnCatalogVersion;

        public AddressHint? LastAddress;
    }

    private sealed class CacheWriteLease(SemaphoreSlim gate) : IDisposable
    {
        private SemaphoreSlim? _gate = gate;

        public void Dispose() => Interlocked.Exchange(ref _gate, null)?.Release();
    }
}
