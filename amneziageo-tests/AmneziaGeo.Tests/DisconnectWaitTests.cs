using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Fleet;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class DisconnectWaitTests
{
    [Fact]
    public async Task ReconnectWaitsForItsMemberWhileASiblingStops()
    {
        var link = new Link();
        var home = Window(link);
        var fleet = new FleetConnectionViewModel(home, link, new UiPreferences());
        var live = Snapshot(ConnectionStatus.Connected, ConnectionStatus.Connected);
        home.Config.Apply(live);
        var target = home.Config.Configs.First(row => row.Name == "main");
        fleet.Apply(live);
        var reconnect = fleet.ReconnectLiveAsync(target);

        fleet.Apply(Snapshot(ConnectionStatus.Connected, ConnectionStatus.Idle));
        Assert.False(reconnect.IsCompleted);
        fleet.Apply(Snapshot(ConnectionStatus.Disconnecting, ConnectionStatus.Idle));
        Assert.False(reconnect.IsCompleted);
        fleet.Apply(Snapshot(ConnectionStatus.Idle, ConnectionStatus.Connected));
        await reconnect;

        Assert.Equal([(FleetOps.Disconnect, "main"), (FleetOps.Connect, "main")], link.Commands
            .Where(command => command.Op is FleetOps.Disconnect or FleetOps.Connect)
            .Select(command => (command.Op, command.Args[0])));
    }

    [Fact]
    public async Task StopUsesSnapshotThatArrivedBeforeTheAcknowledgement()
    {
        var link = new Link();
        var home = Window(link).Home;
        home.Apply(Single(active: true));
        link.OnDisconnect = () => home.Apply(Single(active: false));
        var stopped = await home.StopTunnelAsync();
        Assert.True(stopped);
    }

    [Fact]
    public async Task CancellingReconnectDoesNotStartANewTunnel()
    {
        var link = new Link();
        var home = Window(link).Home;
        home.Apply(Single(active: true));
        var reconnect = home.ReconnectCommand.ExecuteAsync(null);
        home.ReconnectCommand.Cancel();
        await reconnect;

        var operations = link.Commands.Where(command => command.Op == IpcContract.OpSetConnection);
        Assert.Equal("disconnect", Assert.Single(operations).Args[0]);
    }

    [Fact]
    public async Task ResetWaitsForFreshAgentState()
    {
        var link = new Link();
        var home = Window(link).Home;
        home.Apply(Single(active: true));
        var wait = home.WaitForDisconnectAsync("main", fleetMember: false);
        home.Reset();
        Assert.False(wait.IsCompleted);
        home.Apply(Single(active: false));
        var deadline = TimeSpan.FromSeconds(2);
        var stopped = await wait.WaitAsync(deadline);
        Assert.True(stopped);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MissingStopSignalEndsOnCancellationOrDeadline(bool cancel)
    {
        var link = new Link();
        var home = Window(link).Home;
        home.Apply(Snapshot(ConnectionStatus.Disconnecting, ConnectionStatus.Idle));
        using var cts = new CancellationTokenSource();
        var timeout = cancel ? TimeSpan.FromSeconds(15) : TimeSpan.Zero;
        var wait = home.WaitForDisconnectAsync("main", fleetMember: true, cts.Token, timeout);
        if (cancel)
        {
            cts.Cancel();
        }

        var deadline = TimeSpan.FromSeconds(2);
        var stopped = await wait.WaitAsync(deadline);
        Assert.False(stopped);
    }

    private static MainWindowViewModel Window(Link link)
    {
        var prefs = new UiPreferences();
        return new MainWindowViewModel(link, prefs);
    }

    private static StatusSnapshot Single(bool active)
    {
        var status = active ? ConnectionStatus.Connected : ConnectionStatus.Disconnected;
        var name = active ? "main" : null;
        return new StatusSnapshot("1", name, [Entry("main", status)], Active: active, BoundStatus: status, SelectedTarget: "main");
    }

    private static StatusSnapshot Snapshot(string main, string reserve)
    {
        var servers = new FleetSnapshot(
            [new FleetEntry("main", TunnelRoles.Primary, main == ConnectionStatus.Connected),
             new FleetEntry("reserve", TunnelRoles.Reserve, reserve == ConnectionStatus.Connected)]);
        return new StatusSnapshot("1", "main", [Entry("main", main), Entry("reserve", reserve)],
            Active: true, BoundStatus: ConnectionStatus.Connected, SelectedTarget: "main", MultiServer: true, Fleet: servers);
    }

    private static ConfigEntry Entry(string name, string status) => new(name, "vpn.example:51820", false, status, []);

    private sealed class Link : IAgentConnection
    {
        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public List<IpcCommand> Commands { get; } = [];
        public Action? OnDisconnect { get; set; }
        public void Start() { }
        public void Dispose() { }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            Commands.Add(command);
            if (command.Op == IpcContract.OpSetConnection && command.Args[0] == "disconnect")
            {
                OnDisconnect?.Invoke();
            }

            var ack = new IpcAck(true, string.Empty);
            return Task.FromResult(ack);
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);
    }
}
