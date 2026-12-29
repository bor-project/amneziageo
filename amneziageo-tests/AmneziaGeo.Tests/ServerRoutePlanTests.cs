using System.Text.Json;
using System.Text.Json.Nodes;
using AmneziaGeo.Android.Engine;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ServerRoutePlanTests
{
    private const string Range = "192.0.2.0/24";
    private const string Resolver = "198.18.255.254";
    private const string Pool = "198.19.128.0/17";
    private const string Host = Resolver + "/32";

    private static OfferedRoutes Policy(string source = "hello")
    {
        var addresses = new[] { Range, Host, Pool };
        var dns = new[] { Resolver };
        var pools = new[] { Pool };
        var stamp = DateTimeOffset.UnixEpoch.AddDays(1);
        var routes = new OfferedRoutes("ready", source, stamp, string.Empty, addresses, dns, true, pools);
        return routes with { Revision = routes.Digest() };
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("hello")]
    public void ServerRoutesReplaceOnlyTheDisabledList(string source)
    {
        var policy = Policy(source);
        var offer = ServerOffer.None.WithRoutes(policy);
        var local = new ConfigTransport("office", false) { UseRouting = true };
        var disabled = local with { UseRouting = false };
        var localPlan = ServerRoutePlan.Resolve(offer, local, true);
        var serverPlan = ServerRoutePlan.Resolve(offer, disabled, true);
        var external = ServerRoutePlan.Resolve(ServerOffer.None, disabled, true);

        Assert.Null(localPlan);
        Assert.Null(external);
        Assert.NotNull(serverPlan);
        Assert.True(serverPlan.UseRoutes);
        Assert.True(serverPlan.FakeDns);
        Assert.Equal(policy.Addresses, serverPlan.Addresses);
        Assert.Equal(policy.Dns, serverPlan.Resolvers);
    }

    [Fact]
    public void UnreadyPolicyCannotBeTreatedAsAnEmptyList()
    {
        var policy = Policy();
        var pending = policy with { State = "pending" };
        var failed = policy with { State = "failed" };
        var removed = policy with { State = "removed" };
        var rev = ServerRoutePlan.Revision(pending);

        var expected = $"pending:{policy.Revision}:{policy.Updated.UtcTicks}";
        Assert.Equal(expected, rev);
        Assert.Throws<InvalidOperationException>(() => ServerRoutePlan.Select(pending, false, null));
        Assert.Throws<InvalidOperationException>(() => ServerRoutePlan.Select(failed, true, null));
        var cleared = ServerRoutePlan.Select(removed, false, null);
        Assert.Null(cleared);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void EmptyAndRemovedPoliciesHaveDifferentRuntimePlans(bool xray)
    {
        var policy = Policy();
        var empty = policy with { Addresses = [], Dns = [], Pools = [], FakeDns = false };
        var removed = empty with { State = "removed" };
        var ready = ServerOffer.None.WithRoutes(empty);
        var cleared = ServerOffer.None.WithRoutes(removed);
        var transport = new ConfigTransport("office", false) { UseRouting = false };
        var active = ServerRoutePlan.Resolve(ready, transport, xray);
        var retired = ServerRoutePlan.Resolve(cleared, transport, xray);
        Assert.NotNull(active);
        Assert.True(active.UseRoutes);
        Assert.Empty(active.Addresses);
        Assert.False(active.FakeDns);
        Assert.False(retired?.UseRoutes ?? false);
        var emptyKey = ServerRoutePlan.Revision(empty);
        var removedKey = ServerRoutePlan.Revision(removed);
        Assert.NotEqual(emptyKey, removedKey);
    }

    [Theory]
    [InlineData(XrayFakeDnsMode.Client, false, true, false)]
    [InlineData(XrayFakeDnsMode.Off, true, true, false)]
    [InlineData(XrayFakeDnsMode.Server, false, false, false)]
    [InlineData(XrayFakeDnsMode.Server, false, true, true)]
    public void ExplicitChoiceAndStandbyNeverInstallAnotherFakePool(
        XrayFakeDnsMode choice,
        bool disabled,
        bool owner,
        bool locked)
    {
        var policy = Policy();
        var settings = new XrayTunOptions(FakeDns: choice) { FakeDnsDisabled = disabled };
        var serialized = settings.Write();
        var saved = XrayTunOptions.Read(serialized);
        var plan = ServerRoutePlan.Select(policy, false, saved, owner, locked);

        Assert.Equal(settings, saved);
        Assert.NotNull(plan);
        var retained = Assert.Single(plan.Addresses);
        Assert.Equal(Range, retained);
        Assert.Empty(plan.Pools);
        Assert.Empty(plan.Resolvers);
        var original = new[] { Range, Host, Pool };
        Assert.Equal(original, policy.Addresses);
    }

    [Fact]
    public void ExplicitServerDnsKeepsTheLocalRoutingList()
    {
        var settings = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Server);
        var policy = Policy();
        var plan = ServerRoutePlan.Select(policy, true, settings);
        Assert.NotNull(plan);
        Assert.False(plan.UseRoutes);
        Assert.Empty(plan.Addresses);
        var services = plan.Services;
        var expected = new[] { Host, Pool };
        Assert.Equal(expected, services);
    }

    [Fact]
    public void WindowsAwgUsesOnlyTheOfferedResolverAndDoesNotMutateTheProfile()
    {
        const string config = "[Interface]\nAddress = 10.1.1.2/32\n# ag-routes: hello\n[Peer]\nPublicKey = a\n";
        var original = Policy();
        var policy = original with { Addresses = [Range], Dns = ["10.1.1.1"], Pools = ["198.19.0.0/16"] };
        var plan = ServerRoutePlan.Select(policy, false, null);
        Assert.NotNull(plan);
        var effective = WgConfigEditor.ApplyAllowedIps(config, plan.Addresses);
        var dns = plan.ApplyDns(null);
        var empty = Array.Empty<string>();
        var services = TunnelServices.Plan(effective, ServerOffer.None, dns, empty, empty, false, false, true, false, false, serverPlan: plan);
        Assert.DoesNotContain("AllowedIPs", config);
        Assert.Contains("AllowedIPs = 192.0.2.0/24, 10.1.1.1/32, 198.19.0.0/16", effective);
        Assert.Equal(policy.Dns, services.Resolvers);
        Assert.Contains("198.19.0.0/16", services.Routes);
        Assert.Contains("10.1.1.1/32", services.Routes);
    }

    [Fact]
    public void AndroidIgnoresStaleLocalRulesForAnEmptyServerList()
    {
        var previous = GeoRoutingPlan.Full with { TunnelApps = ["local"], DirectRoutes = [Range], Live = true };
        var empty = Array.Empty<string>();
        var plan = new ServerRoutePlan(true, empty, empty, empty);
        var serialized = JsonSerializer.Serialize(plan);
        var restored = JsonSerializer.Deserialize<ServerRoutePlan>(serialized);
        var active = previous.WithServer(restored);

        Assert.False(active.FullTunnel);
        Assert.False(active.Live);
        Assert.Empty(active.TunnelApps);
        Assert.Empty(active.DirectRoutes);
        Assert.Empty(active.ProxyRoutes);
        var app = Assert.Single(previous.TunnelApps);
        Assert.Equal("local", app);
    }

    [Fact]
    public void XrayResolvesThroughServerWithoutClientSubstitutionOrImportedFallback()
    {
        var policy = Policy();
        const string custom = """{"sniffing":{"enabled":true,"destOverride":["http","fakedns"],"routeOnly":false}}""";
        var settings = new XrayTunOptions(CustomJson: custom);
        var server = ServerRoutePlan.Select(policy, false, settings);
        Assert.NotNull(server);
        var effective = server.ApplyXray(settings);
        var gateways = new[] { "198.19.0.1/30" };
        var input = new XrayTunInput("ageo-test", "Test", 1500, gateways);
        var main = new JsonObject { ["protocol"] = "freedom", ["tag"] = "up" };
        var dns = new XrayDnsInput(53, "1.1.1.1", FakePool: "198.18.0.0/16", TunAddress: "198.19.0.2");
        var builder = XrayConfigBuilder.Build(input, main, effective, dns);
        var ranges = Array.Empty<string>();
        var names = Array.Empty<GeoDomain>();
        var empty = new XrayRoutingBucket(ranges, names);
        var proxy = new XrayRoutingBucket(server.Addresses, names);
        var profile = new XrayRoutingInput(proxy, empty, empty, false, false)
        {
            DnsOptions = effective,
            ServerPlan = server,
        };
        var config = XrayRoutingBuilder.Build(builder, profile);
        var parsed = JsonNode.Parse(config);
        Assert.NotNull(parsed);
        Assert.Equal(XrayFakeDnsMode.Server, effective.FakeDns);
        Assert.Null(parsed["fakedns"]);
        var sniffing = parsed["inbounds"]![0]!["sniffing"]!;
        var routeOnly = (bool?)sniffing["routeOnly"];
        var protocols = sniffing["destOverride"]!.AsArray();
        var protocol = Assert.Single(protocols)?.GetValue<string>();
        Assert.True(routeOnly);
        Assert.Equal("http", protocol);
        var resolver = (string?)parsed["dns"]!["servers"]![0];
        var rules = parsed["routing"]!["rules"]!.AsArray();
        var upstream = (string?)rules[1]!["outboundTag"];
        var pool = (string?)rules[2]!["ip"]![1];
        var fallback = (string?)rules[^1]!["outboundTag"];
        Assert.Equal(Resolver, resolver);
        Assert.Equal("up", upstream);
        Assert.Equal(Pool, pool);
        Assert.Equal("ageo-direct", fallback);
    }

    [Theory]
    [InlineData("inline")]
    [InlineData("hello")]
    public void SwitchingToLocalAwgLeavesTheServerAddressesOutOfTheRuntimeCopy(string source)
    {
        const string config = "[Interface]\nDNS = 10.1.1.1\n[Peer]\nAllowedIPs = 192.0.2.0/24, 198.19.128.0/17\n";
        var policy = Policy(source);
        var offer = ServerOffer.None.WithRoutes(policy);
        var transport = new ConfigTransport("office", false) { UseRouting = true };
        var local = ServerRoutePlan.Resolve(offer, transport, false);
        Assert.NotNull(local);
        Assert.False(local.UseRoutes);
        var runtime = WgConfigEditor.ApplyAllowedIps(config, local.Addresses);
        Assert.DoesNotContain("AllowedIPs", runtime);
        Assert.Contains("DNS = 10.1.1.1", runtime);
        Assert.Contains(Pool, config);
        var selected = new[] { "203.0.113.0/24" };
        var declared = WgConfigEditor.GetAllowedIps(runtime);
        var full = AllowedIpsResolver.Build(false, declared, selected);
        var split = AllowedIpsResolver.Build(true, declared, selected);
        Assert.Contains("0.0.0.0/0", full);
        Assert.Equal(selected, split);
        var restored = ServerRoutePlan.Select(policy, false, null);
        Assert.NotNull(restored);
        Assert.Equal(policy.Addresses, restored.Addresses);
    }

    [Fact]
    public void PlainResolverDoesNotAdvertiseFakeDns()
    {
        var original = Policy();
        var routes = original with { FakeDns = false, Pools = [], Addresses = [Range] };
        var plan = ServerRoutePlan.Select(routes, false, XrayTunOptions.Default);
        Assert.NotNull(plan);
        Assert.False(plan.FakeDns);
        Assert.Equal(routes.Dns, plan.Resolvers);
        var effective = plan.ApplyXray(null);
        Assert.Equal(Resolver, effective.RemoteDns);
        Assert.Equal(XrayFakeDnsMode.Off, effective.FakeDns);
    }

    [Fact]
    public void PresetsOnlyKeepsTheRequiredList()
    {
        const string answer = """{"server":"amneziageo","version":"1","client":"a","features":{"presets":{"only":true}}}""";
        var parsed = ServerOffer.Parse(answer);
        var routes = Policy();
        var offer = parsed.WithRoutes(routes);
        var disabled = new ConfigTransport("office", false) { UseRouting = false };
        var awg = ServerRoutePlan.Resolve(offer, disabled, false);
        var xray = ServerRoutePlan.Resolve(offer, disabled, true);
        Assert.NotNull(awg);
        Assert.False(awg.UseRoutes);
        Assert.Empty(awg.Addresses);
        Assert.Null(xray);
    }

    [Fact]
    public void RevokedServerModeIsRestoredWhenTheServerAdvertisesItAgain()
    {
        var connection = new NullAgentConnection();
        var editor = new XrayTunEditorViewModel(connection, "office");
        var settings = new XrayTunOptions(FakeDns: XrayFakeDnsMode.Server);
        editor.SetServerMode(true, true);
        editor.Apply(settings);
        editor.SetServerMode(false, true);
        var hidden = (XrayFakeDnsMode)editor.FakeDnsMode;
        Assert.Equal(XrayFakeDnsMode.Off, hidden);
        Assert.False(editor.IsDirty);
        editor.SetServerMode(true, true);
        var restored = (XrayFakeDnsMode)editor.FakeDnsMode;
        Assert.Equal(XrayFakeDnsMode.Server, restored);
        Assert.False(editor.IsDirty);
    }

    [Fact]
    public void EditorReflectsAutomaticServerChoiceWithoutMakingTheProfileDirty()
    {
        var connection = new NullAgentConnection();
        var editor = new XrayTunEditorViewModel(connection, "office");
        editor.SetServerMode(true, false);
        var mode = (XrayFakeDnsMode)editor.FakeDnsMode;
        Assert.True(editor.ServerFakeDnsAvailable);
        Assert.Equal(XrayFakeDnsMode.Server, mode);
        Assert.False(editor.IsDirty);
        editor.FakeDnsMode = (int)XrayFakeDnsMode.Off;
        Assert.True(editor.IsDirty);
        editor.CaptureBaseline();
        editor.SetServerMode(true, true);
        editor.SetServerMode(true, false);
        var after = (XrayFakeDnsMode)editor.FakeDnsMode;
        Assert.Equal(XrayFakeDnsMode.Off, after);
        Assert.False(editor.IsDirty);
    }
}
