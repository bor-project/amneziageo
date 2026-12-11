using AmneziaGeo.Ipc;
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
