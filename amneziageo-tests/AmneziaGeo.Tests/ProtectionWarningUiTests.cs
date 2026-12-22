using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ProtectionWarningUiTests
{
    [Theory]
    [InlineData(ProtectionIssue.LaunchDenied)]
    [InlineData(ProtectionIssue.NetworkDenied)]
    [InlineData(ProtectionIssue.GatewayDenied)]
    public void ConfirmedDenialNamesOnlyTheReportedProduct(ProtectionIssue issue)
    {
        var host = Window();
        var blocked = Snapshot(issue);
        Apply(host, blocked);
        var unnamed = host.Home.ProtectionWarningText;
        Assert.True(host.Home.ShowProtectionWarning);
        Assert.NotEmpty(unnamed);
        Assert.DoesNotContain("Main_", unnamed);
        Assert.DoesNotContain("Kaspersky", unnamed);

        var named = blocked with { ProtectionProduct = "Kaspersky" };
        Apply(host, named);
        Assert.Contains("Kaspersky", host.Home.ProtectionWarningText);

        var unknown = blocked with { ProtectionProduct = " " };
        Apply(host, unknown);
        Assert.Equal(unnamed, host.Home.ProtectionWarningText);
    }

    [Theory]
    [InlineData(ProtectionIssue.GatewayOverload)]
    [InlineData(ProtectionIssue.InterferenceSuspected)]
    public void UnconfirmedCauseKeepsConnectionAndDnsStatusWithoutNamingAProduct(ProtectionIssue issue)
    {
        var host = Window();
        var normal = Snapshot(ProtectionIssue.None);
        Apply(host, normal);
        var status = host.Home.AgentStatusText;
        var problem = normal with { ProtectionIssue = issue, ProtectionProduct = "Kaspersky", DnsUnreachable = true };
        Apply(host, problem);
        Assert.Equal(status, host.Home.AgentStatusText);
        Assert.True(host.Home.ShowNamesUnrouted);
        Assert.True(host.Home.ShowProtectionWarning);
        Assert.NotEmpty(host.Home.ProtectionWarningText);
        Assert.DoesNotContain("Main_", host.Home.ProtectionWarningText);
        Assert.DoesNotContain("Kaspersky", host.Home.ProtectionWarningText);

        Apply(host, normal);
        Assert.False(host.Home.ShowProtectionWarning);
        Assert.Empty(host.Home.ProtectionWarningText);
    }

    [Fact]
    public void ProtectionWarningDoesNotRepeatOrBlameTheServerDuringRetries()
    {
        var host = Window();
        var blocked = Snapshot(ProtectionIssue.NetworkDenied) with
        {
            Active = false,
            BoundStatus = ConnectionStatus.Connecting,
            BoundTarget = null,
            RetryAttempt = 3,
            RetryPathTarget = "one",
            RetryPathIssue = DialPathIssue.Server,
        };
        var changes = 0;
        host.Home.PropertyChanged += (_, change) =>
        {
            if (change.PropertyName == nameof(ConnectionViewModel.ProtectionWarningText))
            {
                changes++;
            }
        };

        Apply(host, blocked);
        Apply(host, blocked);
        Assert.True(host.Home.ShowRetry);
        Assert.True(host.Home.ShowProtectionWarning);
        Assert.False(host.Home.ShowRetryPathError);
        Assert.Equal(1, changes);

        var ordinaryRetry = blocked with { ProtectionIssue = ProtectionIssue.None };
        Apply(host, ordinaryRetry);
        Assert.False(host.Home.ShowProtectionWarning);
        Assert.True(host.Home.ShowRetryPathError);
    }

    [Fact]
    public void FailedLaunchShowsOneReasonAndAllowsAnotherAttempt()
    {
        var host = Window();
        var failed = Snapshot(ProtectionIssue.LaunchDenied) with
        {
            Active = false,
            BoundTarget = null,
            BoundStatus = ConnectionStatus.Disconnected,
            ConnectFailed = true,
        };
        Apply(host, failed);
        Assert.True(host.Home.ShowProtectionWarning);
        Assert.False(host.Home.NoticeVisible);
        Assert.True(host.Home.CanToggleConnection);

        var stopped = failed with { ConnectFailed = false };
        Apply(host, stopped);
        Assert.False(host.Home.ShowProtectionWarning);
    }

    [Fact]
    public void SelectionChangeRejectsOldReportsAndResetClearsTheNewWarning()
    {
        var host = Window();
        var old = Snapshot(ProtectionIssue.GatewayDenied);
        Apply(host, old);
        Assert.True(host.Home.ShowProtectionWarning);

        host.Home.ActiveConfig = host.Config.Configs.Single(row => row.Name == "two");
        Assert.False(host.Home.ShowProtectionWarning);
        Apply(host, old);
        Assert.False(host.Home.ShowProtectionWarning);
        var changed = old with { SelectedTarget = "two", BoundTarget = "two" };
        Apply(host, changed);
        Assert.False(host.Home.ShowProtectionWarning);

        var current = changed with { ProtectionTarget = "two" };
        Apply(host, current);
        Assert.True(host.Home.ShowProtectionWarning);
        host.Home.Reset();
        Assert.False(host.Home.ShowProtectionWarning);
    }

    private static MainWindowViewModel Window()
    {
        var link = new NullAgentConnection();
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(link, preferences);
        host.Home.WatchNetwork(false);
        host.Home.Seen(false);
        host.Home.SetConnected();
        return host;
    }

    private static StatusSnapshot Snapshot(ProtectionIssue issue)
    {
        var one = new ConfigEntry("one", "127.0.0.1:51820", false, ConnectionStatus.Disconnected, []);
        var two = new ConfigEntry("two", "[::1]:51820", false, ConnectionStatus.Disconnected, []);
        var configs = new[] { one, two };
        return new StatusSnapshot("test", "one", configs, Active: true, BoundStatus: ConnectionStatus.Connected,
            SelectedTarget: "one", ProtectionIssue: issue, ProtectionTarget: "one");
    }

    private static void Apply(MainWindowViewModel host, StatusSnapshot snapshot)
    {
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);
    }
}
