using System.Text.Json;
using AmneziaGeo.Cli;
using AmneziaGeo.Cli.Fleet;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

/// <summary>
/// The console of the mode answers only for the mode: with it off the shared commands stay the shared ones,
/// and with it on the set is printed and moved by name.
/// </summary>
[Collection("Output")]
public sealed class FleetCommandsTests : IDisposable
{
    private readonly BufferConsoleSink _console = new();

    /// <summary>
    /// ctor
    /// </summary>
    public FleetCommandsTests()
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
    public void TheSharedCommandsStayTheSharedOnesWhileTheModeIsOff()
    {
        var snapshot = Snapshot(fleet: null, multiServer: false);

        Assert.False(FleetCommands.Claims(snapshot, ["status"]));
        Assert.False(FleetCommands.Claims(snapshot, ["down", "bravo"]));
        Assert.False(FleetCommands.Claims(snapshot, []));
        Assert.True(FleetCommands.Claims(snapshot, ["fleet", "status"]));
    }

    [Fact]
    public void WithTheSetUpTheStatusAndOneNamedServerBelongToTheMode()
    {
        var snapshot = Snapshot(Set());

        Assert.True(FleetCommands.Claims(snapshot, ["status"]));
        Assert.True(FleetCommands.Claims(snapshot, ["down", "bravo"]));
        Assert.False(FleetCommands.Claims(snapshot, ["down"]));
        Assert.False(FleetCommands.Claims(snapshot, ["up", "bravo"]));
    }

    [Fact]
    public async Task TheModeSaysSoWhileItIsOff()
    {
        var link = new Link(Snapshot(fleet: null, multiServer: false));

        Assert.Equal(Exit.Failed, await FleetCommands.RunAsync(link, ["fleet", "status"]));
        Assert.Empty(link.Sent);
        Assert.Contains("multi-server on", _console.ToString(), StringComparison.Ordinal);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task BeforeFirstConnectStatusShowsOnlyThisUsersTunnels(bool json)
    {
        Output.Json = json;
        var snapshot = Snapshot(fleet: null);
        var link = new Link(snapshot);

        var result = await FleetCommands.RunAsync(link, ["fleet", "status"]).ConfigureAwait(false);

        Assert.Equal(Exit.Ok, result);
        Assert.Empty(link.Sent);
        var text = _console.ToString();
        if (json)
        {
            using var document = JsonDocument.Parse(text);
            var servers = document.RootElement.GetProperty("servers").EnumerateArray();
            Assert.Empty(servers);
        }
        else
        {
            Assert.Contains("no active tunnels for this user", text, StringComparison.Ordinal);
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task FirstConnectAsksTheAgentEvenBeforeTheFleetHasAnOwner(bool takeover)
    {
        var snapshot = Snapshot(fleet: null);
        var link = new Link(snapshot);
        var command = takeover ? new[] { "fleet", "up", "alpha", "--takeover" } : new[] { "fleet", "up", "alpha" };

        var result = await FleetCommands.RunAsync(link, command).ConfigureAwait(false);

        Assert.Equal(Exit.Ok, result);
        var sent = Assert.Single(link.Sent);
        var expected = takeover ? new[] { FleetOps.Connect, "alpha", "takeover" } : new[] { FleetOps.Connect, "alpha" };
        Assert.Equal(expected, sent);
    }

    [Theory]
    [InlineData(false, Exit.Failed, "up", "alpha")]
    [InlineData(true, Exit.Failed, "down", "alpha")]
    [InlineData(true, Exit.Failed, "primary", "alpha")]
    [InlineData(true, Exit.Usage, "up")]
    [InlineData(true, Exit.Usage, "up", "alpha", "--takeover=false")]
    public async Task MissingFleetDoesNotEnableOtherChangesOrSkipValidation(
        bool multiServer,
        int expected,
        params string[] args)
    {
        var snapshot = Snapshot(null, multiServer);
        var link = new Link(snapshot);

        var result = await FleetCommands.RunAsync(link, ["fleet", .. args]).ConfigureAwait(false);

        Assert.Equal(expected, result);
        Assert.Empty(link.Sent);
    }

    [Theory]
    [InlineData("bravo")]
    [InlineData("takeover")]
    [InlineData("TAKEOVER")]
    public async Task AnotherUsersActiveFleetRequiresExplicitConfirmation(string name)
    {
        var snapshot = Snapshot(fleet: null);
        var link = new Link(snapshot);
        link.Fleet.SetOrder(["alpha"]);
        link.Fleet.Add("alpha");

        var refused = await FleetCommands.RunAsync(link, ["fleet", "up", name]).ConfigureAwait(false);

        Assert.Equal(Exit.Failed, refused);
        var sent = Assert.Single(link.Sent);
        Assert.Equal([FleetOps.Connect, name], sent);
        var message = IpcMessage.Key("Agent_TunnelOwnedByOther");
        var expected = AckText.Localize(message);
        var printed = _console.ToString();
        Assert.Contains(expected, printed, StringComparison.Ordinal);

        var confirmed = await FleetCommands.RunAsync(link, ["fleet", "up", name, "--takeover"]).ConfigureAwait(false);

        Assert.Equal(Exit.Ok, confirmed);
        Assert.Equal([FleetOps.Connect, name, "takeover"], link.Sent[^1]);
    }

    [Fact]
    public async Task SameNamedTunnelMustFinishStoppingBeforeTheNewOwnerConnects()
    {
        var ct = TestContext.Current.CancellationToken;
        var budget = TimeSpan.FromSeconds(5);
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var prior = new AgentControl();
        fleet.SetOrder(["same"]);
        fleet.Add("same");
        live.Publish("same", prior, TunnelDuties.Sole);

        var denied = await FleetStatusBroker.WaitForPreviousOwnerAsync(fleet, live, false, budget, ct).ConfigureAwait(false);
        Assert.False(denied);
        Assert.Equal(["same"], fleet.Wanted);

        var waiting = FleetStatusBroker.WaitForPreviousOwnerAsync(fleet, live, true, budget, ct);
        var revision = fleet.Changes().Revision;
        Assert.False(waiting.IsCompleted);
        Assert.Empty(fleet.Wanted);
        Assert.True(fleet.HoldingWithdrawal);

        live.Drop("same");
        live.Turned(revision);
        var ready = await waiting.ConfigureAwait(false);
        Assert.True(ready);
        var next = FleetState.Empty with { Order = ["same"], Primary = "same", Desired = ["same"] };
        fleet.Restore(next, requested: true);
        var stale = live.Of("same");
        Assert.Null(stale);
        Assert.True(fleet.Moved);
        Assert.Equal("same", fleet.Carrier);
    }

    [Fact]
    public async Task AnUnconfirmedStopDoesNotReleaseTheExistingHold()
    {
        var ct = TestContext.Current.CancellationToken;
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var prior = new AgentControl();
        fleet.Add("same");
        live.Publish("same", prior, TunnelDuties.Sole);
        var budget = TimeSpan.Zero;

        var ready = await FleetStatusBroker.WaitForPreviousOwnerAsync(fleet, live, true, budget, ct).ConfigureAwait(false);

        Assert.False(ready);
        Assert.True(fleet.HoldingWithdrawal);
        var existing = live.Of("same");
        Assert.Same(prior, existing);
    }

    [Fact]
    public void WithdrawalRetainsOwnershipUntilTheUserDisconnects()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var guarded = new HashSet<string> { "alpha" };
        fleet.SetOrder(["alpha"]);
        fleet.Add("alpha");
        fleet.Withdraw(["alpha"], [], guarded);
        Assert.True(fleet.HoldingWithdrawal);

        var own = FleetStatusBroker.ConnectRefusal(fleet, true, ["bravo"]);
        var other = FleetStatusBroker.ConnectRefusal(fleet, false, ["bravo"]);
        var invalid = FleetStatusBroker.ConnectRefusal(fleet, false, ["bravo", "extra", "takeover"]);
        var confirmed = FleetStatusBroker.ConnectRefusal(fleet, false, ["connect", "takeover"]);

        Assert.Null(own);
        Assert.NotNull(other);
        Assert.NotNull(invalid);
        Assert.Null(confirmed);

        fleet.TakeAllDown();
        var released = FleetStatusBroker.ConnectRefusal(fleet, false, ["bravo"]);
        Assert.Null(released);
    }

    [Fact]
    public async Task TheSetIsPrintedWithItsRolesAndItsAddressedRules()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Ok, await FleetCommands.RunAsync(link, ["fleet", "status"]));

        var printed = _console.ToString();
        Assert.Contains("alpha", printed, StringComparison.Ordinal);
        Assert.Contains("bravo", printed, StringComparison.Ordinal);
        Assert.Contains("resolver", printed, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("main", printed, StringComparison.Ordinal);
        Assert.Contains("geosite:youtube", printed, StringComparison.Ordinal);
    }

    [Fact]
    public async Task OneServerIsTakenOutOfTheSetByName()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Ok, await FleetCommands.RunAsync(link, ["down", "bravo"]));

        Assert.Equal(new[] { FleetOps.Disconnect, "bravo" }, link.Sent[0]);
    }

    [Fact]
    public async Task ARuleIsAddressedByItsTokenAlone()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Ok, await FleetCommands.RunAsync(link, ["fleet", "target", "main", "proxy|geosite:youtube", "bravo"]));

        Assert.Equal(new[] { FleetOps.SetTarget, "6", "geosite:youtube", "bravo", "auto" }, link.Sent[^1]);
    }

    [Fact]
    public async Task NamingNeitherEndLeavesTheRuleToTheMachine()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Ok, await FleetCommands.RunAsync(link, ["fleet", "target", "6", "geosite:youtube"]));

        Assert.Equal(new[] { FleetOps.SetTarget, "6", "geosite:youtube", "auto", "auto" }, link.Sent[^1]);
    }

    [Fact]
    public async Task ARuleEveryTunnelReadsAlikeRidesNone()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Usage, await FleetCommands.RunAsync(link, ["fleet", "target", "main", "domain:printer.local", "bravo"]));

        Assert.DoesNotContain(link.Sent, sent => sent[0] == FleetOps.SetTarget);
    }

    [Fact]
    public async Task ARuleTheListDoesNotHoldIsRefused()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Usage, await FleetCommands.RunAsync(link, ["fleet", "target", "main", "geosite:github", "bravo"]));

        Assert.DoesNotContain(link.Sent, sent => sent[0] == FleetOps.SetTarget);
    }

    [Fact]
    public async Task AListNoKeyFinds_IsRefusedInOneLine()
    {
        var link = new Link(Snapshot(Set()));

        Assert.Equal(Exit.Usage, await FleetCommands.RunAsync(link, ["fleet", "target", "nowhere", "geosite:youtube"]));

        Assert.Equal("routing list 'nowhere' not found", Assert.Single(_console.ToString().Split('\n', StringSplitOptions.RemoveEmptyEntries)));
        Assert.DoesNotContain(link.Sent, sent => sent[0] == FleetOps.SetTarget);
    }

    private static FleetSnapshot Set()
    {
        return new FleetSnapshot(
            [
                new FleetEntry("alpha", TunnelRoles.Primary, true, true, true),
                new FleetEntry("bravo", TunnelRoles.Reserve, true),
            ],
            "alpha",
            "alpha",
            new Dictionary<string, string>(StringComparer.Ordinal) { [FleetTargets.Key(6, "geosite:youtube")] = "bravo,auto" });
    }

    private static StatusSnapshot Snapshot(FleetSnapshot? fleet, bool multiServer = true)
    {
        return new StatusSnapshot(
            "1.0.0",
            null,
            [],
            [new RoutingListEntry(6, "main", 2, 0, 0)],
            MultiServer: multiServer,
            Fleet: fleet);
    }

    // Answers one snapshot, hands back the rules of the list and writes down what was sent.
    private sealed class Link : IAgentLink
    {
        /// <summary>
        /// ctor
        /// </summary>
        public Link(StatusSnapshot snapshot)
        {
            Snapshot = snapshot;
            var live = new FleetLive();
            Fleet = new FleetControl(live);
        }

        public FleetControl Fleet { get; }

        /// <inheritdoc/>
        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        /// <summary>
        /// Every command sent, the operation first.
        /// </summary>
        public List<string[]> Sent { get; } = [];

        /// <inheritdoc/>
        public StatusSnapshot Snapshot { get; }

        /// <inheritdoc/>
        public Task<IpcAck> SendAsync(string op, params string[] args)
        {
            Sent.Add([op, .. args]);
            if (op == FleetOps.Connect)
            {
                var ownsSet = Snapshot.Fleet is not null;
                var refusal = FleetStatusBroker.ConnectRefusal(Fleet, ownsSet, args);
                if (refusal is not null)
                {
                    return Task.FromResult(refusal);
                }
            }

            var message = op == IpcContract.OpGetRoutingList
                ? "proxy|geosite:youtube\ndirect|domain:printer.local"
                : string.Empty;
            var response = new IpcAck(true, message);
            return Task.FromResult(response);
        }
    }
}
