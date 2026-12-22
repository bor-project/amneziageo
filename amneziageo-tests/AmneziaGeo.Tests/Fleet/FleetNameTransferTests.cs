using System.Net;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetNameTransferTests
{
    private const long ListId = 7;
    private const long OtherList = 8;
    private const int Lifetime = 60;
    private const string Host = "www.example.com";
    private const string First = "192.0.2.1";
    private const string Second = "192.0.2.2";
    private const string Third = "192.0.2.3";
    private const string V6 = "2001:db8::1";
    private static readonly GeoDomain Broad = new(GeoDomainKind.Domain, "example.com");
    private static readonly GeoDomain Exact = new(GeoDomainKind.Full, Host);
    private static readonly NameRules Category = new([Broad], [], []);
    private static readonly NameRules Specific = new([Exact], [], []);

    [Theory]
    [InlineData("reserve", RouteVerdict.Proxy)]
    [InlineData("block", RouteVerdict.Block)]
    [InlineData("direct", RouteVerdict.Direct)]
    public void OfflineTargetAndReturnReuseBothAddressFamilies(
        string fallback,
        RouteVerdict expected)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.SetOrder(["reserve", "target"]);
        fleet.SetRole("reserve", TunnelRoles.Primary);
        fleet.SetRole("target", TunnelRoles.Reserve);
        fleet.Add("reserve");
        fleet.Add("target");
        var key = FleetTargets.Key(ListId, "domain:" + Host);
        var target = RuleTarget.Parse("target");
        var spare = RuleTarget.Parse(fallback);
        var route = new RuleRoute(target, spare);
        fleet.SetTarget(key, route);
        var rule = new GeoRule(GeoRuleKind.Domain, Host);
        var now = DateTimeOffset.UtcNow;
        var answer = new DomainResolution(Host, [First, V6], now);
        var snapshot = new KnownNames(ListId, [answer]);

        Check("target", RouteVerdict.Proxy);
        fleet.Remove("target");
        Check("reserve", expected);
        if (expected == RouteVerdict.Block)
        {
            var alternate = RuleTarget.Parse("reserve");
            var updated = new RuleRoute(target, alternate);
            fleet.SetTarget(key, updated);
            Check("reserve", RouteVerdict.Proxy);
        }

        fleet.Add("target");
        Check("target", RouteVerdict.Proxy);
        var released = fleet.Share("reserve", ListId, [rule]);
        Assert.Empty(released);

        void Check(string name, RouteVerdict verdict)
        {
            var share = fleet.Share(name, ListId, [rule]);
            var current = Assert.Single(share);
            var rules = current.Role switch
            {
                RouteRole.Block => new NameRules([], [], [Exact]),
                RouteRole.Direct => new NameRules([], [Exact], []),
                _ => Specific
            };
            var owner = new FleetLentOwner(name, rules);
            var transfer = FleetNameTransfer.Select(name, ListId, [owner], [snapshot], now, Lifetime);
            if (verdict == RouteVerdict.Proxy)
            {
                var ips = transfer.Tunnel.SelectMany(row => row.Ips).ToArray();
                Assert.Equal([First, V6], ips);
                return;
            }

            Assert.Empty(transfer.Tunnel);
            foreach (var ip in answer.Ips)
            {
                var address = IPAddress.Parse(ip);
                var actual = transfer.Verdict(address);
                Assert.Equal(verdict, actual);
            }
        }
    }

    [Fact]
    public void OnlyCurrentAnswersFromTheSameListSurvive()
    {
        var now = DateTimeOffset.UtcNow;
        var owner = new FleetLentOwner("A", Category);
        var freshAt = now.AddSeconds(1 - Lifetime);
        var expiredAt = now.AddSeconds(-Lifetime);
        var futureAt = now.AddSeconds(1);
        var fresh = new DomainResolution(Host, [First, First, "invalid", "127.0.0.1", "::1"], freshAt);
        var expired = new DomainResolution("expired.example.com", [Second], expiredAt);
        var future = new DomainResolution("future.example.com", [Third], futureAt);
        var unknown = new DomainResolution("unknown.example.com", [Third]);
        var foreign = new DomainResolution(Host, [Second], now);
        var local = new KnownNames(ListId, [fresh, expired, future, unknown]);
        var other = new KnownNames(OtherList, [foreign]);

        var transfer = FleetNameTransfer.Select("A", ListId, [owner], [local, other], now, Lifetime);
        var disabled = FleetNameTransfer.Select("A", ListId, [owner], [local], now, 0);

        var answer = Assert.Single(transfer.Tunnel);
        Assert.Equal(Host, answer.Domain);
        Assert.Equal([First], answer.Ips);
        Assert.Equal(freshAt, answer.ResolvedAt);
        Assert.Empty(disabled.Tunnel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheNewestAnswerReplacesOnlyItsOwnAddressFamily(bool reverse)
    {
        var now = DateTimeOffset.UtcNow;
        var before = now.AddSeconds(-10);
        var owner = new FleetLentOwner("A", Specific);
        var old = new DomainResolution("WWW.Example.com.", [First, V6], before);
        var recent = new DomainResolution(Host, [Second, Third], now);
        var former = new KnownNames(ListId, [old]);
        var current = new KnownNames(ListId, [recent]);
        var sources = reverse ? new[] { current, former } : new[] { former, current };

        var transfer = FleetNameTransfer.Select("A", ListId, [owner], sources, now, Lifetime);

        var v4 = Assert.Single(transfer.Tunnel, row => row.ResolvedAt == now);
        var v6 = Assert.Single(transfer.Tunnel, row => row.ResolvedAt == before);
        Assert.Equal(Host, v6.Domain);
        Assert.Equal([Second, Third], v4.Ips);
        Assert.Equal([V6], v6.Ips);
    }

    [Fact]
    public void CachedAddressesFollowTheSpecificRuleAndReturnToTheFallback()
    {
        var now = DateTimeOffset.UtcNow;
        var old = new FleetLentOwner("A", Specific);
        var next = new FleetLentOwner("B", Specific);
        var fallback = new FleetLentOwner("C", Category);
        var row = new DomainResolution(Host, [First, Second], now);
        var known = new KnownNames(ListId, [row]);

        var initial = FleetNameTransfer.Select("A", ListId, [old, fallback], [known], now, Lifetime);
        var moved = FleetNameTransfer.Select("B", ListId, [fallback, next], [known], now, Lifetime);
        var left = FleetNameTransfer.Select("A", ListId, [fallback, next], [known], now, Lifetime);
        var waiting = FleetNameTransfer.Select("C", ListId, [fallback, next], [known], now, Lifetime);
        var resumed = FleetNameTransfer.Select("C", ListId, [fallback], [known], now, Lifetime);
        var removed = FleetNameTransfer.Select("B", ListId, [], [known], now, Lifetime);

        Assert.Single(initial.Tunnel);
        var assigned = Assert.Single(moved.Tunnel);
        Assert.Equal(row.Ips, assigned.Ips);
        Assert.Empty(left.Tunnel);
        Assert.Empty(waiting.Tunnel);
        var restored = Assert.Single(resumed.Tunnel);
        Assert.Equal(row.Ips, restored.Ips);
        Assert.Equal(row.ResolvedAt, restored.ResolvedAt);
        Assert.Empty(removed.Tunnel);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void SharedAddressesRespectBlockBeforeDirectBeforeTunnel(bool reverse)
    {
        var now = DateTimeOffset.UtcNow;
        var direct = new GeoDomain(GeoDomainKind.Full, "direct.example.com");
        var block = new GeoDomain(GeoDomainKind.Full, "blocked.example.com");
        var rules = new NameRules([], [direct], [block]);
        var peer = new FleetLentOwner("A", rules);
        var owner = new FleetLentOwner("B", Category);
        var allowed = new DomainResolution(Host, [First, Second, Third], now);
        var bypass = new DomainResolution(direct.Value, [First, Second], now);
        var denied = new DomainResolution(block.Value, [Second], now);
        var rows = reverse ? new[] { denied, bypass, allowed } : new[] { allowed, bypass, denied };
        var known = new KnownNames(ListId, rows);

        var transfer = FleetNameTransfer.Select("B", ListId, [owner, peer], [known], now, Lifetime);

        var answer = Assert.Single(transfer.Tunnel);
        Assert.Equal(Host, answer.Domain);
        Assert.Equal([Third], answer.Ips);
        var first = IPAddress.Parse(First);
        var second = IPAddress.Parse(Second);
        var third = IPAddress.Parse(Third);
        var firstVerdict = transfer.Verdict(first);
        var secondVerdict = transfer.Verdict(second);
        var thirdVerdict = transfer.Verdict(third);
        Assert.Equal(RouteVerdict.Direct, firstVerdict);
        Assert.Equal(RouteVerdict.Block, secondVerdict);
        Assert.Equal(RouteVerdict.None, thirdVerdict);
    }

    [Fact]
    public async Task ReadPrefersTheLivePipeAndRecoversTheSameListFromSqliteOnFailover()
    {
        var source = Guid.NewGuid().ToString("N");
        var target = Guid.NewGuid().ToString("N");
        var foreign = Guid.NewGuid().ToString("N");
        var folder = Path.GetTempPath();
        var filename = $"ageo-names-{source}.db";
        var path = Path.Combine(folder, filename);
        var store = new SqliteStateStore(path);
        var now = DateTimeOffset.UtcNow;
        var saved = new DomainResolution(Host, [First], now);
        var other = new DomainResolution("foreign.example.com", [Second], now);
        var live = new DomainResolution("live.example.com", [V6], now);
        var snapshot = new KnownNames(ListId, [live, saved]);
        var payload = JsonSerializer.Serialize(snapshot);
        var local = new KnownNames(ListId, []);
        var current = new ActiveRoutingListMaterialization(ListId, 1, 1, [], [Broad], [], [], [], []);
        var logger = NullLogger.Instance;
        using var deadline = new CancellationTokenSource(15000);
        var ct = deadline.Token;
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await store.SaveTunnelProjectionAsync(source, true, [], [Exact], [], [], [], [], [], ListId, ct)
                .ConfigureAwait(false);
            await store.SaveTunnelProjectionAsync(foreign, true, [], [], [], [], [], [], [], OtherList, ct)
                .ConfigureAwait(false);
            await store.SaveDomainResolutionAsync(source, saved, ListId, ct).ConfigureAwait(false);
            await store.SaveDomainResolutionAsync(source, other, OtherList, ct).ConfigureAwait(false);
            await store.SaveDomainResolutionAsync(foreign, other, ListId, ct).ConfigureAwait(false);

            using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
            var server = RuntimeSnapshotPipe.ServeAsync(source, AnswerAsync, logger, stop.Token);
            try
            {
                var known = await RuntimeSnapshotPipe.ReadKnownNamesAsync(source, logger, ct).ConfigureAwait(false);
                Assert.NotNull(known);
                Assert.Equal(ListId, known.ListId);
                var received = Assert.Single(known.Answers, row => row.Domain == live.Domain);
                Assert.Equal(live.Ips, received.Ips);
                Assert.Equal(now, received.ResolvedAt);

                var active = await FleetNameTransfer.ReadAsync(
                    store, target, current, [source, foreign], [], local, Lifetime, logger, ct).ConfigureAwait(false);
                var carried = Assert.Single(active.Tunnel);
                Assert.Equal(live.Domain, carried.Domain);
                Assert.Equal([V6], carried.Ips);
            }
            finally
            {
                await stop.CancelAsync().ConfigureAwait(false);
                await server.WaitAsync(ct).ConfigureAwait(false);
            }

            await Assert.ThrowsAsync<IOException>(() => FleetNameTransfer.ReadAsync(
                store, target, current, [source], [], local, Lifetime, logger, ct)).ConfigureAwait(false);

            var fallback = await FleetNameTransfer.ReadAsync(
                store, target, current, [], [source, foreign], local, Lifetime, logger, ct).ConfigureAwait(false);
            var restored = Assert.Single(fallback.Tunnel);
            Assert.Equal(Host, restored.Domain);
            Assert.Equal([First], restored.Ips);
            Assert.Equal(now, restored.ResolvedAt);
        }
        finally
        {
            store.ClearPool();
            File.Delete(path);
            var wal = path + "-wal";
            var shm = path + "-shm";
            File.Delete(wal);
            File.Delete(shm);
        }

        Task<string> AnswerAsync(string operation, CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var reply = operation == RuntimeSnapshotPipe.OpKnownNames ? payload : string.Empty;
            return Task.FromResult(reply);
        }
    }
}
