using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class RetryPathUiTests
{
    [Theory]
    [InlineData(DialPathIssue.Server)]
    [InlineData(DialPathIssue.Proxy)]
    public void WarningStartsAfterThreeFailedAttemptsAndClearsWhenThePathAnswers(DialPathIssue issue)
    {
        var host = Window();
        Apply(host, Snapshot("one", 2, issue));
        Assert.False(host.Home.ShowRetryPathError);

        Apply(host, Snapshot("one", 3, issue));
        Assert.True(host.Home.ShowRetryPathError);
        Assert.Equal(issue, host.Home.RetryPathIssue);
        Assert.NotEmpty(host.Home.RetryPathErrorText);

        Apply(host, Snapshot("one", 3, DialPathIssue.None));
        Assert.False(host.Home.ShowRetryPathError);
        Assert.True(host.Home.ShowRetry);
    }

    [Fact]
    public void SwitchingServerClearsWarningEvenIfTheAgentStillReportsTheOldServer()
    {
        var host = Window();
        var old = Snapshot("one", 3, DialPathIssue.Server);
        Apply(host, old);
        Assert.True(host.Home.ShowRetryPathError);

        host.Home.ActiveConfig = host.Config.Configs.Single(row => row.Name == "two");
        Assert.False(host.Home.ShowRetryPathError);
        Apply(host, old);
        Assert.False(host.Home.ShowRetryPathError);

        Apply(host, Snapshot("two", 0, DialPathIssue.None));
        Apply(host, Snapshot("two", 3, DialPathIssue.Proxy) with { RetryPathTarget = "one" });
        Assert.False(host.Home.ShowRetryPathError);

        Apply(host, Snapshot("two", 3, DialPathIssue.Proxy));
        Assert.True(host.Home.ShowRetryPathError);
        Apply(host, Snapshot("two", 0, DialPathIssue.None) with { BoundStatus = ConnectionStatus.Connected });
        Assert.False(host.Home.ShowRetryPathError);
    }

    [Fact]
    public void FleetRetriesFollowEachServerIndependentlyOfSelection()
    {
        var host = Window();
        var primary = new FleetEntry("one", TunnelRoles.Primary, Wanted: true, RetryPathIssue: DialPathIssue.Server, RetryAttempt: 3);
        var proxy = new FleetEntry("two", TunnelRoles.Reserve, Wanted: true, RetryPathIssue: DialPathIssue.Proxy, RetryAttempt: 4);
        ApplyFleet(host, primary, proxy);

        Assert.True(host.ShowHomeFleet);
        Assert.False(host.Home.ShowRetry);
        Assert.False(host.Home.ShowRetryPathError);
        var cards = host.ConfigFleet!.Standing;
        var directRow = cards.Single(row => row.Name == "one");
        var proxyRow = cards.Single(row => row.Name == "two");
        Assert.Equal(DialPathIssue.Server, directRow.RetryPathIssue);
        Assert.Equal(DialPathIssue.Proxy, proxyRow.RetryPathIssue);
        Assert.NotEmpty(directRow.RetryPathErrorText);
        Assert.NotEqual(directRow.RetryPathErrorText, proxyRow.RetryPathErrorText);
        Assert.NotEqual(directRow.RetryText, proxyRow.RetryText);

        ApplyFleet(host, primary with { RetryPathIssue = DialPathIssue.None }, proxy);
        Assert.True(directRow.ShowRetry);
        Assert.False(directRow.ShowRetryPathError);
        Assert.True(proxyRow.ShowRetryPathError);

        ApplyFleet(host, primary, proxy, connected: true);
        Assert.False(directRow.ShowRetry);
        Assert.False(directRow.ShowRetryPathError);
        Assert.Equal(DialPathIssue.Proxy, proxyRow.RetryPathIssue);
        Assert.False(host.Home.ShowRetryPathError);
    }

    [Fact]
    public void ReturningToOneServerMovesTheWarningBackUnderTheButton()
    {
        var host = Window();
        var primary = new FleetEntry("one", TunnelRoles.Primary, Wanted: true, RetryPathIssue: DialPathIssue.Server, RetryAttempt: 3);
        var proxy = new FleetEntry("two", TunnelRoles.Reserve, Wanted: true, RetryPathIssue: DialPathIssue.Proxy, RetryAttempt: 2);
        ApplyFleet(host, primary, proxy);
        var row = host.ConfigFleet!.Standing.Single(card => card.Name == "two");
        Assert.True(row.ShowRetry);
        Assert.False(row.ShowRetryPathError);

        ApplyFleet(host, primary, proxy with { Wanted = false, RetryAttempt = 4 });
        Assert.False(row.ShowRetry);
        Assert.False(row.ShowRetryPathError);
        Assert.True(host.ShowHomePicker);
        Assert.True(host.Home.ShowRetry);
        Assert.True(host.Home.ShowRetryPathError);
        Assert.Equal(DialPathIssue.Server, host.Home.RetryPathIssue);

        ApplyFleet(host, primary, proxy);
        Assert.False(host.Home.ShowRetry);
        Assert.False(host.Home.ShowRetryPathError);
        Assert.True(host.ConfigFleet.Standing.Single(card => card.Name == "one").ShowRetryPathError);
    }

    private static void ApplyFleet(MainWindowViewModel host, FleetEntry primary, FleetEntry proxy, bool connected = false)
    {
        var snapshot = Snapshot("one", primary.RetryAttempt, primary.RetryPathIssue) with
        {
            MultiServer = true,
            Active = true,
            BoundTarget = "one",
            BoundStatus = connected ? ConnectionStatus.Connected : ConnectionStatus.Connecting,
            Fleet = new FleetSnapshot([primary, proxy], Primary: "one"),
        };
        var configs = snapshot.Configs.Select(row => row with
        {
            Status = connected && row.Name == primary.Name ? ConnectionStatus.Connected : ConnectionStatus.Connecting,
        }).ToArray();
        snapshot = snapshot with { Configs = configs };
        host.MultiServer = true;
        host.Config.Apply(snapshot);
        host.FleetSolo = host.ConfigFleet!.Standing.Count < 2;
        host.HasConfigs = true;
        host.Home.Apply(snapshot);
    }

    private static MainWindowViewModel Window()
    {
        var host = new MainWindowViewModel(new NullAgentConnection(), new UiPreferences(persist: false));
        host.Home.WatchNetwork(false);
        host.Home.Seen(false);
        host.Home.SetConnected();
        return host;
    }

    private static StatusSnapshot Snapshot(string selected, int failures, DialPathIssue issue) => new(
        "test", null,
        [
            new ConfigEntry("one", "127.0.0.1:51820", false, ConnectionStatus.Disconnected, []),
            new ConfigEntry("two", "[::1]:51820", false, ConnectionStatus.Disconnected, []),
        ],
        Active: false, BoundStatus: ConnectionStatus.Connecting, SelectedTarget: selected, RetryAttempt: failures,
        RetryPathIssue: issue, RetryPathTarget: selected);

    private static void Apply(MainWindowViewModel host, StatusSnapshot snapshot)
    {
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);
    }
}
