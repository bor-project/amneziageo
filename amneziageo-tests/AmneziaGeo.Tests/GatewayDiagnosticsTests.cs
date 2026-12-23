using System.IO.Compression;
using System.Net.Sockets;
using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class GatewayDiagnosticsTests
{
    [Fact]
    public void NormalTrafficKeepsOnlySixIntervalsAndDoesNotTriggerAnIncident()
    {
        var traffic = new GatewayTraffic();
        var timeline = new GatewayTimeline(12, traffic, 0);
        timeline.ChildCounters("info gateway counters hop=0 limit=0");
        for (var period = 1; period <= 90; period++)
        {
            traffic.Opened();
            traffic.Sent(4, repeat: false);
            traffic.Sent(7, repeat: true);
            traffic.Received(3);
            traffic.Released();
            var now = 5000L * period;
            var cpu = 250 * period;
            var observed = timeline.Observe(now, cpu, ProtectionIssue.None);
            Assert.Equal(GatewayAlert.None, observed);
        }

        var snapshot = timeline.Snapshot();
        Assert.Equal(6, snapshot.Intervals.Length);
        Assert.Equal(90, snapshot.Traffic.Created);
        Assert.Equal(0, snapshot.Traffic.Current);
        Assert.Equal(0, snapshot.GrowthDrops);
        foreach (var sample in snapshot.Intervals)
        {
            Assert.Equal(5, sample.CpuCorePercent);
            Assert.Equal(5000, sample.Milliseconds);
            Assert.Equal(1, sample.Created);
            Assert.Equal(1, sample.Released);
            Assert.Equal(2, sample.Sent);
            Assert.Equal(1, sample.Received);
            Assert.Equal(1, sample.Repeated);
        }
    }

    [Fact]
    public void OverloadNeedsThreeHotIntervalsAndCaptureHasACooldown()
    {
        var traffic = new GatewayTraffic();
        var timeline = new GatewayTimeline(333, traffic, 0);
        var pressure = new GatewayPressure(NullLogger.Instance, null);
        pressure.Started(0);
        for (var flow = 0; flow < 1024; flow++)
        {
            traffic.Opened();
        }

        for (var tick = 5000; tick <= 75000; tick += 5000)
        {
            pressure.Sample(tick, tick, traffic.Current);
            var alert = timeline.Observe(tick, tick, pressure.Issue);
            var expected = tick is 15000 or 75000 ? GatewayAlert.Overload : GatewayAlert.None;
            Assert.Equal(expected, alert);
        }
    }

    [Fact]
    public void LimitsAndLoopsAreDistinctAndSessionCountersReset()
    {
        var traffic = new GatewayTraffic();
        var timeline = new GatewayTimeline(4321, traffic, 1);
        timeline.ChildCounters("info gateway counters hop=-1 limit=30");
        timeline.ChildCounters("info gateway counters hop=4 limit=2 secret");
        var missing = timeline.Snapshot();
        Assert.Null(missing.GrowthDrops);
        Assert.Null(missing.HopDrops);
        timeline.ChildCounters("info gateway counters hop=70 limit=15");
        var guard = timeline.Observe(5001, 200, ProtectionIssue.None);
        var combined = GatewayAlert.GrowthLimited | GatewayAlert.RepeatedHop;
        Assert.Equal(combined, guard);

        timeline.ChildCounters("info gateway counters hop=200 limit=100");
        var suppressed = timeline.Observe(10001, 400, ProtectionIssue.None);
        Assert.Equal(GatewayAlert.None, suppressed);
        traffic.OpenFailed(SocketError.TooManyOpenSockets);
        var exhausted = timeline.Observe(15001, 600, ProtectionIssue.None);
        Assert.Equal(GatewayAlert.SocketLimit, exhausted);
        var loop = timeline.Observe(20001, 800, ProtectionIssue.GatewayLoop);
        Assert.Equal(GatewayAlert.Loop, loop);
        var old = timeline.Snapshot();
        var clean = new GatewayTraffic();
        var restarted = new GatewayTimeline(4321, clean, 22001);
        var current = restarted.Snapshot();
        Assert.NotEqual(old.Session, current.Session);
        Assert.Equal(200, old.HopDrops);
        Assert.Null(current.HopDrops);
        Assert.Equal(0, current.Traffic.SocketLimits);
        Assert.Empty(current.Intervals);
    }

    [WindowsFact("Windows gateway archive")]
    public Task IncidentSurvivesAStoreReopenAndDisconnectedCollection() => VerifyArchiveAsync();

    private static async Task VerifyArchiveAsync()
    {
        var directory = Directory.CreateTempSubdirectory("gateway-test-");
        var root = directory.FullName;
        var path = Path.Combine(root, "state.db");
        var logPath = Path.Combine(root, "log.db");
        var db = new SqliteStateStore(path);
        var logs = new SqliteLogStore(logPath);
        try
        {
            await db.InitializeAsync().ConfigureAwait(false);
            await db.SetSettingAsync("log-level", "Error").ConfigureAwait(false);
            await db.SetSettingAsync("route-log", "false").ConfigureAwait(false);
            var logger = NullLogger.Instance;
            var traffic = new GatewayTraffic();
            var timeline = new GatewayTimeline(Environment.ProcessId, traffic, 0);
            timeline.ChildCounters("info gateway counters hop=0 limit=11");
            traffic.Opened();
            traffic.Sent(17, repeat: true);
            var alert = timeline.Observe(5000, 1000, ProtectionIssue.None);
            var snapshot = timeline.Snapshot();
            var capture = GatewayDiagnostics.RememberAsync(snapshot, alert, 0, db, logger, Task.CompletedTask);
            await capture.ConfigureAwait(false);
            db.ClearPool();
            db = new SqliteStateStore(path);
            await db.InitializeAsync().ConfigureAwait(false);
            var stored = await db.GetSettingAsync(GatewayDiagnostics.IncidentKey).ConfigureAwait(false);
            Assert.NotNull(stored);
            Assert.True(stored.Length < 16_384);
            Assert.DoesNotContain("127.0.0.1", stored);
            Assert.DoesNotContain("commandLine", stored);
            await logs.InitializeAsync().ConfigureAwait(false);
            var bundle = new DiagnosticsBundle(db, logs);
            var sources = new BundleSources(Gateway: ct => GatewayDiagnostics.RenderAsync([], db, logger, ct));
            var zipPath = await bundle.WriteAsync(root, "test", row => row.Message, sources).ConfigureAwait(false);
            using var zip = ZipFile.OpenRead(zipPath);
            var entry = zip.GetEntry("gateway.txt");
            Assert.NotNull(entry);
            using var stream = entry.Open();
            using var reader = new StreamReader(stream);
            var report = await reader.ReadToEndAsync().ConfigureAwait(false);
            Assert.Contains("tunnel=not running", report);
            Assert.Contains("[last recorded incident, historical]", report);
            Assert.Contains("app_version=", report);
            Assert.Contains("reason=GrowthLimited", report);
            Assert.Contains("role=agent pid=unavailable", report);
            Assert.Contains("udp_growth_drops=11", report);
            Assert.Contains("out/s=0.20", report);
            Assert.Contains("repeated/s=0.20", report);
            Assert.Contains($"session={snapshot.Session:N}", report);

            await db.SetSettingAsync(GatewayDiagnostics.IncidentKey, "invalid secret").ConfigureAwait(false);
            var damaged = await GatewayDiagnostics.RenderAsync([], db, logger, CancellationToken.None).ConfigureAwait(false);
            Assert.Contains("role=agent pid=", damaged);
            Assert.Contains("unavailable", damaged);
            Assert.DoesNotContain("invalid secret", damaged);
        }
        finally
        {
            logs.Dispose();
            logs.ClearPool();
            db.ClearPool();
            directory.Delete(true);
        }
    }
}
