using AmneziaGeo.Dal;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetCarrierTests
{
    [Fact]
    public void ReturningPrimaryStartsAfterPreviousResolverStops()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] { "main", "backup", "extra" };
        fleet.SetOrder(names);
        fleet.Add("backup");
        fleet.Add("extra");
        var previous = fleet.For("backup");
        var unchanged = fleet.For("extra");
        fleet.Add("main");
        var plan = FleetHostedService.PlanChange(names, Running, fleet.For);
        var expectedStop = new[] { "backup" };
        var expectedStart = new[] { "main", "backup" };
        Assert.Equal(expectedStop, plan.Stop);
        Assert.Equal(expectedStart, plan.Start);

        TunnelDuties? Running(string name) => name switch
        {
            "backup" => previous,
            "extra" => unchanged,
            _ => null,
        };
    }

    [Fact]
    public void HandoffWaitsForTheReplacementWithResolverAndDefaultRoute()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var names = new[] {"main", "backup" };
        fleet.SetOrder(names);
        fleet.Add("main");
        fleet.Add("backup");
        Publish("main", TunnelDuties.Sole, true);
        Publish("backup", TunnelDuties.None, true);
        Check("main");

        fleet.Remove("main");
        live.Drop("main");
        Check(string.Empty);
        var replacement = Publish("backup", TunnelDuties.Sole, false);
        Check(string.Empty);
        live.SetHandoff(true);
        replacement.SetConnected(true);
        Check(string.Empty);
        var ready = live.ConnectedCarrier("backup");
        Assert.Same(replacement, ready);
        live.SetHandoff(false);
        Check("backup");
        replacement.SetRunning(false);
        Check(string.Empty);

        AgentControl Publish(string name, TunnelDuties duties, bool connected)
        {
            var control = new AgentControl();
            control.SetTarget(name);
            control.SetRunning(true);
            control.SetConnected(connected);
            live.Publish(name, control, duties);
            return control;
        }

        void Check(string expected)
        {
            var planned = fleet.Describe(names);
            var active = FleetStatusBroker.DescribeCarrier(planned, live);
            Assert.Equal(expected, active.Carrier);
            foreach (var server in active.Servers)
            {
                var carries = server.Name == expected;
                Assert.Equal(carries, server.CarriesDefault);
                Assert.Equal(carries, server.HoldsResolver);
            }
        }
    }

    [Fact]
    public async Task ReaddressKeepsTheAdapterOfARetryingPeerUntilItLeaves()
    {
        var folder = Path.GetTempPath();
        var id = Guid.NewGuid();
        var filename = $"fleet-peers-{id:N}.db";
        var path = Path.Combine(folder, filename);
        var store = new SqliteStateStore(path);
        var ct = TestContext.Current.CancellationToken;
        var adapterKey = TunnelPaths.AdapterPeersKey("main");
        var rulesKey = TunnelPaths.PeersKey("main");
        var all = new[] {"main", "backup" };
        var ready = new[] {"main" };
        try
        {
#pragma warning disable xUnit1030
            await store.InitializeAsync(ct).ConfigureAwait(false);
            await FleetHostedService.PublishPeersAsync(store, all, true, ct).ConfigureAwait(false);
            await FleetHostedService.PublishPeersAsync(store, ready, false, ct).ConfigureAwait(false);
            var peers = await store.GetSettingAsync(adapterKey, ct).ConfigureAwait(false);
            var recipients = await store.GetSettingAsync(rulesKey, ct).ConfigureAwait(false);
            Assert.Equal("backup", peers);
            Assert.Equal(string.Empty, recipients);
            await FleetHostedService.PublishPeersAsync(store, ready, true, ct).ConfigureAwait(false);
            var removed = await store.GetSettingAsync(adapterKey, ct).ConfigureAwait(false);
#pragma warning restore xUnit1030
            Assert.Equal(string.Empty, removed);
        }
        finally
        {
            store.ClearPool();
            var wal = path + "-wal";
            var shm = path + "-shm";
            File.Delete(path);
            File.Delete(wal);
            File.Delete(shm);
        }
    }
}
