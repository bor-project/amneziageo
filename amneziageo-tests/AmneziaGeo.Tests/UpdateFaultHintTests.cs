using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class UpdateFaultHintTests
{
    private const string Installed = "https://updates.example.org/update.json";
    private const string Alternate = "https://home.example.org/updates/";
    private const string Failing = "https://work.example.org/updates/";

    [Fact]
    public void TheWarningOnlyFollowsTheReportedCheckResult()
    {
        var shell = Window(new Recording(), Snapshot(error: string.Empty, since: 0));
        Assert.False(shell.Home.ShowUpdateFault);

        shell.Home.Apply(Snapshot(error: IpcMessage.Key("Agent_UpdateSourcesUnavailable")));
        Assert.True(shell.Home.ShowUpdateFault);
        Assert.Equal(Loc.Instance.Get("Agent_UpdateSourcesUnavailable"), shell.Home.UpdateFaultText);

        shell.Home.Apply(Snapshot(error: string.Empty, since: 0));
        Assert.False(shell.Home.ShowUpdateFault);
    }

    [Fact]
    public void TheMuteSurvivesRestartAndRepeatedBackgroundFailures()
    {
        var folder = Directory.CreateTempSubdirectory("ag-update-fault-");
        try
        {
            var connection = new Recording();
            var shell = Window(connection, Snapshot(), new UiPreferences(true, folder.FullName));
            shell.Home.MuteUpdateFaultCommand.Execute(null);

            Assert.False(shell.Home.ShowUpdateFault);
            Assert.DoesNotContain(connection.Sent, command => command.Op is IpcContract.OpSetSetting or IpcContract.OpCheckUpdate);

            var reopened = Window(connection, Snapshot(since: 456), UiPreferences.Load(folder.FullName));
            Assert.False(reopened.Home.ShowUpdateFault);

            reopened.Home.Apply(Snapshot(error: string.Empty, since: 0));
            reopened.Home.Apply(Snapshot(since: 789));

            Assert.False(reopened.Home.ShowUpdateFault);
        }
        finally
        {
            folder.Delete(recursive: true);
        }
    }

    [Fact]
    public void SwitchingSourcesClearsTheMuteWhenReturningToThePreviousSource()
    {
        var snapshot = Snapshot();
        var shell = Window(new Recording(), snapshot);
        shell.Home.MuteUpdateFaultCommand.Execute(null);

        shell.Home.Apply(Snapshot(Alternate, error: string.Empty, since: 0));
        Assert.False(shell.Home.ShowUpdateFault);

        shell.Home.Apply(snapshot);
        Assert.True(shell.Home.ShowUpdateFault);
    }

    [Fact]
    public async Task AManualCheckClearsTheMuteWhenTheSameFailureReturns()
    {
        var snapshot = Snapshot();
        var connection = new Recording();
        var shell = Window(connection, snapshot);
        shell.Home.MuteUpdateFaultCommand.Execute(null);
        Assert.False(shell.Home.ShowUpdateFault);
        Assert.True(shell.Home.RetryUpdateCommand.CanExecute(null));
        connection.Reply = _ =>
        {
            shell.Home.Apply(snapshot);
            return new IpcAck(false, IpcMessage.Key("Agent_UpdateServerUnavailable"));
        };

        await shell.Home.RetryUpdateCommand.ExecuteAsync(null);

        var check = Assert.Single(connection.Sent, command => command.Op == IpcContract.OpCheckUpdate);
        Assert.Empty(check.Args);
        Assert.True(shell.Home.ShowUpdateFault);
    }

    [Fact]
    public void AllSourcesOpensTheConnectionsSettings()
    {
        var shell = Window(new Recording(), Snapshot());

        shell.Home.OpenUpdateSourcesCommand.Execute(null);

        Assert.Equal("settings", shell.Nav);
        Assert.True(shell.IsSettingsConnections);
        Assert.True(shell.SettingsDetailOpen);
    }

    private static MainWindowViewModel Window(Recording connection, StatusSnapshot snapshot, UiPreferences? prefs = null)
    {
        prefs ??= new UiPreferences(persist: false);
        prefs.AcceptedTerms = LegalTexts.Version;
        var shell = new MainWindowViewModel(connection, prefs);
        shell.Home.Apply(snapshot);
        shell.General.Apply(snapshot);
        return shell;
    }

    private static StatusSnapshot Snapshot(string current = Failing, string error = "Update source unavailable", long since = 123) =>
        new("1.11.4.0", null, [])
        {
            UpdateSources =
            [
                new UpdateSourceEntry(UpdateSources.OriginKey, "updates.example.org", string.Empty, false, Installed),
                new UpdateSourceEntry(Alternate, "home.example.org", "1", false, Alternate),
                new UpdateSourceEntry(Failing, "work.example.org", "2", true, Failing),
            ],
            UpdateUrl = Failing + "update.json",
            UpdateSource = current,
            UpdateSourceError = error,
            UpdateSourceErrorSince = since,
        };

    private sealed class Recording : IAgentConnection
    {
        public List<IpcCommand> Sent { get; } = [];

        public Func<IpcCommand, IpcAck> Reply { get; set; } = _ => new IpcAck(true, string.Empty);

        public event Action? Connected
        {
            add { }
            remove { }
        }

        public event Action? Disconnected
        {
            add { }
            remove { }
        }

        public event Action<StatusSnapshot>? SnapshotReceived
        {
            add { }
            remove { }
        }

        public void Start()
        {
        }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            Sent.Add(command);
            return Task.FromResult(Reply(command));
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public void Dispose()
        {
        }
    }
}
