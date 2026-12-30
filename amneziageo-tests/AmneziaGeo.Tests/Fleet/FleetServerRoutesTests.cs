using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

#pragma warning disable xUnit1030

public sealed class FleetServerRoutesTests
{
    private const string Network = "192.0.2.0/24";
    private const string Resolver = "10.8.0.1/32";
    private const string Service = "fd42::1/128";

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void StandbyNeverRecoversDefaultRoutesFromTheServerProjection(bool xray)
    {
        var ranges = new[] { "0.0.0.0/0", "::/0", "0.0.0.0/1", "128.0.0.0/1", "::/1", "8000::/1", Network };
        var empty = Array.Empty<string>();
        var policy = new OfferedRoutes("ready", "hello", DateTimeOffset.UnixEpoch, "", ranges, empty, false, empty);
        var offer = ServerOffer.None.WithRoutes(policy);
        var config = new ConfigTransport("standby", false) { UseRouting = false };
        var plan = ServerRoutePlan.Resolve(offer, config, xray, false);
        Assert.NotNull(plan);
        Assert.True(plan.UseRoutes);
        var standby = TunnelRunner.AssignedRanges(plan.Addresses, false);
        var specific = Assert.Single(standby);
        Assert.Equal(Network, specific);
        var primary = TunnelRunner.AssignedRanges(plan.Addresses, true);
        Assert.Equal(ranges, primary);
        var services = new[] { Resolver, Service };
        var startup = plan.Addresses.Concat(services).ToArray();
        var allowed = TunnelRunner.StartupAllowedIps(false, plan.Addresses, startup, services, false, false);
        var expected = new[] { Network, Resolver, Service };
        Assert.Equal(expected, allowed);
        Assert.Equal(ranges, policy.Addresses);
    }

    [Fact]
    public void PromotionRestoresHalvesAndKeepsDisabledIpv6OffTheAdapter()
    {
        var declared = new[] { "0.0.0.0/0", "::/0", Network };
        var services = new[] { Resolver, Service };
        var startup = declared.Concat(services).ToArray();
        var connected = TunnelRunner.StartupAllowedIps(false, declared, startup, services, true, true);
        var expected = new[] { "0.0.0.0/1", "128.0.0.0/1", Network, Resolver };
        Assert.Equal(expected, connected);
    }

    [Fact]
    public void EmptyStandbyProjectionCannotRecoverFallbackDefaults()
    {
        var empty = Array.Empty<string>();
        var services = new[] { Resolver };
        var allowed = TunnelRunner.StartupAllowedIps(false, empty, services, services, false, false);
        Assert.Equal(services, allowed);
        var isolated = TunnelRunner.StartupAllowedIps(false, empty, empty, empty, false, false);
        Assert.Empty(isolated);
    }

    [Fact]
    public void SplitStandbyDoesNotReinstallTheEntireDeclaredPolicy()
    {
        var declared = new[] { "0.0.0.0/0", "::/0", Network };
        var services = new[] { Resolver };
        var startup = new[] { Resolver, Service, "203.0.113.8/32" };
        var ranges = TunnelRunner.StartupAllowedIps(true, declared, startup, services, true, false);
        var expected = new[] { Resolver, "203.0.113.8/32" };
        Assert.Equal(expected, ranges);
    }

    [Theory]
    [InlineData("awg-a", "awg-c", "xray")]
    [InlineData("xray", "awg-c", "awg-a")]
    public void HandoverKeepsResolverAndDefaultOnTheSameGuardedMember(
        string first,
        string second,
        string third)
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var single = new AgentControl();
        var mode = new AgentMode { MultiServer = true };
        var resolver = new FleetResolverHolder(single, mode, fleet, live);
        var names = new[] { first, second, third };
        var preferences = names.Select((name, index) => new PersonalSlot(name, index, null)).ToArray();
        fleet.Recommend(preferences);
        var controls = new Dictionary<string, AgentControl>();
        var duties = new Dictionary<string, TunnelDuties>();
        foreach (var name in names)
        {
            fleet.Add(name);
            var control = new AgentControl();
            control.SetTarget(name);
            control.SetRunning(true);
            control.SetConnected(true);
            controls.Add(name, control);
            Publish(name);
        }

        AssertActive(first);
        controls[first].HoldTraffic();
        SwitchTo(second);
        controls[second].HoldTraffic();
        SwitchTo(third);
        controls[third].HoldTraffic();
        AssertActive(string.Empty);
        controls[first].SetConnected(true);
        SwitchTo(first);
        controls[second].SetConnected(true);
        controls[third].SetConnected(true);
        var updated = preferences.Reverse().Select((slot, index) => slot with { Priority = index }).ToArray();
        fleet.Recommend(updated);
        SwitchTo(third);

        void Publish(string name)
        {
            var duty = fleet.For(name);
            duties[name] = duty;
            live.Publish(name, controls[name], duty);
        }

        void SwitchTo(string expected)
        {
            var fallen = live.Fallen();
            fleet.RefreshCarrier(fallen);
            Assert.Equal(expected, fleet.Carrier);
            var ordered = FleetHostedService.Ordered(fleet, names);
            var plan = FleetHostedService.PlanChange(ordered, name => duties[name], fleet.For);
            Assert.Equal(expected, plan.Start[0]);
            live.SetHandoff(true);
            foreach (var name in plan.Stop)
            {
                live.Drop(name);
            }

            AssertActive(string.Empty);
            foreach (var name in plan.Start)
            {
                Publish(name);
            }

            AssertActive(string.Empty);
            var unsafeRelease = FleetHostedService.CanReleaseHandoff(fleet, live, expected, false);
            Assert.False(unsafeRelease);
            var ready = FleetHostedService.CanReleaseHandoff(fleet, live, expected, true);
            Assert.True(ready);
            live.SetHandoff(false);
            AssertActive(expected);
        }

        void AssertActive(string expected)
        {
            var requested = fleet.Describe(names);
            var snapshot = FleetStatusBroker.DescribeCarrier(requested, live);
            Assert.Equal(expected, snapshot.Carrier);
            var owner = controls.GetValueOrDefault(expected);
            Assert.Same(owner, resolver.Current);
            foreach (var item in snapshot.Servers)
            {
                var selected = item.Name == expected;
                Assert.Equal(selected, item.CarriesDefault);
                Assert.Equal(selected, item.HoldsResolver);
                if (owner is not null)
                {
                    AssertRoutes(item.Name, duties[item.Name], selected);
                }
            }
        }
    }

    private static void AssertRoutes(
        string name,
        TunnelDuties duty,
        bool selected)
    {
        var ranges = new[] { "0.0.0.0/0", Network };
        var dns = new[] { "10.8.0.1" };
        var pools = Array.Empty<string>();
        var policy = new OfferedRoutes("ready", "hello", DateTimeOffset.UnixEpoch, "", ranges, dns, false, pools);
        var offer = ServerOffer.None.WithRoutes(policy);
        var config = new ConfigTransport(name, false) { UseRouting = false };
        var xray = name == "xray";
        var plan = ServerRoutePlan.Resolve(offer, config, xray, duty.HoldsResolver);
        Assert.NotNull(plan);
        var assigned = TunnelRunner.AssignedRanges(plan.Addresses, duty.CarriesDefault);
        var services = plan.Services;
        var allowed = TunnelRunner.StartupAllowedIps(false, assigned, assigned, services, true, duty.CarriesDefault);
        var expected = selected ? new[] { "0.0.0.0/1", "128.0.0.0/1", Network, Resolver } : new[] { Network };
        Assert.Equal(expected, allowed);
        var resolver = selected ? dns : pools;
        Assert.Equal(resolver, plan.Resolvers);
    }

    [Theory]
    [InlineData("awg-a")]
    [InlineData("xray")]
    public async Task ServerProfilesAcknowledgeBothPhasesUntilALocalListIsAssigned(string local)
    {
        var names = new[] { "awg-a", "awg-c", "xray" };
        var path = Path.GetTempFileName();
        var store = new SqliteStateStore(path);
        var ct = TestContext.Current.CancellationToken;
        var calls = new List<string>();
        try
        {
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var noRoutes = Array.Empty<string>();
            var noNames = Array.Empty<GeoDomain>();
            foreach (var name in names)
            {
                if (name != local)
                {
                    await store.SaveTunnelProjectionAsync(
                        name, false, noRoutes, noNames, noRoutes, noRoutes, noNames, noRoutes, noNames, null, ct)
                        .ConfigureAwait(false);
                }
            }

            var ready = await FleetHostedService.HandoffAsync(names, SendAsync, ct).ConfigureAwait(false);
            Assert.True(ready);
            var expected = new[] { "prepare-rules", "prepare-rules", "prepare-rules", "rules", "rules", "rules" };
            Assert.Equal(expected, calls);

            calls.Clear();
            var routes = new[] { Network };
            await store.SaveTunnelProjectionAsync(
                "awg-c", true, routes, noNames, noRoutes, noRoutes, noNames, noRoutes, noNames, 7, ct)
                .ConfigureAwait(false);
            var stale = await FleetHostedService.HandoffAsync(names, SendAsync, ct).ConfigureAwait(false);
            Assert.False(stale);
            Assert.DoesNotContain("rules", calls);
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

        async Task<string?> SendAsync(string name, string operation)
        {
            calls.Add(operation);
            if (name == local)
            {
                return "ok";
            }

            return await TunnelRunner.ConfirmServerRulesAsync(store, name, ct).ConfigureAwait(false);
        }
    }
}

#pragma warning restore xUnit1030
