using System.Net;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Память кэша возвращает решение приложения и имени только при тех же правилах.
/// </summary>
public sealed class StoredRouteMemoryTests : IAsyncLifetime
{
    private const string Tunnel = "home";
    private const string TelegramAddress = "149.154.167.50";
    private const string TelegramName = "149.154.167.99";
    private const string TelegramApp = "dir=%APPDATA%\\Telegram Desktop";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ageo-memory-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;

    // Считает, что кэш уводит в туннель.
    private sealed class TunnelApplier : IRouteApplier
    {
        public List<string> Tunneled { get; } = [];

        public int Generation => 0;

        public bool TryPermit(uint address, out ulong outId, out ulong inId, out int generation)
        {
            outId = 0;
            inId = 0;
            generation = 0;
            return true;
        }

        public bool TryDrop(uint address, out ulong outId, out ulong inId, out int generation)
        {
            outId = 0;
            inId = 0;
            generation = 0;
            return true;
        }

        public bool TryAddRoute(IPAddress address, out uint interfaceIndex)
        {
            interfaceIndex = 7;
            return true;
        }

        public void RemoveRoute(IPAddress address, uint interfaceIndex)
        {
        }

        public bool TryTunnel(IPAddress address)
        {
            Tunneled.Add(address.ToString());
            return true;
        }

        public IReadOnlyList<IPAddress> AddTunnel(IReadOnlyList<IPAddress> addresses)
        {
            Tunneled.AddRange(addresses.Select(address => address.ToString()));
            return addresses;
        }

        public void RemoveTunnel(IReadOnlyCollection<IPAddress> addresses)
        {
        }

        public void DeleteFilters(IReadOnlyList<(ulong Out, ulong In)> filters, int generation)
        {
        }
    }

    // Живых соединений нет.
    private sealed class IdleLive : ILiveDestinations
    {
        public LiveDestinations Snapshot() => new([], []);
    }

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        TryDelete(_dbPath);
        TryDelete(_dbPath + "-wal");
        TryDelete(_dbPath + "-shm");
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task UnderTheSameRules_TheAppAndTheNameStay()
    {
        await Memory([TelegramApp], [Domain("telegram.org")]).SaveAsync(Remembered(), CancellationToken.None);

        var routes = await Memory([TelegramApp], [Domain("telegram.org")]).LoadAsync(CancellationToken.None);

        Assert.Collection(routes,
            route => Assert.True(route.ByApp),
            route => Assert.True(route.ByName));
    }

    [Fact]
    public async Task ATunnelThatLostItsRules_DecidesEveryAddressByTheRanges()
    {
        // Туннель вёз всё и стал нейтральным: правила приложения и имени уехали на другой сервер.
        await Memory([TelegramApp], [Domain("telegram.org")]).SaveAsync(Remembered(), CancellationToken.None);

        var routes = await Memory([], []).LoadAsync(CancellationToken.None);

        Assert.All(routes, route => Assert.False(route.ByApp || route.ByName));
        Assert.Equal([TelegramAddress, TelegramName], routes.Select(route => route.Address));
    }

    [Fact]
    public async Task ADomainRuleMovedToAnotherBucket_DropsTheVerdictItsNameSettled()
    {
        await Memory([TelegramApp], [Domain("telegram.org")]).SaveAsync(Remembered(), CancellationToken.None);

        var routes = await Memory([TelegramApp], [], direct: [Domain("telegram.org")]).LoadAsync(CancellationToken.None);

        Assert.DoesNotContain(routes, route => route.ByName);
    }

    [Fact]
    public async Task TheOrderAndCaseOfTheRules_DoNotCount()
    {
        await Memory([TelegramApp, "svc=InstallService"], [Domain("a.example"), Domain("b.example")]).SaveAsync(Remembered(), CancellationToken.None);

        var routes = await Memory(["svc=installservice", TelegramApp], [Domain("b.example"), Domain("A.example")]).LoadAsync(CancellationToken.None);

        Assert.Contains(routes, route => route.ByApp);
    }

    [Fact]
    public async Task ARestoredAppAddress_TakesTheTunnelUnderTheRuleThatClaimedIt()
    {
        await Memory([TelegramApp], []).SaveAsync(Remembered(), CancellationToken.None);
        var applier = new TunnelApplier();

        await Warm(applier, await Memory([TelegramApp], []).LoadAsync(CancellationToken.None));

        Assert.Contains(TelegramAddress, applier.Tunneled);
    }

    [Fact]
    public async Task ARestoredAppAddress_TakesNoTunnelOnceTheAppRuleIsGone()
    {
        await Memory([TelegramApp], []).SaveAsync(Remembered(), CancellationToken.None);
        var applier = new TunnelApplier();

        await Warm(applier, await Memory([], []).LoadAsync(CancellationToken.None));

        Assert.Empty(applier.Tunneled);
    }

    private sealed class DelayedMemory : IRouteMemory
    {
        public TaskCompletionSource<IReadOnlyList<RememberedRoute>> Pending { get; } =
            new(TaskCreationOptions.RunContinuationsAsynchronously);

        public Task<IReadOnlyList<RememberedRoute>> LoadAsync(CancellationToken ct) => Pending.Task;

        public Task SaveAsync(IReadOnlyList<RememberedRoute> routes, CancellationToken ct) => Task.CompletedTask;
    }

#pragma warning disable xUnit1030
    [Fact]
    public async Task StartupRead_DoesNotReinstateABypassAfterALiveEdit()
    {
        using var stop = new CancellationTokenSource();
        var loading = new DelayedMemory();
        var cache = ActiveCache(loading);
        var run = cache.RunAsync(stop.Token);

        var host = TelegramName + "/32";
        cache.Rebuild([host], [], []);
        var current = Memory([], []);
        cache.SetMemory(current);
        var stale = new RememberedRoute(TelegramName, nameof(RouteVerdict.Direct), true, false, DateTimeOffset.UtcNow);
        loading.Pending.SetResult([stale]);
        stop.Cancel();
        await run.ConfigureAwait(false);

        var entries = cache.Snapshot();
        Assert.Empty(entries);
        var address = IPAddress.Parse(TelegramName);
        var verdict = cache.Classify(address);
        Assert.Equal(RouteVerdict.Proxy, verdict);
    }

    [Fact]
    public async Task ChangingANameLiveThenRevertingOffline_DoesNotRestoreTheTemporaryBypass()
    {
        var ct = CancellationToken.None;
        var host = Domain("telegram.org");
        var address = IPAddress.Parse(TelegramName);
        var before = Memory([], [host]);
        var active = ActiveCache(before);
        active.Note(address, RouteVerdict.Proxy);
        await active.PersistAsync(ct).ConfigureAwait(false);

        active.Rebuild([], [], [], _ => RouteVerdict.Direct);
        var changed = Memory([], [], [host]);
        active.SetMemory(changed);
        await active.PersistAsync(ct).ConfigureAwait(false);

        var current = await changed.LoadAsync(ct).ConfigureAwait(false);
        var live = Assert.Single(current);
        Assert.Equal(nameof(RouteVerdict.Direct), live.Verdict);
        Assert.True(live.ByName);

        var reverted = Memory([], [host]);
        var saved = await reverted.LoadAsync(ct).ConfigureAwait(false);
        var stale = Assert.Single(saved);
        Assert.False(stale.ByName);
        var next = ActiveCache(reverted);
        next.Restore(saved);
        var verdict = next.Classify(address);
        Assert.Equal(RouteVerdict.Proxy, verdict);
    }

    [Fact]
    public async Task PersistingDuringARebuild_DoesNotStampNewVerdictsWithOldRules()
    {
        var ct = CancellationToken.None;
        var host = Domain("telegram.org");
        var memory = Memory([], [host]);
        var cache = ActiveCache(memory);
        var address = IPAddress.Parse(TelegramName);
        cache.Note(address, RouteVerdict.Proxy);
        cache.Rebuild([], [], []);
        cache.Note(address, RouteVerdict.Direct);

        await cache.PersistAsync(ct).ConfigureAwait(false);
        var stored = await memory.LoadAsync(ct).ConfigureAwait(false);
        var row = Assert.Single(stored);

        Assert.False(row.ByName);
        Assert.False(row.ByApp);
    }

    [Fact]
    public async Task APreUpgradeSignatureCannotAuthoriseAStaleNameVerdict()
    {
        var ct = CancellationToken.None;
        var host = Domain("telegram.org");
        var memory = Memory([], [host]);
        var stale = new RememberedRoute(TelegramName, nameof(RouteVerdict.Direct), true, false, DateTimeOffset.UtcNow);
        await memory.SaveAsync([stale], ct).ConfigureAwait(false);
        var key = StoredRouteMemory.RulesKey(Tunnel);
        var text = $"proxy|{host.Kind}:{host.Value}";
        var bytes = System.Text.Encoding.UTF8.GetBytes(text);
        var hash = System.Security.Cryptography.SHA256.HashData(bytes);
        var legacy = Convert.ToHexStringLower(hash);
        await _store.SetSettingAsync(key, legacy, ct).ConfigureAwait(false);

        var saved = await memory.LoadAsync(ct).ConfigureAwait(false);

        var row = Assert.Single(saved);
        Assert.False(row.ByName);
    }

#pragma warning restore xUnit1030

    private static RoutingCache ActiveCache(IRouteMemory memory)
    {
        var applier = new TunnelApplier();
        var live = new IdleLive();
        var cache = new RoutingCache(applier, live, true, ["149.154.167.0/24"], [], [], 300, NullLogger<RoutingCache>.Instance, hot: 8);
        cache.SetMemory(memory);
        return cache;
    }

    private StoredRouteMemory Memory(IReadOnlyList<string> apps, IReadOnlyList<GeoDomain> proxy, IReadOnlyList<GeoDomain>? direct = null)
    {
        return new StoredRouteMemory(_store, Tunnel, apps, proxy, direct ?? [], []);
    }

    // Поднимает раздельный туннель без диапазонов и забирает в него память.
    private static async Task Warm(TunnelApplier applier, IReadOnlyList<RememberedRoute> routes)
    {
        var cache = new RoutingCache(applier, new IdleLive(), true, [], [], [], 300, NullLogger<RoutingCache>.Instance, hot: 8);
        cache.Restore(routes);
        await cache.WarmAsync(CancellationToken.None);
    }

    private static IReadOnlyList<RememberedRoute> Remembered()
    {
        var now = DateTimeOffset.UtcNow;
        return
        [
            new RememberedRoute(TelegramAddress, nameof(RouteVerdict.None), false, true, now),
            new RememberedRoute(TelegramName, nameof(RouteVerdict.Proxy), true, false, now.AddSeconds(-1)),
        ];
    }

    private static GeoDomain Domain(string value)
    {
        return new GeoDomain(GeoDomainKind.Domain, value);
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    [Fact]
    public Task OnlySuccessfulUnchangedSnapshotsAreSkipped() => CheckPersistenceAsync();

    private static async Task CheckPersistenceAsync()
    {
        var applier = new TunnelApplier();
        var live = new IdleLive();
        var cache = new RoutingCache(applier, live, true, [], [], [], 300, NullLogger<RoutingCache>.Instance);
        var memory = new RecordingMemory();
        cache.SetMemory(memory);
        var seen = DateTimeOffset.UtcNow.AddSeconds(-30);
        var route = new RememberedRoute(TelegramAddress, "Proxy", true, false, seen);
        cache.Restore([route]);
        var ct = CancellationToken.None;
        await cache.PersistAsync(ct).ConfigureAwait(false);
        await cache.PersistAsync(ct).ConfigureAwait(false);
        Assert.Equal(1, memory.Writes);
        var first = Assert.Single(memory.Rows);
        var address = IPAddress.Parse(TelegramAddress);
        cache.Note(address, RouteVerdict.Proxy);
        memory.Fail = true;
        await cache.PersistAsync(ct).ConfigureAwait(false);
        memory.Fail = false;
        await cache.PersistAsync(ct).ConfigureAwait(false);
        Assert.Equal(3, memory.Writes);
        var refreshed = Assert.Single(memory.Rows);
        Assert.True(refreshed.SeenAt > first.SeenAt);
        cache.SetMemory(memory);
        await cache.PersistAsync(ct).ConfigureAwait(false);
        Assert.Equal(4, memory.Writes);
        cache.RemoveAll();
        await cache.PersistAsync(ct).ConfigureAwait(false);
        await cache.PersistAsync(ct).ConfigureAwait(false);
        Assert.Empty(memory.Rows);
        Assert.Equal(5, memory.Writes);
    }

    private sealed class RecordingMemory : IRouteMemory
    {
        public int Writes { get; private set; }
        public bool Fail { get; set; }
        public IReadOnlyList<RememberedRoute> Rows { get; private set; } = [];

        public Task<IReadOnlyList<RememberedRoute>> LoadAsync(CancellationToken ct) => Task.FromResult(Rows);

        public Task SaveAsync(IReadOnlyList<RememberedRoute> routes, CancellationToken ct)
        {
            Writes++;
            if (Fail)
            {
                throw new IOException("Write failed");
            }

            Rows = routes;
            return Task.CompletedTask;
        }
    }
}
