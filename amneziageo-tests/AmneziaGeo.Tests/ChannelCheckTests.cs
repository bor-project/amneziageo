using System.Net;
using System.Net.Sockets;

using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;

using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The check has one job: name the leg that is broken. A verdict that blames the wrong leg sends the user to the
/// wrong place, so every ladder here is one the support thread actually saw.
/// </summary>
public sealed class ChannelCheckTests
{
    [Theory]
    [InlineData("type=xhttp&security=reality", 443)]
    [InlineData("type=grpc", 443)]
    [InlineData("type=kcp", 0)]
    public async Task XrayLink_UsesTheEndpointAndItsTransport(string query, int port)
    {
        var text = $"vless://cda26884-b9cd-4ce2-9188-34ebb59560ab@vpn.example:443/?{query}";
        var store = NewProbeStore();

        var carrier = await ServerProbe.EndpointAsync(store, "probe", text, null, CancellationToken.None).ConfigureAwait(false);

        var expected = ("vpn.example", port);
        Assert.Equal(expected, carrier);
    }

    [Fact]
    public async Task XrayJson_ProbesTheConfiguredEndpoint()
    {
        var text = """
            {
              "outbounds": [
                {
                  "protocol": "vless",
                  "settings": { "address": "vpn.example", "port": 8443 },
                  "streamSettings": { "network": "xhttp", "security": "reality" }
                }
              ]
            }
            """;
        var store = NewProbeStore();

        var carrier = await ServerProbe.EndpointAsync(store, "probe", text, null, CancellationToken.None).ConfigureAwait(false);

        var expected = ("vpn.example", 8443);
        Assert.Equal(expected, carrier);
    }

    [Fact]
    public async Task XrayIpv6_UsesTheLiteralWithoutBrackets()
    {
        var text = "vless://cda26884-b9cd-4ce2-9188-34ebb59560ab@[2001:db8::1]:9443/?type=tcp";
        var store = NewProbeStore();

        var carrier = await ServerProbe.EndpointAsync(store, "probe", text, null, CancellationToken.None).ConfigureAwait(false);

        var expected = ("2001:db8::1", 9443);
        Assert.Equal(expected, carrier);
    }

    [Fact]
    public async Task XrayRealityCard_MeasuresTheListeningTcpPort()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var endpoint = (IPEndPoint)listener.LocalEndpoint;
        var text = $"vless://cda26884-b9cd-4ce2-9188-34ebb59560ab@127.0.0.1:{endpoint.Port}/?type=xhttp&security=reality";
        var store = NewProbeStore();
        var timeout = TimeSpan.FromSeconds(10);
        using var budget = new CancellationTokenSource(timeout);
        var carrier = await ServerProbe.EndpointAsync(store, "probe", text, null, budget.Token).ConfigureAwait(false);
        var server = new SweepServer("probe", carrier.Host, carrier.Port);
        var servers = new[] { server };

        var accepted = listener.AcceptTcpClientAsync(budget.Token);
        var response = await CardProbe.RunAsync(servers, false, null, budget.Token).ConfigureAwait(false);
        using var connection = await accepted.ConfigureAwait(false);

        var lines = response.Split('\n');
        Assert.Equal(2, lines.Length);
        var row = SweepRow.TryParse(lines[1]);
        Assert.NotNull(row);
        Assert.Equal("probe", row.Config);
        Assert.Equal(LegState.Ok, row.State);
        Assert.True(row.RttMs >= 0);
        Assert.Equal(endpoint, connection.Client.LocalEndPoint);
    }

    private static SqliteStateStore NewProbeStore()
    {
        var name = $"probe-{Guid.NewGuid():N}.db";
        var path = Path.Combine(TestStorage.Root, name);
        return new SqliteStateStore(path);
    }

    [Fact]
    public void LossOnTheGateway_BlamesTheLocalNetwork()
    {
        var (key, args, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Bad, RttMs: 3, LossPercent: 22),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, RttMs: 40, LossPercent: 0, MaxPacketBytes: 1472),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.LocalLoss, key);
        Assert.Equal(CheckLegs.Gateway, culprit);
        Assert.Equal("22", args[0]);
    }

    [Fact]
    public void LossPastACleanGateway_BlamesThePathToTheServer()
    {
        var (key, _, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, RttMs: 2, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Bad, RttMs: 41, LossPercent: 20, MaxPacketBytes: 1472),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.PathLoss, key);
        Assert.Equal(CheckLegs.Endpoint, culprit);
    }

    [Fact]
    public void APathThatCutsPackets_NamesTheMtuToSet()
    {
        var (key, args, _) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1280),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.PathMtu, key);
        Assert.Equal("1280", args[0]);
        Assert.Equal("1248", args[1]);
    }

    [Fact]
    public void ASessionBeingReestablished_IsBlamedBeforeTheThroughput()
    {
        var (key, _, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Bad, AgeSeconds: 15, RekeysPerMinute: 4),
                new CheckLeg(CheckLegs.Tunnel, LegState.Bad, BitsPerSecond: 140_000),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.Rekeying, key);
        Assert.Equal(CheckLegs.Handshake, culprit);
    }

    [Fact]
    public void LossPastACleanTunnel_BlamesWhatStandsBehindTheServer()
    {
        var (key, args, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, RttMs: 42, LossPercent: 0),
                new CheckLeg(CheckLegs.Beyond, LegState.Weak, RttMs: 48, LossPercent: 9),
                new CheckLeg(CheckLegs.Tunnel, LegState.Ok, BitsPerSecond: 39_000_000),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.BeyondLoss, key);
        Assert.Equal(CheckLegs.Beyond, culprit);
        Assert.Equal("9", args[0]);
        Assert.Contains("not the channel", CheckPhrase.English(key, args), StringComparison.Ordinal);
    }

    [Fact]
    public void LossOnBothSidesOfTheExit_BlamesTheNearerLeg()
    {
        var (key, _, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Weak, LossPercent: 12),
                new CheckLeg(CheckLegs.Beyond, LegState.Weak, LossPercent: 9),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.ServerLoss, key);
        Assert.Equal(CheckLegs.Peer, culprit);
    }

    [Fact]
    public void ASlowTunnelBehindAHealthyServer_BlamesTheServer()
    {
        var (key, args, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, RttMs: 40, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, RttMs: 42, LossPercent: 0),
                new CheckLeg(CheckLegs.Tunnel, LegState.Bad, BitsPerSecond: 140_000),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.ServerSlow, key);
        Assert.Equal(CheckLegs.Tunnel, culprit);
        Assert.Equal("0.14", args[0]);
    }

    [Fact]
    public void ATunnelFarBehindTheSamePathBesideIt_BlamesTheTunnel()
    {
        var (key, args, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, LossPercent: 0),
                new CheckLeg(CheckLegs.Tunnel, LegState.Ok, BitsPerSecond: 3_000_000),
                new CheckLeg(CheckLegs.Direct, LegState.Ok, BitsPerSecond: 78_000_000),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.TunnelBehindDirect, key);
        Assert.Equal(CheckLegs.Tunnel, culprit);
        Assert.Equal("3", args[0]);
        Assert.Equal("78", args[1]);
    }

    [Fact]
    public void ASourceCrawlingWhileTheTunnelRuns_BlamesTheSource()
    {
        var (key, args, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, LossPercent: 0),
                new CheckLeg(CheckLegs.Tunnel, LegState.Ok, BitsPerSecond: 40_000_000),
                new CheckLeg(CheckLegs.Source, LegState.Bad, BitsPerSecond: 700_000, Note: "iptv.example"),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.SourceBehindTunnel, key);
        Assert.Equal(CheckLegs.Source, culprit);
        Assert.Equal("0.7", args[0]);
        Assert.Equal("40", args[1]);
        Assert.Contains("not the tunnel", CheckPhrase.English(key, args), StringComparison.Ordinal);
    }

    [Fact]
    public void ASourceKeepingUpWithTheTunnel_BlamesNobody()
    {
        var (key, _, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, LossPercent: 0),
                new CheckLeg(CheckLegs.Tunnel, LegState.Ok, BitsPerSecond: 40_000_000),
                new CheckLeg(CheckLegs.Source, LegState.Ok, BitsPerSecond: 22_000_000, Note: "iptv.example"),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.Healthy, key);
        Assert.Equal(string.Empty, culprit);
    }

    [Fact]
    public void ASlowTunnelWithASlowSource_StillBlamesTheTunnel()
    {
        var (key, _, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, LossPercent: 0),
                new CheckLeg(CheckLegs.Tunnel, LegState.Bad, BitsPerSecond: 400_000),
                new CheckLeg(CheckLegs.Source, LegState.Bad, BitsPerSecond: 40_000, Note: "iptv.example"),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.ServerSlow, key);
        Assert.Equal(CheckLegs.Tunnel, culprit);
    }

    [Fact]
    public void AHealthyLadder_BlamesNobody()
    {
        var (key, _, culprit) = ChannelVerdict.Decide(
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1472),
                new CheckLeg(CheckLegs.Handshake, LegState.Ok, AgeSeconds: 30, RekeysPerMinute: 0),
                new CheckLeg(CheckLegs.Peer, LegState.Ok, LossPercent: 0),
                new CheckLeg(CheckLegs.Tunnel, LegState.Ok, BitsPerSecond: 39_000_000),
            ],
            connected: true);

        Assert.Equal(CheckVerdicts.Healthy, key);
        Assert.Equal(string.Empty, culprit);
    }

    [Fact]
    public void UnderARoutingList_TheServersServiceInsideTheTunnel_IsTimed()
    {
        var options = new ChannelProbeOptions("office", Connected: true, TunnelIsDefault: false, TunnelSpeedUrl: "https://10.8.0.1:51820/api/speed/down?bytes=1");

        Assert.True(ChannelProbe.TimesTunnel(options));
    }

    [Fact]
    public void UnderARoutingList_ANeutralService_IsNotTimedAsTheTunnel()
    {
        var options = new ChannelProbeOptions("office", Connected: true, TunnelIsDefault: false);

        Assert.False(ChannelProbe.TimesTunnel(options));
    }

    [Fact]
    public void AFullTunnel_IsTimedAgainstTheNeutralService()
    {
        var options = new ChannelProbeOptions("office", Connected: true, TunnelIsDefault: true);

        Assert.True(ChannelProbe.TimesTunnel(options));
    }

    [Fact]
    public void ThePayload_SurvivesTheTrip()
    {
        var report = new CheckReport(
            1_700_000_000_000,
            "srv",
            [
                new CheckLeg(CheckLegs.Gateway, LegState.Ok, RttMs: 2, JitterMs: 1, LossPercent: 0, MaxPacketBytes: 1472, Note: "192.168.1.1"),
                new CheckLeg(CheckLegs.Tunnel, LegState.Bad, BitsPerSecond: 140_000),
            ],
            CheckVerdicts.ServerSlow,
            ["0.14"],
            CheckLegs.Tunnel);

        var back = CheckReport.Parse(report.ToPayload());

        Assert.Equal(2, back.Legs.Count);
        Assert.Equal(1472, back.Legs[0].MaxPacketBytes);
        Assert.Equal("192.168.1.1", back.Legs[0].Note);
        Assert.Equal(140_000, back.Legs[1].BitsPerSecond);
        Assert.Equal(CheckVerdicts.ServerSlow, back.VerdictKey);
        Assert.Equal(CheckLegs.Tunnel, back.Culprit);
        Assert.Equal("0.14", back.VerdictArgs[0]);
    }

    [Fact]
    public void TheRenderedRun_CarriesTheVerdictInWords()
    {
        var report = new CheckReport(1_700_000_000_000, "srv",
            [new CheckLeg(CheckLegs.Endpoint, LegState.Bad, LossPercent: 20)],
            CheckVerdicts.PathLoss, ["20"], CheckLegs.Endpoint);

        var text = report.Render();

        Assert.Contains("endpoint", text, StringComparison.Ordinal);
        Assert.Contains("loss 20%", text, StringComparison.Ordinal);
        Assert.Contains("the path to the server loses 20%", text, StringComparison.Ordinal);
    }

    [Fact]
    public void AnMtuTheMeasuredPathCarries_EarnsNoAdvice()
    {
        Assert.Null(MtuAdvice.For(1472, 1420));
        Assert.Null(MtuAdvice.For(1472, 0));
        Assert.Null(MtuAdvice.For(0, 1420));
    }

    [Fact]
    public void AnMtuTooLargeForTheMeasuredPath_NamesTheOneToSet()
    {
        var advice = MtuAdvice.For(1280, 1420);

        Assert.NotNull(advice);
        Assert.Equal(1308, advice.PathMtu);
        Assert.Equal(1420, advice.ConfiguredMtu);
        Assert.Equal(1248, advice.PreferredMtu);
        Assert.Contains("set it to 1248", advice.Describe(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheAdvice_SurvivesTheTripAndTheRendering()
    {
        var report = new CheckReport(
            1_700_000_000_000,
            "srv",
            [new CheckLeg(CheckLegs.Endpoint, LegState.Ok, LossPercent: 0, MaxPacketBytes: 1360)],
            CheckVerdicts.Healthy,
            ["39"],
            string.Empty,
            MtuAdvice.For(1360, 1420));

        var back = CheckReport.Parse(report.ToPayload());

        Assert.NotNull(back.Advice);
        Assert.Equal(1360, back.Advice.PayloadBytes);
        Assert.Equal(1328, back.Advice.PreferredMtu);
        Assert.Contains("set it to 1328", report.Render(), StringComparison.Ordinal);
    }
}

/// <summary>
/// The targeted check: why one destination goes where it goes. The application case is the one the support
/// thread keeps hitting - a rule that names the app while the app talks to addresses no rule covers.
/// </summary>
public sealed class TargetCheckTests
{
    private static RoutingList List(
        IReadOnlyList<GeoRule>? rules = null,
        IReadOnlyList<string>? proxy = null,
        IReadOnlyList<GeoDomain>? domains = null,
        IReadOnlyList<string>? block = null,
        IReadOnlyList<GeoDomain>? blockDomains = null,
        IReadOnlyList<string>? apps = null)
    {
        return new RoutingList(1, "main", rules ?? [], proxy ?? [], domains ?? [], apps ?? [], [], [], [], block ?? [], blockDomains ?? []);
    }

    [Fact]
    public void ANameInTheBlockBucket_IsNamedByItsEntry()
    {
        var inspector = new TargetInspector(List(blockDomains: [new GeoDomain(GeoDomainKind.Domain, "ads.example")]), split: true);

        var claim = inspector.ForDomain("track.ads.example");

        Assert.Equal(RoleToken.Block, claim.Role);
        Assert.Equal("ads.example", claim.Rule);
    }

    [Fact]
    public void AnAddressInTheProxyBucket_NamesTheRangeThatCoversIt()
    {
        var inspector = new TargetInspector(List(proxy: ["149.154.160.0/20"]), split: true);

        var claim = inspector.ForAddress(IPAddress.Parse("149.154.167.51"));

        Assert.Equal(RoleToken.Proxy, claim.Role);
        Assert.Equal("149.154.160.0-149.154.175.255", claim.Rule);
    }

    [Fact]
    public async Task AnAddressTheTunnelHoldsBesideItself_IsNotCalledCarried()
    {
        var probes = new TargetProbes(_ => new HeldRoute(RoleToken.Direct, "direct, 0 B, idle 3 s"));

        var report = await new TargetInspector(List(proxy: ["149.154.160.0/20"]), split: true)
            .InspectAsync("149.154.167.51", "srv", probes, CancellationToken.None);

        Assert.Equal(TargetVerdicts.ProxyOffPath, report.VerdictKey);
        Assert.Equal("149.154.160.0-149.154.175.255", report.VerdictArgs[0]);
        Assert.Equal("1", report.VerdictArgs[1]);
    }

    [Fact]
    public async Task AnAppTalkingToBareAddresses_IsToldToAddAGeoRule()
    {
        var list = List(rules: [new GeoRule(GeoRuleKind.App, "pkg=org.telegram.messenger")]);
        var probes = new TargetProbes(AppAddresses: _ => ["149.154.167.51", "91.108.56.130"]);

        var report = await new TargetInspector(list, split: true)
            .InspectAsync("app:pkg=org.telegram.messenger", "srv", probes, CancellationToken.None);

        Assert.Equal(TargetVerdicts.AppBareIp, report.VerdictKey);
        Assert.Equal("2", report.VerdictArgs[1]);
        Assert.Contains(report.Facts, fact => fact.Kind == "app" && fact.State == "listed");
        Assert.Contains("an app rule is reactive", TargetPhrase.English(report.VerdictKey, report.VerdictArgs), StringComparison.Ordinal);
    }

    [Fact]
    public async Task AnApplicationTheListKeepsDirect_IsKeptOutOfTheTunnelByItsRule()
    {
        var list = List(rules: [new GeoRule(GeoRuleKind.App, "path=/opt/bank/bank", RouteRole.Direct)]);
        var probes = new TargetProbes(AppAddresses: _ => ["203.0.113.7"]);

        var report = await new TargetInspector(list, split: false)
            .InspectAsync("app:path=/opt/bank/bank", "srv", probes, CancellationToken.None);

        Assert.Equal(TargetVerdicts.Direct, report.VerdictKey);
        Assert.Equal("app:path=/opt/bank/bank", report.VerdictArgs[0]);
    }

    [Theory]
    [InlineData(true, RouteRole.Direct, TargetVerdicts.Direct)]
    [InlineData(false, RouteRole.Direct, TargetVerdicts.Direct)]
    [InlineData(true, RouteRole.Block, TargetVerdicts.Blocked)]
    [InlineData(false, RouteRole.Block, TargetVerdicts.Blocked)]
    public async Task WindowsChecksHonorApplicationRulesInBothModes(
        bool split,
        RouteRole role,
        string expected)
    {
        const string path = @"path=C:\Tools\sample.exe";
        const string token = "app:" + path;
        var rule = new GeoRule(GeoRuleKind.App, path, role);
        var list = List(rules: [rule]);
        var inspector = CheckService.CreateTargetInspector(list, split);
        var probes = new TargetProbes();
        var report = await inspector.InspectAsync(token, "windows", probes, CancellationToken.None).ConfigureAwait(false);

        Assert.Equal(expected, report.VerdictKey);
        Assert.Equal(token, report.VerdictArgs[0]);
        Assert.Contains(report.Facts, fact => fact.Kind == "app" && fact.State == "listed");
    }

    [Fact]
    public async Task AnApplicationKeptDirectWhereTheModePassesItOver_IsSaidToFollowTheOtherRules()
    {
        var list = List(rules: [new GeoRule(GeoRuleKind.App, "path=/opt/bank/bank", RouteRole.Direct)]);

        var report = await new TargetInspector(list, split: true, directApps: false)
            .InspectAsync("app:path=/opt/bank/bank", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.AppIdle, report.VerdictKey);
        Assert.Equal("app:path=/opt/bank/bank", report.VerdictArgs[0]);
        Assert.Contains(report.Facts, fact => fact.Kind == "app" && fact.State == "idle");
    }

    [Fact]
    public async Task AnAddressAnApplicationTookPastAFullTunnel_IsSaidToLeavePastIt()
    {
        var list = List(rules: [new GeoRule(GeoRuleKind.App, "path=/opt/bank/bank", RouteRole.Direct)]);
        var probes = new TargetProbes(_ => new HeldRoute(RoleToken.Direct, "undecided, 0 B, idle 3 s", ByApp: true));

        var report = await new TargetInspector(list, split: false)
            .InspectAsync("203.0.113.7", "srv", probes, CancellationToken.None);

        Assert.Equal(TargetVerdicts.PassedByApp, report.VerdictKey);
        Assert.Equal("203.0.113.7", report.VerdictArgs[0]);
    }

    [Fact]
    public async Task AnAddressHeldDirectForAnotherReason_KeepsTheAnswerOfTheRules()
    {
        var probes = new TargetProbes(_ => new HeldRoute(RoleToken.Direct, "direct, 0 B, idle 3 s"));

        var report = await new TargetInspector(List(), split: false)
            .InspectAsync("203.0.113.7", "srv", probes, CancellationToken.None);

        Assert.Equal(TargetVerdicts.UnlistedFull, report.VerdictKey);
    }

    [Fact]
    public async Task AnAddressNoRuleCoversInSplit_LeavesThroughThePhysicalPath()
    {
        var report = await new TargetInspector(List(proxy: ["149.154.160.0/20"]), split: true)
            .InspectAsync("8.8.8.8", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.UnlistedSplit, report.VerdictKey);
    }

    [Fact]
    public async Task WithNoListInForce_NothingIsDecidedPerDestination()
    {
        var report = await new TargetInspector(null, split: false)
            .InspectAsync("8.8.8.8", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.NoRules, report.VerdictKey);
    }

    [Fact]
    public async Task AnAppNamedByItsPackageFolder_IsToldTheRuleThatCoversIt()
    {
        var folder = @"dir=%PROGRAMFILES%\WindowsApps\5319275A.WhatsAppDesktop_2.2628.101.0_x64__cv1g1gvanyjgm";
        var list = List(rules: [new GeoRule(GeoRuleKind.App, folder)], apps: [folder]);

        var report = await new TargetInspector(list, split: true, AppScope.Exclusive)
            .InspectAsync("app:pkg=5319275A.WhatsAppDesktop_cv1g1gvanyjgm", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Contains(report.Facts, fact => fact.Kind == "app" && fact.State == "listed");
    }

    [Fact]
    public async Task AnAppOutsideAnExclusiveSplit_IsToldNoRuleReachesIt()
    {
        var list = List(rules: [new GeoRule(GeoRuleKind.App, "pkg=org.telegram.messenger")], apps: ["pkg=org.telegram.messenger"]);

        var report = await new TargetInspector(list, split: true, AppScope.Exclusive)
            .InspectAsync("app:pkg=com.google.android.youtube", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.AppOutside, report.VerdictKey);
        Assert.Equal("1", report.VerdictArgs[1]);
        Assert.Contains(report.Facts, fact => fact.Kind == "mode" && fact.State == "apps");
    }

    [Fact]
    public async Task ACategoryProxiedUnderAnExclusiveSplit_CarriesOnlyTheNamedApps()
    {
        var list = List(
            rules: [new GeoRule(GeoRuleKind.GeoSite, "youtube"), new GeoRule(GeoRuleKind.App, "pkg=org.telegram.messenger")],
            apps: ["pkg=org.telegram.messenger"]);

        var report = await new TargetInspector(list, split: true, AppScope.Exclusive)
            .InspectAsync("geosite:youtube", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.ProxyAppsOnly, report.VerdictKey);
        Assert.Contains("only for the 1 named", TargetPhrase.English(report.VerdictKey, report.VerdictArgs), StringComparison.Ordinal);
    }

    [Fact]
    public async Task ACategoryProxiedWithoutAnAppSplit_KeepsThePlainVerdict()
    {
        var report = await new TargetInspector(List(rules: [new GeoRule(GeoRuleKind.GeoSite, "youtube")]), split: true)
            .InspectAsync("geosite:youtube", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.Proxy, report.VerdictKey);
    }

    [Fact]
    public async Task ABlockedAddress_SaysWhichRuleDropsIt()
    {
        var report = await new TargetInspector(List(block: ["10.0.0.0/8"]), split: true)
            .InspectAsync("10.1.2.3", "srv", new TargetProbes(), CancellationToken.None);

        Assert.Equal(TargetVerdicts.Blocked, report.VerdictKey);
        Assert.Contains("10.0.0.0-10.255.255.255", report.VerdictArgs[0], StringComparison.Ordinal);
    }

    [Fact]
    public void ABlockedNameWithoutAnAddress_NamesTheRuleInsteadOfTheResolver()
    {
        var found = new TargetFindings(CheckTargetKind.Domain, Split: true, RoutingActive: true,
            MatchedRule: "doubleclick.net", Role: RoleToken.Block, Resolved: false);

        var (key, args) = TargetVerdict.Decide(found, "doubleclick.net");

        Assert.Equal(TargetVerdicts.Blocked, key);
        Assert.Equal("doubleclick.net", args[0]);
    }

    // A burst of eight 1000-byte probes, as the channel check counts its silent peer.
    private static TunnelTrace Burst(long handed, long sent, long received) => new(8, 1000, handed, 0, sent, received);

    // A target in the tunnel by rule whose probe nothing accepted, with what the burst after it counted.
    private static TargetFindings Unanswered(TunnelTrace? trace) => new(CheckTargetKind.Address, Split: true, RoutingActive: true,
        MatchedRule: "198.18.10.0-198.18.10.255", Role: RoleToken.Proxy, Addresses: 1, Reachable: false, Trace: trace);

    [Fact]
    public void AProbeTheSystemNeverGaveTheTunnel_IsBlamedOnThisDeviceNotPastTheTunnel()
    {
        var (key, args) = TargetVerdict.Decide(Unanswered(Burst(0, 0, 0)), "198.18.10.10:7777");

        Assert.Equal(TargetVerdicts.UnreachableNotFed, key);
        Assert.Equal(["198.18.10.10:7777", "0", "8"], args);
        var phrase = TargetPhrase.English(key, args);
        Assert.Contains("the system gave the tunnel 0 of 8 probes: the fault is on this device, a filter or a route keeps traffic out of the tunnel", phrase, StringComparison.Ordinal);
        Assert.DoesNotContain("past the tunnel", phrase, StringComparison.Ordinal);
    }

    [Fact]
    public void AProbeTheTunnelTookAndNeverSent_IsBlamedOnThisDevice()
    {
        var (key, args) = TargetVerdict.Decide(Unanswered(Burst(8, 100, 0)), "198.18.10.10");

        Assert.Equal(TargetVerdicts.UnreachableNotSent, key);
        Assert.Equal(["198.18.10.10", "100 B", "7.8 KB"], args);
        Assert.Contains("the fault is on this device, not the server", TargetPhrase.English(key, args), StringComparison.Ordinal);
    }

    [Fact]
    public void AnAnswerThatCameIntoTheTunnelAndNoFurther_IsBlamedOnThisDevice()
    {
        var (key, args) = TargetVerdict.Decide(Unanswered(Burst(8, 8500, 8500)), "198.18.10.10");

        Assert.Equal(TargetVerdicts.UnreachableNotDelivered, key);
        Assert.Equal(["198.18.10.10", "8.3 KB", "8.3 KB"], args);
        Assert.Contains("something drops what the tunnel brings", TargetPhrase.English(key, args), StringComparison.Ordinal);
    }

    [Fact]
    public void AProbeTheTunnelSentWithoutAnAnswer_StaysPastTheTunnel()
    {
        var (key, args) = TargetVerdict.Decide(Unanswered(Burst(8, 8500, 0)), "198.18.10.10");

        Assert.Equal(TargetVerdicts.Unreachable, key);
        Assert.Contains("the fault is past the tunnel", TargetPhrase.English(key, args), StringComparison.Ordinal);
    }

    [Fact]
    public void AProbeNothingCounted_StaysPastTheTunnel()
    {
        var (key, args) = TargetVerdict.Decide(Unanswered(null), "198.18.10.10");

        Assert.Equal(TargetVerdicts.Unreachable, key);
        Assert.Equal(["198.18.10.10"], args);
    }

    [Fact]
    public async Task AProbeNothingAccepted_IsFollowedByACountedBurstToItsAddress()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        listener.Stop();
        var asked = new List<IPAddress>();
        var probes = new TargetProbes(Trace: (address, _) =>
        {
            asked.Add(address);
            return Task.FromResult<TunnelTrace?>(Burst(0, 0, 0));
        });

        var report = await new TargetInspector(List(proxy: ["127.0.0.0/8"]), split: true)
            .InspectAsync($"127.0.0.1:{port}", "srv", probes, CancellationToken.None);

        Assert.Equal(TargetVerdicts.UnreachableNotFed, report.VerdictKey);
        Assert.Equal([IPAddress.Loopback], asked);
        Assert.Contains(report.Facts, fact => fact.Kind == "probe" && fact.State == "bad");
        Assert.Contains(report.Facts, fact => fact.Kind == "burst" && fact.State == TunnelSteps.NotHanded
            && fact.Detail == "the system gave the tunnel 0 of 8 probes");
    }

    [Fact]
    public async Task AProbeThatWasAccepted_SendsNoBurst()
    {
        var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var asked = 0;
        var probes = new TargetProbes(Trace: (_, _) =>
        {
            asked++;
            return Task.FromResult<TunnelTrace?>(null);
        });

        var report = await new TargetInspector(List(proxy: ["127.0.0.0/8"]), split: true)
            .InspectAsync($"127.0.0.1:{port}", "srv", probes, CancellationToken.None);
        listener.Stop();

        Assert.Equal(TargetVerdicts.Proxy, report.VerdictKey);
        Assert.Equal(0, asked);
    }
}
