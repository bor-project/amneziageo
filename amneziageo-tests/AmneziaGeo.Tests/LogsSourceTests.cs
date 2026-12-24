using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The resolver log is a source of the viewer beside the agent log, read from the level the agent records at.
/// </summary>
public sealed class LogsSourceTests
{
    [Fact]
    public void TheResolverLog_StandsBesideTheAgentLog()
    {
        var logs = Logs(new Recorder());

        Assert.Equal(["ageo", "dns", "routes", LogsViewModel.LiveType, LogsViewModel.ConfigType], logs.LogTypes);
    }

    [Fact]
    public void TheResolverLog_CarriesTheLevelBesideIt()
    {
        var logs = Logs(new Recorder());

        logs.SelectedLogType = "dns";

        Assert.True(logs.HasSideChoice);
        Assert.True(logs.IsStoredLog);
        Assert.False(logs.IsRouteLog);
    }

    [Theory]
    [InlineData("ageo", "warning")]
    [InlineData("dns", "warning")]
    [InlineData("routes", "")]
    public void AStoredLog_IsReadFromTheLevelItCarries(string type, string level)
    {
        var agent = new Recorder();
        var logs = Logs(agent);
        logs.SetActive(true);
        logs.CaptureLevel = "warning";
        logs.SelectedLogType = LogsViewModel.ConfigType;

        logs.SelectedLogType = type;

        var read = agent.Sent.Last(command => command.Op == IpcContract.OpReadLog);
        logs.SetActive(false);

        Assert.Equal(type, read.Args[0]);
        Assert.Equal(level, read.Args[3]);
    }

    [Fact]
    public async Task UiStall_UsesThePlatformLogger()
    {
        using var agent = new StallRecorder();
        var prefs = new UiPreferences(false);
        var window = new MainWindowViewModel(agent, prefs);
        const string message = "window: the interface was busy for 450 ms after a tap on home";

        await window.LogUiStallAsync(message).ConfigureAwait(false);

        Assert.Equal(message, agent.Stall);
        Assert.DoesNotContain(agent.Sent, command => command.Op == IpcContract.OpLogClient);
    }

    [Fact]
    public async Task UiStall_UsesTheExistingCommandByDefault()
    {
        using var agent = new Recorder();
        var prefs = new UiPreferences(false);
        var window = new MainWindowViewModel(agent, prefs);
        const string message = "window: the interface was busy for 300 ms after a tap on home";

        await window.LogUiStallAsync(message).ConfigureAwait(false);

        var command = Assert.Single(agent.Sent, item => item.Op == IpcContract.OpLogClient);
        Assert.Equal([message], command.Args);
    }

    private sealed class StallRecorder : Recorder, IAgentConnection
    {
        public string? Stall { get; private set; }

        public Task LogUiStallAsync(string message)
        {
            Stall = message;
            return Task.CompletedTask;
        }
    }

    private static LogsViewModel Logs(Recorder agent)
    {
        var prefs = new UiPreferences();
        return new LogsViewModel(new MainWindowViewModel(agent, prefs), agent, prefs);
    }

    // Remembers every command and answers it with nothing.
    private class Recorder : IAgentConnection
    {
        /// <summary>
        /// The commands the viewer sent.
        /// </summary>
        public List<IpcCommand> Sent { get; } = [];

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
            return Task.FromResult(new IpcAck(true, string.Empty));
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public void Dispose()
        {
        }
    }
}
