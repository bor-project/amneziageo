using AmneziaGeo.Cli;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Access from the tunnel is set by "config inbound", so the help names the command and the table of
/// configurations shows the scope each one stands at.
/// </summary>
[Collection("Output")]
public sealed class ConfigCommandsTests : IDisposable
{
    private readonly BufferConsoleSink _console = new();

    /// <summary>
    /// ctor
    /// </summary>
    public ConfigCommandsTests()
    {
        Output.Sink = _console;
        Output.Json = false;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        Output.Sink = new SystemConsoleSink();
        Output.Json = false;
    }

    [Fact]
    public void TheHelp_NamesTheInboundCommand()
    {
        var usage = CliRunner.Usage(new Host());

        Assert.Contains("config inbound <name> off|host|network", usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTable_ShowsTheInboundScopeOfEveryConfiguration()
    {
        var link = new Link([
            new ConfigEntry("shut", "10.9.1.1:51821", false, "idle", []),
            new ConfigEntry("server", "10.9.1.1:51821", false, "idle", [], AllowInbound: true),
            new ConfigEntry("whole", "10.9.1.1:51821", false, "idle", [], AllowInbound: true, InboundNetwork: true),
        ]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["list"]));

        var lines = _console.ToString().Split('\n');
        Assert.Equal("INBOUND", Cells(lines[0])[6]);
        Assert.Equal("off", Cells(lines[1])[6]);
        Assert.Equal("host", Cells(lines[2])[6]);
        Assert.Equal("network", Cells(lines[3])[6]);
    }

    [Fact]
    public void TheHelp_NamesTheRoutingCommand()
    {
        var usage = CliRunner.Usage(new Host());

        Assert.Contains("config routing <name> on|off", usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTable_ShowsTheRoutingOfEveryConfiguration()
    {
        var link = new Link([
            new ConfigEntry("taken", "10.9.1.1:51821", false, "idle", []),
            new ConfigEntry("kept", "10.9.1.1:51821", false, "idle", [], UseRouting: false),
        ]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["list"]));

        var lines = _console.ToString().Split('\n');
        Assert.Equal("ROUTING", Cells(lines[0])[7]);
        Assert.Equal("on", Cells(lines[1])[7]);
        Assert.Equal("off", Cells(lines[2])[7]);
    }

    [Fact]
    public async Task ConfigRouting_ResendsTheStoredTransportWithTheSwitch()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [], UseIpv6: true, AllowInbound: true)]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["routing", "office", "off"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["routing", "office", "maybe"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["routing", "home", "on"]));

        Assert.Equal([IpcContract.OpSetWebSocket], link.Sent);
        Assert.Equal(9, link.Args[0].Length);
        Assert.Equal("on", link.Args[0][3]);
        Assert.Equal("on", link.Args[0][6]);
        Assert.Equal("off", link.Args[0][8]);
    }

    [Fact]
    public async Task ConfigWebsocket_SendsTheFrontOfTheSettings()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["websocket", "office", "on", "--host", "front.example", "--port", "8443"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["websocket", "office", "on", "--port", "70000"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["websocket", "office", "on", "--host", "https://front.example"]));

        Assert.Equal([IpcContract.OpSetWebSocket], link.Sent);
        Assert.Equal(["8443", "front.example", "legacy"], link.Args[0].Skip(9));
    }

    [Fact]
    public async Task ConfigWebsocket_SendsTheSwitchWithTheStoredTransport()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [], UseIpv6: true, Mtu: 1300, WebSocketHost: "wss://own.example:9443/t", WebSocketPort: 9443)]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["websocket", "office", "on"]));
        Assert.Equal([IpcContract.OpSetWebSocket], link.Sent);
        Assert.Equal(["office", "on", "1300", "on"], link.Args[0].Take(4));
        Assert.Equal(["9443", "wss://own.example:9443/t", "legacy"], link.Args[0].Skip(9));
    }

    [Fact]
    public async Task ConfigMtu_SendsASizeOnlyWithTheCustomMode()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [], Mtu: 1420, MtuMode: MtuMode.Custom)]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["mtu", "office", "auto"]));
        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["mtu", "office", "config"]));
        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["mtu", "office", "1380"]));

        Assert.Equal([string.Empty, "auto"], new[] { link.Args[0][2], link.Args[0][4] });
        Assert.Equal([string.Empty, "config"], new[] { link.Args[1][2], link.Args[1][4] });
        Assert.Equal(["1380", "custom"], new[] { link.Args[2][2], link.Args[2][4] });
    }

    [Fact]
    public async Task ConfigMtu_AcceptsARequestedMtuFromOne()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["mtu", "office", "0"]));
        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["mtu", "office", "1"]));

        Assert.Single(link.Sent);
        Assert.Equal("1", link.Args[0][2]);
    }

    [Fact]
    public async Task ConfigWebsocket_WithASize_SendsItAsCustom()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["websocket", "office", "on", "--mtu", "1200"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["websocket", "office", "on", "--mtu", "0"]));

        Assert.Single(link.Sent);
        Assert.Equal(["1200", "custom"], new[] { link.Args[0][2], link.Args[0][4] });
    }

    [Fact]
    public async Task TheTable_ShowsTheFrontTheServerOffers()
    {
        var link = new Link([
            new ConfigEntry("offered", "10.9.1.1:51821", false, "idle", [], WebSocket: true, WebSocketFront: "10.9.1.1:8446"),
            new ConfigEntry("unoffered", "10.9.1.1:51821", false, "idle", [], WebSocket: true),
            new ConfigEntry("plain", "10.9.1.1:51821", false, "idle", []),
        ]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["list"]));

        var lines = _console.ToString().Split('\n');
        Assert.Equal("PROXY", Cells(lines[0])[3]);
        Assert.Equal("10.9.1.1:8446", Cells(lines[1])[3]);
        Assert.Equal("no front", Cells(lines[2])[3]);
        Assert.Equal("-", Cells(lines[3])[3]);
    }

    [Fact]
    public void TheHelp_NamesTheHoldCommandAndNoGuardCommand()
    {
        var usage = CliRunner.Usage(new Host());

        Assert.Contains("config hold <name> on|off", usage, StringComparison.Ordinal);
        Assert.DoesNotContain("config guard", usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task TheTable_ShowsTheHoldOfEveryConfiguration()
    {
        var link = new Link([
            new ConfigEntry("held", "10.9.1.1:51821", false, "idle", []),
            new ConfigEntry("loose", "10.9.1.1:51821", false, "idle", [], HoldTraffic: false),
        ]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["list"]));

        var lines = _console.ToString().Split('\n');
        Assert.Equal(["NAME", "ENDPOINT", "GEO", "PROXY", "DNS", "VPN DNS", "INBOUND", "ROUTING", "SIGNAL", "HOLD", "STATE"], Cells(lines[0]));
        Assert.Equal("on", Cells(lines[1])[9]);
        Assert.Equal("off", Cells(lines[2])[9]);
    }

    [Fact]
    public async Task TheTable_NamesWhoTheNamesThroughTheVpnAreAskedOf()
    {
        var link = new Link([
            new ConfigEntry("plain", "10.9.1.1:51821", false, "idle", [], VpnDnsShown: "10.0.1.1"),
            new ConfigEntry("own", "10.9.1.1:51821", false, "idle", [], VpnDnsMode: VpnDnsMode.Own, VpnDns: "9.9.9.9", VpnDnsShown: "9.9.9.9"),
            new ConfigEntry("net", "10.9.1.1:51821", false, "idle", [], VpnDnsMode: VpnDnsMode.Network, VpnDnsNetwork: true),
            new ConfigEntry("old", "10.9.1.1:51821", false, "idle", []),
        ]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["list"]));

        var lines = _console.ToString().Split('\n');
        Assert.Equal("10.0.1.1", Cells(lines[1])[5]);
        Assert.Equal("9.9.9.9 (own)", Cells(lines[2])[5]);
        Assert.Equal("network", Cells(lines[3])[5]);
        Assert.Equal("-", Cells(lines[4])[5]);
    }

    [Fact]
    public async Task ConfigVpnDns_SendsTheChoiceAndItsServersAlone()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["vpn-dns", "office", "own", "9.9.9.9"]));
        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["vpn-dns", "office", "network"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["vpn-dns", "office", "own"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["vpn-dns", "office", "network", "9.9.9.9"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["vpn-dns", "office", "panel"]));

        Assert.Equal([IpcContract.OpSetConfigVpnDns, IpcContract.OpSetConfigVpnDns], link.Sent);
        Assert.Equal(["office", "own", "9.9.9.9"], link.Args[0]);
        Assert.Equal(["office", "network", ""], link.Args[1]);
    }

    [Fact]
    public async Task ConfigHold_SendsTheSwitchInACommandOfItsOwn()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["hold", "office", "off"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["hold", "office", "maybe"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["hold", "office"]));

        Assert.Equal([IpcContract.OpSetHoldTraffic], link.Sent);
        Assert.Equal(["office", "off"], link.Args[0]);
    }

    [Fact]
    public async Task ConfigGuard_IsNoCommand()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["guard", "office", "on"]));

        Assert.Empty(link.Sent);
    }

    [Fact]
    public void TheStatus_NamesTheHoldInARowOfItsOwn()
    {
        StatusCommands.Print(new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]).Snapshot);

        Assert.Contains("hold traffic", _console.ToString(), StringComparison.Ordinal);
        Assert.DoesNotContain("leak guard", _console.ToString(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheStatus_NamesTheHoldOfTheSelectedConfigurationOrADash()
    {
        StatusCommands.Print(new StatusSnapshot("1.0.0", "loose", [new ConfigEntry("loose", "10.9.1.1:51821", false, "idle", [], HoldTraffic: false)]));
        StatusCommands.Print(new StatusSnapshot("1.0.0", null, [new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]));

        var rows = _console.ToString().Split('\n').Where(line => line.StartsWith("hold traffic", StringComparison.Ordinal)).ToList();
        Assert.Equal(2, rows.Count);
        Assert.EndsWith("off", rows[0].TrimEnd(), StringComparison.Ordinal);
        Assert.EndsWith("-", rows[1].TrimEnd(), StringComparison.Ordinal);
    }

    [Fact]
    public void TheHelp_NamesTheSignalCommand()
    {
        var usage = CliRunner.Usage(new Host());

        Assert.Contains("config signal <name> on|off", usage, StringComparison.Ordinal);
    }

    [Fact]
    public async Task ConfigSignal_SendsTheSwitchInACommandOfItsOwn()
    {
        var link = new Link([new ConfigEntry("office", "10.9.1.1:51821", false, "idle", [])]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["signal", "office", "off"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["signal", "office", "maybe"]));
        Assert.Equal(Exit.Usage, await ConfigCommands.RunAsync(link, ["signal", "office"]));

        Assert.Equal([IpcContract.OpSetSignal], link.Sent);
        Assert.Equal(["office", "off"], link.Args[0]);
    }

    [Fact]
    public async Task TheTable_ShowsWhetherEveryConfigurationTakesTheSignal()
    {
        var link = new Link([
            new ConfigEntry("taking", "10.9.1.1:51821", false, "idle", []),
            new ConfigEntry("deaf", "10.9.1.1:51821", false, "idle", [], AllowSignal: false),
        ]);

        Assert.Equal(Exit.Ok, await ConfigCommands.RunAsync(link, ["list"]));

        var lines = _console.ToString().Split('\n');
        Assert.Equal("SIGNAL", Cells(lines[0])[8]);
        Assert.Equal("on", Cells(lines[1])[8]);
        Assert.Equal("off", Cells(lines[2])[8]);
    }

    [Theory]
    [InlineData("vless://89025c9d-283b-4b79-9c5f-954a9c16e802@node.example:443?security=none")]
    [InlineData("""{"outbounds":[{"protocol":"vless","settings":{"address":"node.example","port":443,"id":"89025c9d-283b-4b79-9c5f-954a9c16e802","encryption":"none"}}]}""")]
    public async Task ConfigImport_PassesXrayProfilesToTheAgent(string profile)
    {
        var link = new Link([]);
        var args = new[] { "import", "test-xray", "--text", profile };
        var result = await ConfigCommands.RunAsync(link, args);

        Assert.Equal(Exit.Ok, result);
        Assert.Equal([IpcContract.OpImportConfig], link.Sent);
        Assert.Equal(["test-xray", profile], link.Args[0]);
    }

    [Theory]
    [InlineData("edit")]
    [InlineData("import")]
    public async Task ConfigStreamStripsByteOrderMark(string operation)
    {
        const string profile = "vless://89025c9d-283b-4b79-9c5f-954a9c16e802@node.example:443?security=none";
        var link = new Link([]);
        var args = new[] { operation, "sample", "--stdin" };
        var original = TextInput.StandardInput;
        var source = "\uFEFF" + profile;
        using var input = new StringReader(source);
        try
        {
            TextInput.StandardInput = input;
            var result = await ConfigCommands.RunAsync(link, args).ConfigureAwait(false);
            Assert.Equal(Exit.Ok, result);
            Assert.Equal(["sample", profile], link.Args[0]);
        }
        finally
        {
            TextInput.StandardInput = original;
        }
    }

    // Splits one printed row into its cells, which stand at least two spaces apart.
    private static string[] Cells(string line) =>
        line.Split("  ", StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);

    // Answers the snapshot it was built with, remembers what was sent and accepts it.
    private sealed class Link(IReadOnlyList<ConfigEntry> configs) : IAgentLink
    {
        /// <summary>
        /// The operations the command sent.
        /// </summary>
        public List<string> Sent { get; } = [];

        /// <summary>
        /// The arguments of each operation sent.
        /// </summary>
        public List<string[]> Args { get; } = [];

        /// <inheritdoc/>
        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        /// <inheritdoc/>
        public StatusSnapshot Snapshot { get; } = new("1.0.0", null, configs);

        /// <inheritdoc/>
        public Task<IpcAck> SendAsync(string op, params string[] args)
        {
            Sent.Add(op);
            Args.Add(args);

            return Task.FromResult(new IpcAck(true, string.Empty));
        }
    }

    // The least a host has to answer for the help text.
    private sealed class Host : ICliHost
    {
        /// <inheritdoc/>
        public string ExeName => "amneziageo";

        /// <inheritdoc/>
        public string ExtraUsage => string.Empty;

        /// <inheritdoc/>
        public TextReader? StandardInput => null;

        /// <inheritdoc/>
        public Task<IAgentLink?> ConnectAsync(TimeSpan commandTimeout, TimeSpan connectWait, CancellationToken ct) =>
            Task.FromResult<IAgentLink?>(null);

        /// <inheritdoc/>
        public string UnreachableHint() => string.Empty;

        /// <inheritdoc/>
        public Task<int>? TryRunLocalAsync(IReadOnlyList<string> args, CancellationToken ct) => null;

        /// <inheritdoc/>
        public Task<int>? TryRunWithAgentAsync(IAgentLink agent, IReadOnlyList<string> args, CancellationToken ct) => null;

        /// <inheritdoc/>
        public IReadOnlyList<DoctorCheck> DoctorChecks(StatusSnapshot snapshot) => [];
    }
}
