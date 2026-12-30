using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// A card dialled while the tunnel stands on another configuration: the window takes the tunnel down first, except
/// where the agent moves the tunnel itself and keeps it when the next server is silent.
/// </summary>
public sealed class SwitchUnderTunnelTests
{
    private const string Disconnect = IpcContract.OpSetConnection + " disconnect";
    private const string Connect = IpcContract.OpSetConnection + " connect";
    private const string Select = IpcContract.OpSelectConfig + " office";

    [Fact]
    public async Task WhereTheAgentMovesTheTunnel_TheWindowLeavesItStanding()
    {
        var link = new Recorder();
        var host = Window(link);
        UiPlatform.AgentMovesTunnel = true;
        try
        {
            await host.Home.ConnectConfigCommand.ExecuteAsync(host.Config.Configs.First(row => row.Name == "office"));
        }
        finally
        {
            UiPlatform.AgentMovesTunnel = false;
        }

        Assert.DoesNotContain(Disconnect, link.Sent);
        Assert.Contains(Select, link.Sent);
        Assert.Equal(Connect, link.Sent[^1]);
    }

    [Fact]
    public async Task Elsewhere_TheWindowTakesTheTunnelDownFirst()
    {
        var link = new Recorder();
        var host = Window(link);
        link.Stopped = () => host.Home.Apply(Snapshot(active: false));

        await host.Home.ConnectConfigCommand.ExecuteAsync(host.Config.Configs.First(row => row.Name == "office"));

        Assert.Equal(Disconnect, link.Sent[0]);
        Assert.Contains(Select, link.Sent);
        Assert.Equal(Connect, link.Sent[^1]);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public void HomeRestoresTheSelectedServerAfterReturningFromConfigurations(bool reorder)
    {
        var link = new Recorder();
        var host = Window(link);
        var selected = host.Home.ActiveConfig;
        host.ShowConfigs();
        if (reorder)
        {
            var snapshot = Snapshot(active: true);
            host.Config.Apply(snapshot with { Configs = snapshot.Configs.Reverse().ToArray() });
        }

        host.Home.ActiveConfigChoice = null;
        host.NavHomeCommand.Execute(null);

        Assert.Same(selected, host.Home.ActiveConfig);
        Assert.Equal("home", host.Home.ActiveConfigChoice?.Name);
        Assert.True(host.Home.IsTunnelActive);
        Assert.DoesNotContain(link.Sent, command => command.StartsWith(IpcContract.OpSelectConfig, StringComparison.Ordinal));
        Assert.DoesNotContain(Disconnect, link.Sent);
    }

    [Fact]
    public void ServerChoicesFollowProfileTypeWithoutChangingSelection()
    {
        var link = new Recorder();
        var host = Window(link);
        var options = host.Config.HomeConfigOptions;
        var placeholder = options[0];
        var home = options[1];
        var office = options[2];
        Assert.Null(placeholder.Config);
        Assert.True(placeholder.IsNone);
        Assert.Same(home, host.Home.ActiveConfigChoice);
        Assert.Same(home.Config, host.Home.ActiveConfig);
        var original = Assert.Single(home.Config!.ProfileTags);
        Assert.Equal(ProfileTag.AmneziaWg, original.Profile);

        var snapshot = Snapshot(active: true);
        var changed = snapshot.Configs[0] with { IsXray = true };
        var updated = snapshot with { Configs = [snapshot.Configs[1], changed] };
        host.Config.Apply(updated);
        host.Home.Apply(updated);

        Assert.Same(placeholder, options[0]);
        Assert.Same(office, options[1]);
        Assert.Same(home, options[2]);
        Assert.Same(home, host.Home.ActiveConfigChoice);
        var first = Assert.Single(office.Config!.ProfileTags);
        var second = Assert.Single(home.Config.ProfileTags);
        Assert.Equal(ProfileTag.AmneziaWg, first.Profile);
        Assert.Equal(ProfileTag.Xray, second.Profile);
        Assert.Equal("home", home.Name);
        Assert.DoesNotContain(link.Sent, command => command.StartsWith(IpcContract.OpSelectConfig, StringComparison.Ordinal));
    }

    [Fact]
    public void RebuildingServerRowsRefreshesBothPickers()
    {
        var link = new Recorder();
        var host = Window(link);
        var config = host.Config;
        var previous = config.HomeConfigOptions[1];
        var snapshot = Snapshot(active: true);
        var changed = snapshot.Configs[0] with { IsXray = true };
        var updated = snapshot with { Configs = [changed, snapshot.Configs[1]] };

        config.Configs.Clear();
        config.Apply(updated);
        host.Home.Apply(updated);

        var current = config.HomeConfigOptions[1];
        Assert.NotSame(previous, current);
        Assert.Same(current, host.Home.ActiveConfigChoice);
        Assert.Same(config.Configs[0], current.Config);
        Assert.Same(current.Config, config.ProbeConfigOptions[0].Config);
        var tag = Assert.Single(current.Config!.ProfileTags);
        Assert.Equal(ProfileTag.Xray, tag.Profile);
        Assert.DoesNotContain(link.Sent, command => command.StartsWith(IpcContract.OpSelectConfig, StringComparison.Ordinal));
    }

    // The window of an agent whose tunnel stands on the configuration "home".
    private static MainWindowViewModel Window(Recorder link)
    {
        var host = new MainWindowViewModel(link, new UiPreferences());
        var snapshot = Snapshot(active: true);
        host.Home.SetConnected();
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);
        link.Sent.Clear();
        return host;
    }

    private static StatusSnapshot Snapshot(bool active)
    {
        var configs = new[] { "home", "office" }
            .Select(name => new ConfigEntry(
                name,
                name + ".example:51820",
                false,
                active && name == "home" ? ConnectionStatus.Connected : ConnectionStatus.Disconnected,
                []))
            .ToList();

        return new StatusSnapshot(
            "1",
            active ? "home" : null,
            configs,
            Active: active,
            BoundStatus: active ? ConnectionStatus.Connected : ConnectionStatus.Disconnected,
            SelectedTarget: "home");
    }

    // Keeps the commands of the window and answers each with an ack.
    private sealed class Recorder : IAgentConnection
    {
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

        /// <summary>
        /// The commands sent, each as its operation and arguments.
        /// </summary>
        public List<string> Sent { get; } = [];

        /// <summary>
        /// Called when the window asks the tunnel down.
        /// </summary>
        public Action? Stopped { get; set; }

        public void Start()
        {
        }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            var sent = string.Join(' ', [command.Op, .. command.Args]);
            Sent.Add(sent);
            if (sent == Disconnect)
            {
                Stopped?.Invoke();
            }

            return Task.FromResult(new IpcAck(true, string.Empty));
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);

        public void Dispose()
        {
        }
    }
}
