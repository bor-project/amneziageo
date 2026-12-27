using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetTrackerHandoffTests : IAsyncLifetime
{
    private const string Host = "route.example.com";
    private const string Ip = "192.0.2.31";
    private const string Prefix = Ip + "/32";
    private const string V6 = "2001:db8::1";
    private const string V6Prefix = V6 + "/128";
    private static readonly GeoDomain Rule = new(GeoDomainKind.Full, Host);
    private readonly string _path;
    private readonly SqliteStateStore _store;
    private readonly List<DomainTracker> _trackers = [];
    private long _listId;

    /// <summary>
    /// ctor
    /// </summary>
    public FleetTrackerHandoffTests()
    {
        var root = Path.GetTempPath();
        var filename = $"ageo-routes-{Guid.NewGuid():N}.db";
        _path = Path.Combine(root, filename);
        _store = new SqliteStateStore(_path);
    }

    public async ValueTask InitializeAsync()
    {
        await _store.InitializeAsync().ConfigureAwait(false);
        var list = new RoutingList(0, "main", [], [], [Rule], [], [], [], [], [], []);
        _listId = await _store.SaveRoutingListAsync(list).ConfigureAwait(false);
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var tracker in _trackers)
        {
            await tracker.PendingWrites().ConfigureAwait(false);
        }

        _store.ClearPool();
        var wal = _path + "-wal";
        var shm = _path + "-shm";
        File.Delete(_path);
        File.Delete(wal);
        File.Delete(shm);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(false, true)]
    [InlineData(false, false)]
    public async Task FailedTransfersRetainTheSourceUntilRetry(bool rejectAllowed, bool rejectRoute)
    {
        var from = new Adapter();
        var to = new Adapter { RejectAllowed = rejectAllowed, RejectRoute = rejectRoute };
        var first = Tracker("first", from);
        var second = Tracker("second", to);
        var now = DateTimeOffset.UtcNow;
        var answer = new DomainResolution(Host, [Ip], now);
        var ready = first.PrepareNames(_listId, [answer], [], []);
        Assert.True(ready);
        var firstAttempt = await TransferAsync().ConfigureAwait(false);
        if (rejectAllowed || rejectRoute)
        {
            Assert.False(firstAttempt);
            Assert.Contains(Prefix, from.Routes);
            Assert.Contains(Prefix, from.Allowed);
            Assert.Empty(to.Routes);
            Assert.Empty(to.Allowed);
            to.RejectAllowed = false;
            to.RejectRoute = false;
            var repeated = await TransferAsync().ConfigureAwait(false);
            Assert.True(repeated);
        }
        else
        {
            Assert.True(firstAttempt);
        }

        Assert.Empty(from.Routes);
        Assert.Empty(from.Allowed);
        Assert.Contains(Prefix, to.Routes);
        Assert.Contains(Prefix, to.Allowed);
        await second.PendingWrites().ConfigureAwait(false);
        var persisted = await _store.ListRoutingAnswersAsync("second", _listId).ConfigureAwait(false);
        var stored = Assert.Single(persisted);
        Assert.Equal(Host, stored.Domain);
        Assert.Equal([Ip], stored.Ips);

        Task<bool> TransferAsync()
        {
            return FleetHostedService.HandoffAsync(["first", "second"], SendAsync, CancellationToken.None);
        }

        Task<string?> SendAsync(string name, string command)
        {
            var ok = true;
            if (name == "second" && command == RuntimeSnapshotPipe.OpPrepareRules)
            {
                ok = second.PrepareNames(_listId, [answer], [], []);
            }

            if (name == "first" && command == RuntimeSnapshotPipe.OpRules)
            {
                first.Remove(Host);
            }

            Assert.True(from.Carries || to.Carries);
            var result = ok ? "ok" : "-";
            return Task.FromResult<string?>(result);
        }
    }

    [Fact]
    public async Task RestartRestoresOnlyCurrentAndFreshAnswers()
    {
        var now = DateTimeOffset.UtcNow;
        var staleTime = now.AddMinutes(-5);
        var current = new DomainResolution(Host, [Ip], now);
        var old = new DomainResolution("gone.example.com", ["192.0.2.33"], now);
        var expired = new DomainResolution("old.example.com", ["192.0.2.34"], staleTime);
        var blocked = new GeoDomain(GeoDomainKind.Full, old.Domain);
        var inactive = new GeoDomain(GeoDomainKind.Full, expired.Domain);
        await _store.SaveTunnelProjectionAsync("second", true, [], [Rule, inactive], [], [], [], [], [blocked], _listId)
            .ConfigureAwait(false);
        await _store.SaveDomainResolutionAsync("second", current, _listId).ConfigureAwait(false);
        await _store.SaveDomainResolutionAsync("second", old, _listId).ConfigureAwait(false);
        await _store.SaveDomainResolutionAsync("second", expired, _listId).ConfigureAwait(false);
        var adapter = new Adapter();
        var tracker = Tracker("second", adapter);
        await RestoreAsync(tracker).ConfigureAwait(false);
        Assert.Equal([Prefix], adapter.Routes);
        Assert.Equal([Prefix], adapter.Allowed);
    }

    [Theory]
    [InlineData(Ip, V6, "2001:db8::2")]
    [InlineData(V6, Ip, "192.0.2.58")]
    public async Task RepeatedHandoffsKeepEachFamilyAgeInMemoryAndOnDisk(
        string freshIp,
        string olderIp,
        string updatedIp)
    {
        var now = DateTimeOffset.UtcNow;
        var earlier = now.AddSeconds(-55);
        var middle = now.AddSeconds(-20);
        var later = now.AddSeconds(10);
        var fresh = new DomainResolution(Host, [freshIp], now);
        var older = new DomainResolution(Host, [olderIp], earlier);
        var updated = new DomainResolution(Host, [updatedIp], middle);
        var peer = new KnownNames(_listId, [updated]);
        var source = new KnownNames(_listId, [fresh, older]);
        var rules = new NameRules([Rule], [], []);
        var list = new ActiveRoutingListMaterialization(_listId, 1, 1, [], [Rule], [], [], [], []);
        foreach (var name in new[] { "first", "second" })
        {
            var owner = new FleetLentOwner(name, rules);
            var incoming = FleetNameTransfer.Select(name, _listId, [owner], [source], now, 60);
            var adapter = new Adapter();
            var tracker = Tracker(name, adapter, stripV6: false);
            tracker.ApplyList(list, []);
            var prepared = tracker.PrepareNames(_listId, incoming.Tunnel, [], []);
            Assert.True(prepared);
            Assert.Contains(Prefix, adapter.Routes);
            Assert.Contains(V6Prefix, adapter.Routes);
            Assert.Equal(adapter.Routes, adapter.Allowed);

            await tracker.PendingWrites().ConfigureAwait(false);
            var saved = await _store.ListRoutingAnswersAsync(name, _listId).ConfigureAwait(false);
            var disk = new KnownNames(_listId, saved);
            source = tracker.SnapshotNames();
            foreach (var snapshot in new[] { source, disk })
            {
                var oldRow = Assert.Single(snapshot.Answers, row => row.ResolvedAt == earlier);
                var newRow = Assert.Single(snapshot.Answers, row => row.ResolvedAt == now);
                Assert.Equal([olderIp], oldRow.Ips);
                Assert.Equal([freshIp], newRow.Ips);

                var expired = FleetNameTransfer.Select(name, _listId, [owner], [snapshot], later, 60);
                var remaining = Assert.Single(expired.Tunnel);
                Assert.Equal([freshIp], remaining.Ips);

                var competing = FleetNameTransfer.Select(name, _listId, [owner], [snapshot, peer], now, 60);
                var winner = Assert.Single(competing.Tunnel, row => row.ResolvedAt == middle);
                Assert.Equal([updatedIp], winner.Ips);
            }
        }
    }

    [Theory]
    [InlineData(Ip, V6, null)]
    [InlineData(V6, Ip, null)]
    [InlineData(Ip, V6, "192.0.2.58")]
    [InlineData(V6, Ip, "2001:db8::2")]
    public async Task RefreshAfterRestartUpdatesOnlyTheQueriedFamily(
        string queried,
        string other,
        string? dropped)
    {
        var now = DateTimeOffset.UtcNow;
        var oldTime = now.AddSeconds(-30);
        var otherTime = now.AddSeconds(-20);
        var addresses = new List<string> { queried };
        if (dropped is not null)
        {
            addresses.Add(dropped);
        }

        var original = new DomainResolution(Host, addresses, oldTime);
        var untouched = new DomainResolution(Host, [other], otherTime);
        await _store.SaveTunnelProjectionAsync("second", true, [], [Rule], [], [], [], [], [], _listId)
            .ConfigureAwait(false);
        var firstAdapter = new Adapter();
        var first = Tracker("second", firstAdapter, stripV6: false);
        var prepared = first.PrepareNames(_listId, [original, untouched], [], []);
        Assert.True(prepared);
        await first.PendingWrites().ConfigureAwait(false);

        var adapter = new Adapter();
        var tracker = Tracker("second", adapter, stripV6: false);
        await RestoreAsync(tracker).ConfigureAwait(false);
        var restored = tracker.SnapshotNames();
        var prior = Assert.Single(restored.Answers, row => row.ResolvedAt == oldTime);
        Assert.Equal(addresses.Count, prior.Ips.Count);
        tracker.Replace(Host, [queried]);
        await tracker.PendingWrites().ConfigureAwait(false);
        var memory = tracker.SnapshotNames();
        var saved = await _store.ListRoutingAnswersAsync("second", _listId).ConfigureAwait(false);
        foreach (var rows in new[] { memory.Answers, saved })
        {
            var refreshed = Assert.Single(rows, row => row.ResolvedAt >= now);
            var kept = Assert.Single(rows, row => row.ResolvedAt == otherTime);
            Assert.Equal([queried], refreshed.Ips);
            Assert.Equal([other], kept.Ips);
        }

        Assert.Equal(2, adapter.Routes.Count);
        Assert.Equal(adapter.Routes, adapter.Allowed);
    }

    [Fact]
    public async Task ExistingRoutesAcceptNewerAnswersWithoutReinstallingOrRevivingOtherAddresses()
    {
        const string sibling = "192.0.2.58";
        var now = DateTimeOffset.UtcNow;
        var earlier = now.AddSeconds(-40);
        var original = new DomainResolution(Host, [Ip, sibling, V6], earlier);
        var adapter = new Adapter();
        var tracker = Tracker("second", adapter, stripV6: false);
        var ready = tracker.PrepareNames(_listId, [original], [], []);
        Assert.True(ready);
        adapter.RejectAllowed = true;
        var fresh = new DomainResolution(Host, [Ip], now);
        var updated = tracker.PrepareNames(_listId, [fresh], [], []);
        Assert.True(updated);
        var repeated = tracker.PrepareNames(_listId, [original], [], []);
        Assert.True(repeated);
        await tracker.PendingWrites().ConfigureAwait(false);
        var saved = await _store.ListRoutingAnswersAsync("second", _listId).ConfigureAwait(false);
        var latest = Assert.Single(saved, row => row.ResolvedAt == now);
        Assert.Equal([Ip], latest.Ips);
        var all = await _store.ListDomainResolutionsAsync("second").ConfigureAwait(false);
        var combined = Assert.Single(all);
        Assert.Equal(3, combined.Ips.Count);
        Assert.Equal(now, combined.ResolvedAt);

        tracker.SetTtl(20);
        tracker.EvictIdle();
        Assert.Equal([Prefix], adapter.Routes);
        Assert.Equal([Prefix], adapter.Allowed);
        var snapshot = tracker.SnapshotNames();
        var live = Assert.Single(snapshot.Answers);
        Assert.Equal([Ip], live.Ips);
        Assert.Equal(now, live.ResolvedAt);
    }

    [Fact]
    public void HandoffIncludesInstalledNamesAndRoutedHostsAcrossProjections()
    {
        var adapter = new Adapter();
        var tracker = Tracker("first", adapter, stripV6: false);
        var now = DateTimeOffset.UtcNow;
        var answer = new DomainResolution(Host, [Ip, V6], now);
        var prepared = tracker.PrepareNames(_listId, [answer], [], []);
        Assert.True(prepared);
        var extra = IPAddress.Parse("192.0.2.42");
        var bypass = IPAddress.Parse("192.0.2.43");
        var pending = IPAddress.Parse("192.0.2.44");
        var tunnel = new RoutingCache.Held(extra, RouteVerdict.Proxy, RoutePlan.Tunnel, true, false, false, false, 0, 60);
        var direct = new RoutingCache.Held(bypass, RouteVerdict.Direct, RoutePlan.Bypass, true, false, true, false, 0, 60);
        var missing = tunnel with { Address = pending, Routed = false };
        var snapshot = FleetHandoff.Destinations(tracker, [tunnel, direct, missing, tunnel]);
        Assert.Equal(3, snapshot.Count);
        Assert.Contains(Ip, snapshot);
        Assert.Contains(V6, snapshot);
        Assert.Contains("192.0.2.42", snapshot);
    }

    [Fact]
    public void HandoffCapturesAnAppAddressWithoutDomainRules()
    {
        var adapter = new Adapter();
        adapter.Allowed.Add(Prefix);
        var tracker = Tracker("app", adapter, stripV6: false);
        var added = tracker.UpdateAppIps([Ip]);
        Assert.True(added);
        var snapshot = FleetHandoff.Destinations(tracker, []);
        Assert.Single(snapshot);
        Assert.Contains(Ip, snapshot);
    }

    [Fact]
    public async Task TrafficKeepsOnlyTheActiveFamilyWithoutOverridingNewerDns()
    {
        const string replacement = "192.0.2.58";
        var first = new Adapter();
        var second = new Adapter();
        var cache = RoutingCacheTests.CreateSplitCache(60);
        var source = Tracker("first", first, stripV6: false, routing: cache);
        var target = Tracker("second", second, stripV6: false);
        var list = new ActiveRoutingListMaterialization(_listId, 1, 1, [], [Rule], [], [], [], []);
        source.ApplyList(list, []);
        target.ApplyList(list, []);
        var resolved = DateTimeOffset.UtcNow.AddSeconds(-90);
        var original = new DomainResolution(Host, [Ip, V6], resolved);
        var ready = source.PrepareNames(_listId, [original], [], []);
        Assert.True(ready);
        var address = IPAddress.Parse(Ip);
        cache.Note(address);
        var snapshot = source.SnapshotNames();
        var rules = new NameRules([Rule], [], []);
        var owner = new FleetLentOwner("second", rules);
        var now = DateTimeOffset.UtcNow;
        var selected = FleetNameTransfer.Select("second", _listId, [owner], [snapshot], now, 60);
        var active = Assert.Single(selected.Tunnel);
        Assert.Equal([Ip], active.Ips);
        Assert.Equal(resolved, active.ResolvedAt);
        Assert.NotNull(active.LastUsedAt);
        var moved = target.PrepareNames(_listId, selected.Tunnel, [], []);
        Assert.True(moved);
        target.EvictIdle();
        Assert.Equal([Prefix], second.Routes);
        Assert.Equal([Prefix], second.Allowed);
        var next = target.SnapshotNames();
        var again = Assert.Single(next.Answers);
        Assert.Equal(active.LastUsedAt, again.LastUsedAt);
        await target.PendingWrites().ConfigureAwait(false);
        var saved = await _store.ListRoutingAnswersAsync("second", _listId).ConfigureAwait(false);
        var stored = Assert.Single(saved);
        Assert.Equal(resolved, stored.ResolvedAt);
        Assert.Null(stored.LastUsedAt);

        var newer = now.AddSeconds(-20);
        var answer = new DomainResolution(Host, [replacement], newer);
        var peer = new KnownNames(_listId, [answer]);
        var updated = FleetNameTransfer.Select("second", _listId, [owner], [next, peer], now, 60);
        var winner = Assert.Single(updated.Tunnel);
        Assert.Equal([replacement], winner.Ips);
        var later = now.AddSeconds(61);
        var expired = FleetNameTransfer.Select("second", _listId, [owner], [next], later, 60);
        Assert.Empty(expired.Tunnel);
    }

    [Fact]
    public void BlockedRouteRemembersUseWithoutRefreshingDns()
    {
        var adapter = new Adapter();
        var tracker = Tracker("first", adapter);
        var list = new ActiveRoutingListMaterialization(_listId, 1, 1, [], [Rule], [], [], [], []);
        tracker.ApplyList(list, []);
        var now = DateTimeOffset.UtcNow;
        var earlier = now.AddSeconds(-90);
        var original = new DomainResolution(Host, [Ip], earlier);
        var active = original with { LastUsedAt = now };
        var rules = new NameRules([], [], [Rule]);
        var owner = new FleetLentOwner("first", rules);
        var previous = new KnownNames(_listId, [original]);
        var first = FleetNameTransfer.Select("first", _listId, [owner], [previous], earlier, 60);
        tracker.RememberDecisions(first);
        var current = new KnownNames(_listId, [active]);
        var second = FleetNameTransfer.Select("first", _listId, [owner], [current], now, 60);
        tracker.RememberDecisions(second);
        var known = tracker.SnapshotNames();
        var remembered = Assert.Single(known.Answers);
        Assert.Equal(now, remembered.LastUsedAt);
        Assert.Equal(earlier, remembered.ResolvedAt);
        Assert.Empty(adapter.Allowed);
    }

    [Fact]
    public async Task ShorteningLifetimeWakesAnIdleTracker()
    {
        var withdrawal = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var adapter = new Adapter { Withdrawal = withdrawal };
        var tracker = Tracker("deadline", adapter);
        using var lifetime = new CancellationTokenSource();
        var loop = tracker.RunAsync(lifetime.Token);
        var timeout = TimeSpan.FromSeconds(5);
        try
        {
            await tracker.WarmStartCompleted.WaitAsync(timeout).ConfigureAwait(false);
            var resolved = DateTimeOffset.UtcNow.AddSeconds(-40);
            var answer = new DomainResolution(Host, [Ip], resolved);
            var added = tracker.PrepareNames(_listId, [answer], [], []);
            Assert.True(added);
            Assert.True(adapter.Carries);

            tracker.SetTtl(1);
            await withdrawal.Task.WaitAsync(timeout).ConfigureAwait(false);
            Assert.False(tracker.IsTracked(Host));
            Assert.Empty(adapter.Routes);
            Assert.Empty(adapter.Allowed);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await loop.ConfigureAwait(false);
        }
    }

    private static async Task RestoreAsync(DomainTracker tracker)
    {
        using var lifetime = new CancellationTokenSource();
        var loop = tracker.RunAsync(lifetime.Token);
        try
        {
            var limit = TimeSpan.FromSeconds(5);
            await tracker.WarmStartCompleted.WaitAsync(limit).ConfigureAwait(false);
        }
        finally
        {
            await lifetime.CancelAsync().ConfigureAwait(false);
            await loop.ConfigureAwait(false);
        }
    }

    [Fact]
    public void StaticAndDynamicOwnersKeepTheRouteUntilBothReleaseIt()
    {
        var adapter = new Adapter();
        var tracker = Tracker("second", adapter);
        var installed = tracker.PrepareRanges([Prefix]);
        Assert.True(installed);
        var now = DateTimeOffset.UtcNow;
        var answer = new DomainResolution(Host, [Ip], now);
        var added = tracker.PrepareNames(_listId, [answer], [], []);
        Assert.True(added);
        var projected = new ActiveRoutingListMaterialization(_listId, 1, 1, [], [Rule], [], [], [], []);
        tracker.ApplyList(projected, []);
        Assert.True(adapter.Carries);
        tracker.Remove(Host);
        Assert.Empty(adapter.Allowed);
        Assert.Empty(adapter.Routes);
    }

    [Fact]
    public void HomeDnsCannotBeLearnedOrReinstalledByAppMemory()
    {
        const string dns = "192.168.178.53";
        var adapter = new Adapter();
        var cache = RoutingCacheTests.CreateSplitCache(60);
        adapter.Subnets = ["192.168.178.0/24"];
        TunnelRunner.RefreshAppNetworks(adapter, cache, null);
        var tracker = Tracker("lan", adapter, routing: cache);
        var learned = new List<string>();
        var promoted = new List<string>();
        tracker.SetAppDestinationSink(learned.AddRange);
        tracker.DomainPromoted += promoted.Add;
        tracker.NoteResolution(Host, [dns, Ip]);
        var restored = tracker.UpdateAppIps([dns]);
        var handled = tracker.NoteAppRemotes([dns]);
        Assert.True(restored);
        Assert.True(handled);
        Assert.Empty(adapter.Routes);
        Assert.Empty(adapter.Allowed);
        Assert.Empty(learned);
        Assert.Empty(promoted);
    }

    [Fact]
    public void HomeDnsOnAdapterChangeLosesItsRememberedHostRouteAndAllowedIp()
    {
        const string dns = "192.168.178.53";
        const string host = dns + "/32";
        var adapter = new Adapter();
        var cache = RoutingCacheTests.CreateSplitCache(60);
        var tracker = Tracker("lan", adapter, routing: cache);
        tracker.SetAppMemoryCheck(_ => true);
        adapter.Allowed.Add(host);
        adapter.Allowed.Add(Prefix);
        var installed = tracker.UpdateAppIps([dns, Ip]);
        Assert.True(installed);
        Assert.Contains(host, adapter.Routes);
        Assert.True(adapter.Carries);

        adapter.Subnets = ["192.168.178.0/24"];
        TunnelRunner.RefreshAppNetworks(adapter, cache, tracker);
        var rearmed = tracker.UpdateAppIps([dns]);
        Assert.True(rearmed);
        Assert.DoesNotContain(host, adapter.Routes);
        Assert.DoesNotContain(host, adapter.Allowed);
        Assert.True(adapter.Carries);
        var apps = tracker.AppRoutes();
        Assert.DoesNotContain(dns, apps.Keys);
    }

    [Fact]
    public async Task HomeDnsIsFilteredWhenLoadingAppMemoryFromSqlite()
    {
        const string dns = "192.168.178.53";
        const string name = "app-memory";
        var log = NullLogger<AppDestinationMemory>.Instance;
        var before = new Adapter();
        const string host = dns + "/32";
        before.Allowed.Add(host);
        before.Allowed.Add(Prefix);
        var original = Tracker(name, before);
        var previous = new AppDestinationMemory(_store, original, name, ["client.exe"], log);
        previous.Note([dns, Ip]);
        using var stop = new CancellationTokenSource();
        var saving = previous.RunAsync(stop.Token);
        await stop.CancelAsync().ConfigureAwait(false);
        await saving.ConfigureAwait(false);

        var after = new Adapter { Subnets = ["192.168.178.0/24"] };
        after.Allowed.Add(Prefix);
        var cache = RoutingCacheTests.CreateSplitCache(60);
        TunnelRunner.RefreshAppNetworks(after, cache, null);
        var tracker = Tracker(name, after, routing: cache);
        var memory = new AppDestinationMemory(_store, tracker, name, ["client.exe"], log);
        using var finish = new CancellationTokenSource();
        var loading = memory.RunAsync(finish.Token);
        for (var wait = 0; wait < 300 && !memory.Holds(Ip); wait++)
        {
            await Task.Delay(10).ConfigureAwait(false);
        }

        await finish.CancelAsync().ConfigureAwait(false);
        await loading.ConfigureAwait(false);
        var local = memory.Holds(dns);
        var remote = memory.Holds(Ip);
        Assert.False(local);
        Assert.True(remote);
        Assert.True(after.Carries);
        Assert.Single(after.Routes);
        Assert.Single(after.Allowed);
    }

    [Fact]
    public void HomeDnsDoesNotFollowARemoteSiblingOfAPromotedName()
    {
        const string dns = "192.168.178.53";
        var adapter = new Adapter { Subnets = ["192.168.178.0/24"] };
        adapter.Allowed.Add(Prefix);
        var cache = RoutingCacheTests.CreateSplitCache(60);
        TunnelRunner.RefreshAppNetworks(adapter, cache, null);
        var tracker = Tracker("lan", adapter, routing: cache);
        var learned = new List<string>();
        tracker.SetAppDestinationSink(learned.AddRange);
        tracker.NoteResolution(Host, [Ip, dns]);
        var handled = tracker.NoteAppRemotes([Ip, dns]);
        tracker.NoteResolution(Host, [dns]);
        Assert.True(handled);
        Assert.Equal([Ip], learned);
        Assert.True(adapter.Carries);
        Assert.Single(adapter.Routes);
        Assert.Single(adapter.Allowed);
    }

    private DomainTracker Tracker(
        string name,
        Adapter adapter,
        bool stripV6 = true,
        RoutingCache? routing = null)
    {
        var log = NullLogger<DomainTracker>.Instance;
        var tracker = new DomainTracker(_store, adapter, adapter, log, name, "peer", [], [], 60, stripV6, routing);
        _trackers.Add(tracker);
        return tracker;
    }

    private sealed class Adapter : ITunnelRoutes, ITunnelAllowedIps
    {
        public HashSet<string> Routes { get; } = [];
        public HashSet<string> Allowed { get; } = [];
        public bool RejectAllowed { get; set; }
        public bool RejectRoute { get; set; }
        public TaskCompletionSource? Withdrawal { get; init; }
        public bool Carries => Routes.Contains(Prefix) && Allowed.Contains(Prefix);

        public uint? FindTunnelIndex(string tunnelName) => 11;
        public IReadOnlyList<string> Subnets { get; set; } = [];
        public IReadOnlyList<string> LocalSubnets() => Subnets;

        private static string HostRoute(IPAddress ip)
        {
            return ip.AddressFamily == AddressFamily.InterNetwork ? $"{ip}/32" : $"{ip}/128";
        }

        public bool AddTunnelRoute(IPAddress ip, uint tunnelInterfaceIndex)
        {
            var cidr = HostRoute(ip);
            return AddTunnelCidr(cidr, tunnelInterfaceIndex);
        }

        public bool AddTunnelCidr(string cidr, uint tunnelInterfaceIndex)
        {
            Assert.Contains(cidr, Allowed);
            if (RejectRoute)
            {
                return false;
            }

            Routes.Add(cidr);
            return true;
        }

        public void RemoveTunnelCidr(string cidr, uint tunnelInterfaceIndex) => Routes.Remove(cidr);

        public void RemoveTunnelRoutes(IReadOnlyCollection<IPAddress> ips, uint tunnelInterfaceIndex)
        {
            foreach (var ip in ips)
            {
                var prefix = HostRoute(ip);
                Routes.Remove(prefix);
            }
        }

        public void FlushWithdrawals()
        {
        }

        public bool AddAllowedIps(string tunnelName, string peerPublicKeyBase64, IReadOnlyList<string> cidrs)
        {
            if (RejectAllowed)
            {
                return false;
            }

            Allowed.UnionWith(cidrs);
            return true;
        }

        public bool RemoveAllowedIps(string tunnelName, string peerPublicKeyBase64, IReadOnlyList<string> cidrs)
        {
            Allowed.ExceptWith(cidrs);
            return true;
        }

        public void QueueRemoveAllowedIps(string tunnelName, string peerPublicKeyBase64, IReadOnlyList<string> cidrs)
        {
            Allowed.ExceptWith(cidrs);
            if (cidrs.Count > 0)
            {
                Withdrawal?.TrySetResult();
            }
        }
    }
}
