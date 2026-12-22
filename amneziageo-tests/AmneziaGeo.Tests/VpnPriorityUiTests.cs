using System.Text.Json;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class VpnPriorityUiTests
{
    private static readonly VpnPriorityEntry First = new("original", "home.example", 51820);
    private static readonly VpnPriorityEntry Second = new("acf4204b97d44db4a0995a96ccc8dd3f:7", "2001:db8::1", 443);
    private static readonly VpnPriorityEntry Third = new("1c9a50ba634d4125a6d14ddedf727aba:8", "third.example", 51821);
    private static readonly ConfigEntry[] Entries = [new("phone", "home.example:51820", false, ConnectionStatus.Disconnected, [])];

    [Fact]
    public async Task ConfigMovesOneNodeByIdAndRendersTheReturnedOrder()
    {
        var link = new Link { Rows = [First, Second, Third] };
        var settings = Open(link);
        Assert.True(settings.HasVpnPriorities);
        Assert.True(settings.VpnPriorities[0].IsPrimary);
        var reserve = settings.VpnPriorities[1];
        Assert.Equal("[2001:db8::1]:443", reserve.Address);
        Assert.Equal([1, 2, 3], reserve.Choices.Select(choice => choice.Slot));
        Assert.DoesNotContain(reserve.Choices, choice => string.IsNullOrEmpty(choice.Text));

        await reserve.SetSlotCommand.ExecuteAsync(2).ConfigureAwait(false);
        Assert.Empty(link.Changes);
        link.Rows = [Second, First, Third];
        await reserve.SetSlotCommand.ExecuteAsync(TunnelRoles.Lead).ConfigureAwait(false);
        Assert.Equal(["phone", Second.Id, "0"], Assert.Single(link.Changes).Args);
        Assert.Equal(reserve.Address, settings.VpnPriorities[0].Address);
        Assert.True(settings.VpnPriorities[0].IsPrimary);
        Assert.False(settings.VpnPriorityFailed);
        await reserve.SetSlotCommand.ExecuteAsync(3).ConfigureAwait(false);
        Assert.Single(link.Changes);
    }

    [Fact]
    public async Task SingleModeMenuCannotEditAFleetOrAnotherProfile()
    {
        var link = new Link { Rows = [First, Second] };
        var settings = Open(link);
        var previous = settings.VpnPriorities[1];
        settings.Apply(new StatusSnapshot("test", null, Entries, MultiServer: true));
        Assert.False(settings.HasVpnPriorities);
        await previous.SetSlotCommand.ExecuteAsync(1).ConfigureAwait(false);
        Assert.Empty(link.Changes);
        settings.Apply(new StatusSnapshot("test", null, Entries, MultiServer: false));
        Assert.True(settings.HasVpnPriorities);
        var reopened = settings.VpnPriorities[1];
        settings.OpenConfig = null;
        Assert.False(settings.HasVpnPriorities);
        await reopened.SetSlotCommand.ExecuteAsync(1).ConfigureAwait(false);
        Assert.Empty(link.Changes);
    }

    [Fact]
    public void OneNodeAndMalformedCatalogsHidePriorities()
    {
        var link = new Link { Rows = [First] };
        var settings = Open(link);
        Assert.False(settings.HasVpnPriorities);
        settings.OpenConfig = null;
        link.Rows = [First, Second with { Host = "https://user:credential@host/path" }];
        settings.OpenConfig = "phone";
        Assert.Empty(settings.VpnPriorities);
        settings.OpenConfig = null;
        link.Rows = [First, Second, Second];
        settings.OpenConfig = "phone";
        Assert.Empty(settings.VpnPriorities);
    }

    [Fact]
    public async Task RejectedMoveReloadsFreshNodesAndDoesNotTriggerMoreReadsForTrafficTicks()
    {
        var link = new Link { Rows = [First, Second, Third], Reject = true };
        var settings = Open(link);
        link.Rows = [First, Third];
        await settings.VpnPriorities[1].SetSlotCommand.ExecuteAsync(1).ConfigureAwait(false);
        Assert.True(settings.VpnPriorityFailed);
        Assert.False(settings.VpnPriorityBusy);
        Assert.Equal(2, settings.VpnPriorities.Count);
        Assert.Equal("third.example:51821", settings.VpnPriorities[1].Address);
        settings.Apply([Entries[0] with { RxBitsPerSecond = 123 }]);
        Assert.Equal(2, link.Reads);
    }

    private static ConfigViewModel Open(Link link)
    {
        var settings = new MainWindowViewModel(link, new UiPreferences(false)).Config;
        settings.Apply(Entries);
        settings.OpenConfig = "phone";
        return settings;
    }

    private sealed class Link : IAgentConnection
    {
        public VpnPriorityEntry[] Rows { get; set; } = [];
        public int Reads { get; private set; }
        public List<IpcCommand> Changes { get; } = [];
        public bool Reject { get; init; }

        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public void Start() { }
        public void Dispose() { }

        public Task<IpcAck> SendCommandAsync(IpcCommand command)
        {
            if (command.Op == IpcContract.OpListVpnNodes)
            {
                Reads++;
            }
            else if (command.Op == IpcContract.OpPrioritizeVpnNode)
            {
                Changes.Add(command);
                if (Reject)
                {
                    return Task.FromResult(new IpcAck(false, "vpn-priority-invalid"));
                }
            }
            else
            {
                return Task.FromResult(new IpcAck(false, string.Empty));
            }

            return Task.FromResult(new IpcAck(true, JsonSerializer.Serialize(Rows, IpcJson.Options)));
        }

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command) => SendCommandAsync(command);
    }
}

public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task VpnPriorityIpcExposesOnlyAddressesAndNodeIdsAndRejectsBadIndexes()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var reserve = Reserve(remote);
        await KeepVpnAsync(owner.Catalog(2, "one") with { Nodes = [reserve.Node] }, reserve.Entry).ConfigureAwait(false);

        var list = await VpnPriorityCommands.ExecuteAsync(_store, new IpcCommand(IpcContract.OpListVpnNodes, ["one"]), ct,
            _ => VpnText).ConfigureAwait(false);
        Assert.True(list.Ok);
        using var payload = JsonDocument.Parse(list.Message);
        Assert.Equal(2, payload.RootElement.GetArrayLength());
        foreach (var row in payload.RootElement.EnumerateArray())
        {
            Assert.Equal(["id", "host", "port"], row.EnumerateObject().Select(field => field.Name));
        }

        var id = payload.RootElement[1].GetProperty("id").GetString()!;
        foreach (var index in new[] { "-1", "2", "0.5" })
        {
            var rejected = await VpnPriorityCommands.ExecuteAsync(_store,
                new IpcCommand(IpcContract.OpPrioritizeVpnNode, ["one", id, index]), ct, _ => VpnText).ConfigureAwait(false);
            Assert.False(rejected.Ok);
        }

        var moved = await VpnPriorityCommands.ExecuteAsync(_store,
            new IpcCommand(IpcContract.OpPrioritizeVpnNode, ["one", id, "0"]), ct, _ => VpnText).ConfigureAwait(false);
        Assert.True(moved.Ok);
        Assert.Equal(id, JsonSerializer.Deserialize<VpnPriorityEntry[]>(moved.Message, IpcJson.Options)![0].Id);
    }
}
