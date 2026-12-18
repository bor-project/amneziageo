using System.Net;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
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
        using var lifetime = new CancellationTokenSource();
        var loop = tracker.RunAsync(lifetime.Token);
        try
        {
            var limit = TimeSpan.FromSeconds(5);
            await tracker.WarmStartCompleted.WaitAsync(limit).ConfigureAwait(false);
            Assert.Equal([Prefix], adapter.Routes);
            Assert.Equal([Prefix], adapter.Allowed);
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

    private DomainTracker Tracker(string name, Adapter adapter)
    {
        var log = NullLogger<DomainTracker>.Instance;
        var tracker = new DomainTracker(_store, adapter, adapter, log, name, "peer", [], [], 60, true);
        _trackers.Add(tracker);
        return tracker;
    }

    private sealed class Adapter : ITunnelRoutes, ITunnelAllowedIps
    {
        public HashSet<string> Routes { get; } = [];
        public HashSet<string> Allowed { get; } = [];
        public bool RejectAllowed { get; set; }
        public bool RejectRoute { get; set; }
        public bool Carries => Routes.Contains(Prefix) && Allowed.Contains(Prefix);

        public uint? FindTunnelIndex(string tunnelName) => 11;
        public IReadOnlyList<string> LocalSubnets() => [];

        public bool AddTunnelRoute(IPAddress ip, uint tunnelInterfaceIndex)
        {
            var cidr = $"{ip}/32";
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
                var prefix = $"{ip}/32";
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
        }
    }
}
