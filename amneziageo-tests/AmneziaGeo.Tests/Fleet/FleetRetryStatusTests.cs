using System.Text.Json;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetRetryStatusTests
{
    [Fact]
    public void EachMemberKeepsItsOwnRetriesAcrossThePipe()
    {
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.Add("primary");
        fleet.Add("direct");
        fleet.Add("proxy");
        var primary = Dial(live, "primary", 0);
        primary.SetConnected(true);
        Dial(live, "direct", 3);
        Dial(live, "proxy", 5, DialPathIssue.Proxy);

        var snapshot = FleetStatusBroker.DescribeRetries(fleet.Describe(["primary", "direct", "proxy"]), live);
        var json = JsonSerializer.Serialize(snapshot, IpcJson.Options);
        var received = JsonSerializer.Deserialize<FleetSnapshot>(json, IpcJson.Options)!.Servers.ToDictionary(row => row.Name);

        Assert.Equal((0, DialPathIssue.None), Retry(received["primary"]));
        Assert.Equal((3, DialPathIssue.Server), Retry(received["direct"]));
        Assert.Equal((5, DialPathIssue.Proxy), Retry(received["proxy"]));
    }

    [Fact]
    public void CountPrecedesTheWarningAndAnAnswerClearsOnlyTheWarning()
    {
        var live = new FleetLive();
        var member = Dial(live, "direct", 2);
        Assert.Equal((2, DialPathIssue.None), Current(live));

        member.NextRetry();
        Assert.Equal((3, DialPathIssue.None), Current(live));
        member.RetryPath!.Failures = 3;
        Assert.Equal((3, DialPathIssue.Server), Current(live));
        member.RetryPath.Issue = DialPathIssue.None;
        Assert.Equal((3, DialPathIssue.None), Current(live));
    }

    [Fact]
    public void StoppedConnectedAndReplacedMembersDropTheWarning()
    {
        var live = new FleetLive();
        var previous = Dial(live, "direct", 4);
        Assert.Equal((0, DialPathIssue.None), Current(live, wanted: false));
        previous.SetConnected(true);
        Assert.Equal((0, DialPathIssue.None), Current(live));

        var next = Dial(live, "direct", 1);
        previous.RetryPath!.Issue = DialPathIssue.Proxy;
        Assert.Equal((1, DialPathIssue.None), Current(live));
        next.SetRunning(false);
        Assert.Equal((0, DialPathIssue.None), Current(live));
    }

    [Fact]
    public void RenamedAndCancelledSessionsCannotReportLateResults()
    {
        var live = new FleetLive();
        var member = Dial(live, "direct", 4);
        member.RetryPath!.Target = "old";
        Assert.Equal((0, DialPathIssue.None), Current(live));
        member.RetryPath.Target = "direct";
        member.Invalidate();
        Assert.Equal((0, DialPathIssue.None), Current(live));
    }

    [Fact]
    public void OlderSnapshotsHaveNoRetries()
    {
        var entry = JsonSerializer.Deserialize<FleetEntry>("""{"name":"old","role":"primary","wanted":true}""", IpcJson.Options);
        Assert.Equal((0, DialPathIssue.None), Retry(entry!));
    }

    private static AgentControl Dial(FleetLive live, string name, int attempts, DialPathIssue issue = DialPathIssue.Server)
    {
        var member = new AgentControl();
        member.SetTarget(name);
        member.SetRunning(true);
        member.RetryPath = new AgentControl.RetryPathStatus(name, member.ChangeToken) { Failures = attempts, Issue = issue };
        for (var index = 0; index < attempts; index++)
        {
            member.NextRetry();
        }

        live.Publish(name, member);
        return member;
    }

    private static (int, DialPathIssue) Current(FleetLive live, bool wanted = true)
    {
        var snapshot = new FleetSnapshot([new FleetEntry("direct", TunnelRoles.Primary, wanted)]);
        return Retry(Assert.Single(FleetStatusBroker.DescribeRetries(snapshot, live).Servers));
    }

    private static (int, DialPathIssue) Retry(FleetEntry entry) => (entry.RetryAttempt, entry.RetryPathIssue);
}
