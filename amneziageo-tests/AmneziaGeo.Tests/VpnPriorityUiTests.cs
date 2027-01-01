using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Ui.Fleet;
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
    public async Task CardMovesOneNodeByIdAndRendersTheReturnedPriority()
    {
        using var link = new Link { Rows = [First, Second, Third] };
        var settings = Open(link);
        var group = settings.Configs[0].Linked;
        Assert.True(group.Available);
        Assert.True(group.Rows[0].IsPrimary);
        var reserve = group.Rows[1];
        Assert.Equal("[2001:db8::1]:443", reserve.Address);
        var slots = reserve.Choices.Select(choice => choice.Slot);
        Assert.Equal([1, 2, 3], slots);
        Assert.DoesNotContain(reserve.Choices, choice => string.IsNullOrEmpty(choice.Text));

        await reserve.SetSlotCommand.ExecuteAsync(2).ConfigureAwait(false);
        Assert.Empty(link.Changes);
        link.Rows = [Second, First, Third];
        await reserve.SetSlotCommand.ExecuteAsync(TunnelRoles.Lead).ConfigureAwait(false);
        var change = Assert.Single(link.Changes);
        Assert.Equal(["phone", Second.Id, "0"], change.Args);
        Assert.Same(reserve, group.Rows[0]);
        Assert.True(reserve.IsPrimary);
        Assert.False(group.HasError);
    }

    [Fact]
    public async Task RemovedCardAndOldNodeCannotIssueCommands()
    {
        using var link = new Link { Rows = [First, Second] };
        var config = Open(link);
        var group = config.Configs[0].Linked;
        var previous = group.Rows[1];
        link.Rows = [First, Third];
        group.Refresh();
        await previous.SetSlotCommand.ExecuteAsync(1).ConfigureAwait(false);
        await previous.ConnectCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Empty(link.Changes);
        var next = group.Rows[1];
        var empty = Array.Empty<ConfigEntry>();
        config.Apply(empty);
        await next.ConnectCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Empty(link.Changes);
    }

    [Fact]
    public void OneNodeAndMalformedCatalogsHidePriorities()
    {
        using var link = new Link { Rows = [First] };
        var config = Open(link);
        var group = config.Configs[0].Linked;
        Assert.False(group.Available);
        link.Rows = [First, Second with { Host = "https://user:credential@host/path" }];
        group.Refresh();
        Assert.Empty(group.Rows);
        link.Rows = [First, Second, Second];
        group.Refresh();
        Assert.Empty(group.Rows);
    }

    [Fact]
    public async Task RejectedMoveReloadsFreshNodesAndDoesNotTriggerMoreReadsForTrafficTicks()
    {
        using var link = new Link { Rows = [First, Second, Third], Reject = true };
        var settings = Open(link);
        var group = settings.Configs[0].Linked;
        link.Rows = [First, Third];
        await group.Rows[1].SetSlotCommand.ExecuteAsync(1).ConfigureAwait(false);
        Assert.True(group.HasError);
        Assert.False(group.Busy);
        Assert.Equal(2, group.Rows.Count);
        Assert.Equal("third.example:51821", group.Rows[1].Address);
        var tick = Entries[0] with { RxBitsPerSecond = 123 };
        settings.Apply([tick]);
        Assert.Equal(2, link.Reads);
    }

    [Fact]
    public void ReissuedNodeReturnsToTheOpenCardWithoutSwitchingOrReadingOnTraffic()
    {
        using var link = new Link { Rows = [First, Second, Third] };
        var settings = Open(link);
        var connected = Entries[0] with { Status = ConnectionStatus.Connected, ServerOurs = true, ActiveVpnNode = First };
        var other = Entries[0] with { Name = "other" };
        settings.Apply([connected, other]);
        settings.Configs[1].Linked.EnsureLoaded();
        var group = settings.Configs[0].Linked;
        group.Expanded = true;
        var retained = group.Rows[2];
        var removed = group.Rows[1];
        var leaving = new List<VpnPriorityRow>();
        group.Removing += row =>
        {
            Assert.Contains(row, group.Rows);
            leaving.Add(row);
        };
        var reads = link.Reads;
        link.Rows = [First, Third];
        settings.RefreshVpnPriorities(connected.Name);
        Assert.Equal(2, group.Rows.Count);
        Assert.Same(retained, group.Rows[1]);
        Assert.Equal([removed], leaving);
        Assert.Equal(3, settings.Configs[1].Linked.Rows.Count);

        link.Rows = [First, Second, Third];
        settings.RefreshVpnPriorities(connected.Name);
        Assert.True(group.Expanded);
        Assert.True(group.Rows[0].IsActive);
        Assert.Equal(Second, group.Rows[1].Node);
        Assert.True(group.Rows[1].CanConnect);
        Assert.Same(retained, group.Rows[2]);
        for (var tick = 1; tick <= 20; tick++)
        {
            var sample = connected with { RxBitsPerSecond = tick };
            settings.Apply([sample, other]);
        }

        Assert.Equal(reads + 2, link.Reads);
        Assert.Empty(link.Changes);
    }

    [Fact]
    public void DesktopSnapshotsRefreshOnlyTheChangedCatalogAndKeepTheActiveRow()
    {
        using var link = new Link { Rows = [First, Second, Third] };
        var settings = Open(link);
        var entry = Entries[0] with { Status = ConnectionStatus.Connected, ActiveVpnNode = First };
        var other = entry with { Name = "other" };
        settings.Apply([entry, other]);
        var group = settings.Configs[0].Linked;
        group.Expanded = true;
        var active = group.Rows[0];
        var reads = link.Reads;

        link.Rows = [First, Third];
        var removed = entry with { VpnCatalogVersion = 1 };
        settings.Apply([removed, other]);
        Assert.Equal(2, group.Rows.Count);
        Assert.Equal(3, settings.Configs[1].Linked.Rows.Count);

        link.Rows = [First, Second with { Alias = "Riga" }, Third];
        var returned = entry with { VpnCatalogVersion = 2 };
        settings.Apply([returned, other]);
        var tick = returned with { TxBitsPerSecond = 101 };
        settings.Apply([tick, other]);

        Assert.True(group.Expanded);
        Assert.Same(active, group.Rows[0]);
        Assert.True(active.IsActive);
        Assert.Equal("Riga", group.Rows[1].Node.Alias);
        var expectedReads = reads + 2;
        Assert.Equal(expectedReads, link.Reads);
        Assert.Empty(link.Changes);
    }

    [Fact]
    public void CatalogEventsDuringAReadSkipTheStaleResultAndCoalesce()
    {
        using var link = new Link { Rows = [First, Second] };
        var settings = Open(link);
        var group = settings.Configs[0].Linked;
        group.Expanded = true;
        var first = group.Rows[0];
        var reads = link.Reads;
        link.Rows = [First];
        group.Send = async (card, command) =>
        {
            var reply = await link.SendCommandAsync(command).ConfigureAwait(false);
            if (link.Reads == reads + 1)
            {
                link.Rows = [First, Second, Third];
                settings.RefreshVpnPriorities(card.Name);
                settings.RefreshVpnPriorities(card.Name);
            }

            return reply;
        };

        settings.RefreshVpnPriorities(Entries[0].Name);
        Assert.Equal(reads + 2, link.Reads);
        Assert.True(group.Expanded);
        Assert.Same(first, group.Rows[0]);
        Assert.Equal(3, group.Rows.Count);
        Assert.False(group.Busy);
    }

    [Fact]
    public void LateCatalogMarksOnlyTheRunningNodeWithoutReconnecting()
    {
        using var link = new Link { Rows = [First] };
        var settings = Open(link);
        var group = settings.Configs[0].Linked;
        var connected = Entries[0] with { Status = ConnectionStatus.Connected, ServerOurs = true };
        settings.Apply([connected]);
        Assert.Empty(group.Rows);

        link.Rows = [Second, First];
        var confirmed = connected with { ActiveVpnNode = First };
        settings.Apply([confirmed]);
        var active = Assert.Single(group.Rows, row => row.IsActive);
        Assert.Equal(First, active.Node);
        Assert.False(active.IsPrimary);
        var reads = link.Reads;
        settings.Apply([confirmed]);
        Assert.Equal(reads, link.Reads);

        settings.Apply(Entries);
        Assert.DoesNotContain(group.Rows, row => row.IsActive);
        Assert.Empty(link.Changes);
    }

    [Fact]
    public async Task ManualSelectionFollowsTheActiveServerUntilFailureOrDisconnect()
    {
        using var link = new Link { Rows = [First, Second] };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(link, preferences);
        var config = host.Config;
        var entry = Entries[0] with { Status = ConnectionStatus.Connected, ActiveVpnNode = First };
        var snapshot = new StatusSnapshot("test", entry.Name, [entry], Active: true, BoundStatus: ConnectionStatus.Connected);
        config.Apply(snapshot);
        host.Home.Apply(snapshot);
        var card = config.Configs[0];
        var group = card.Linked;
        var primary = Assert.Single(group.Rows, row => row.IsActive);
        Assert.Equal(First, primary.Node);
        Assert.False(host.Home.ShowActiveVpnText);
        var reserve = group.Rows[1];
        await reserve.ConnectCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.True(primary.IsActive);
        var manual = Assert.Single(link.Changes);
        Assert.Equal(IpcContract.OpSelectVpnNode, manual.Op);
        Assert.Equal(["phone", Second.Id], manual.Args);
        entry = entry with { ActiveVpnNode = Second };
        snapshot = snapshot with { Configs = [entry] };
        config.Apply(snapshot);
        host.Home.Apply(snapshot);
        Assert.True(reserve.IsActive);
        Assert.False(reserve.IsPrimary);
        Assert.Equal(Second.Host, card.HomeName);
        Assert.False(host.Home.ShowActiveVpnText);
        Assert.Equal(1, link.Reads);
        Assert.Contains(Second.DisplayAddress, card.CardAddress);

        var failed = entry with { ActiveVpnNode = null, Status = ConnectionStatus.Failed };
        config.Apply([failed]);
        Assert.DoesNotContain(group.Rows, row => row.IsActive);
        Assert.Equal(card.Name, card.HomeName);
        var recovered = entry with { ActiveVpnNode = First };
        config.Apply([recovered]);
        Assert.True(primary.IsActive);
        Assert.True(primary.IsPrimary);
        Assert.False(reserve.IsActive);
        Assert.True(reserve.CanConnect);
        Assert.Single(link.Changes);

        config.Apply([entry]);
        Assert.True(reserve.IsActive);
        snapshot = snapshot with { Active = false, BoundStatus = ConnectionStatus.Disconnected, Configs = Entries };
        config.Apply(snapshot);
        host.Home.Apply(snapshot);
        Assert.False(host.Home.ShowActiveVpnText);
        Assert.DoesNotContain(group.Rows, row => row.IsActive);
        Assert.Equal(card.Name, card.HomeName);
    }

    [Fact]
    public void ManualFallbackKeepsTheConfirmedNodeAndWarningUntilTheNextConnection()
    {
        using var link = new Link { Rows = [First, Second] };
        var settings = Open(link);
        var group = settings.Configs[0].Linked;
        var fallback = Entries[0] with
        {
            Status = ConnectionStatus.Connected,
            ActiveVpnNode = First,
            VpnNodeFallback = true
        };

        settings.Apply([fallback]);
        group.Refresh();
        var active = Assert.Single(group.Rows, row => row.IsActive);
        Assert.Equal(First, active.Node);
        Assert.True(group.HasError);
        Assert.NotEmpty(group.Error);
        Assert.True(group.Rows[1].CanConnect);

        var connecting = fallback with { Status = ConnectionStatus.Connecting, ActiveVpnNode = null };
        settings.Apply([connecting]);
        Assert.False(group.HasError);
        var connected = fallback with { ActiveVpnNode = Second, VpnNodeFallback = false };
        settings.Apply([connected]);
        Assert.True(group.Rows[1].IsActive);
        Assert.False(group.HasError);
    }

    [Fact]
    public void HomeResolvesAliasBeforeOpeningCatalogAndRefreshesOnSubscriptionChange()
    {
        var named = Second with { Alias = "Riga" };
        using var link = new Link { Rows = [First, named] };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(link, preferences);
        var entry = Entries[0] with { Status = ConnectionStatus.Connected, ActiveVpnNode = Second };
        var snapshot = new StatusSnapshot("test", entry.Name, [entry], Active: true, BoundStatus: ConnectionStatus.Connected)
        {
            SubscriptionStamp = 1
        };
        host.Config.Apply(snapshot);
        host.Home.Apply(snapshot);
        var card = host.Config.Configs[0];
        Assert.Equal("Riga", card.HomeName);
        Assert.False(host.Home.ShowActiveVpnText);
        Assert.True(card.Linked.Rows[1].IsActive);
        Assert.False(card.Linked.Expanded);
        Assert.Equal(1, link.Reads);

        host.Config.Apply(snapshot);
        Assert.Equal(1, link.Reads);
        link.Rows = [First, Second, Third];
        var updated = snapshot with { SubscriptionStamp = 2 };
        host.Config.Apply(updated);
        Assert.Equal(2, link.Reads);
        Assert.Equal(Second.Host, card.HomeName);
        Assert.Equal(3, card.Linked.Rows.Count);

        var fleet = updated with { MultiServer = true };
        host.Config.Apply(fleet);
        var next = host.Config.Configs[0];
        Assert.NotSame(card, next);
        Assert.True(next.Linked.Rows[1].IsActive);
        Assert.Equal(3, next.Linked.Rows.Count);
    }

    [Fact]
    public async Task FourNodesUseIndependentDisplayOrderProtocolAndAliasInFleet()
    {
        var fourth = Third with { Id = "fourth", Host = "fourth.example", IsXray = true, DisplayOrder = 3 };
        var second = Second with { DisplayOrder = 1 };
        var third = Third with { DisplayOrder = 2, CanSelect = false };
        using var link = new Link { Rows = [First, second, third, fourth] };
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(link, preferences);
        var config = new FleetConfigViewModel(host, link);
        var snapshot = new StatusSnapshot("test", "phone", Entries, MultiServer: true) { SupportsXray = true };
        config.Apply(snapshot);
        var card = config.Configs[0];
        var group = card.Linked;
        group.EnsureLoaded();
        Assert.True(group.Available);
        Assert.Null(group.VisibleRows);
        group.ToggleCommand.Execute(null);
        Assert.Same(group.Rows, group.VisibleRows);
        Assert.Equal(4, group.Rows.Count);
        Assert.True(group.Rows[3].Tags[0].IsXray);
        Assert.False(group.Rows[2].CanConnect);
        var moved = fourth with { DisplayOrder = 2 };
        var displayLast = third with { DisplayOrder = 3 };
        link.Rows = [First, second, displayLast, moved];
        var row = group.Rows[3];
        await row.MoveUpCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Same(row, group.Rows[2]);
        Assert.True(group.Rows[0].IsPrimary);
        Assert.Equal(IpcContract.OpMoveVpnNode, link.Changes[0].Op);
        Assert.Equal(["phone", fourth.Id, "2"], link.Changes[0].Args);
        row.EditCommand.Execute(null);
        row.Alias = "Riga";
        link.Rows[3] = moved with { Alias = "Riga" };
        await row.SaveCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.Equal(IpcContract.OpRenameVpnNode, link.Changes[1].Op);
        Assert.Equal(["phone", fourth.Id, "Riga"], link.Changes[1].Args);
        Assert.Equal("Riga", row.Name);
        var active = Entries[0] with { Status = ConnectionStatus.Connected, ActiveVpnNode = fourth };
        var connected = snapshot with { Configs = [active] };
        config.Apply(connected);
        Assert.Equal("phone", card.Name);
        Assert.Equal("Riga", card.HomeName);
        Assert.True(card.ProfileTags[0].IsXray);
        Assert.DoesNotContain(card.Tags, tag => tag.IsXray || tag.IsAmneziaWg);
        Assert.Contains(card.Tags, tag => tag.Command == group.ToggleCommand);
        group.ToggleCommand.Execute(null);
        Assert.Null(group.VisibleRows);
    }

    [Fact]
    public void FleetMarkerFollowsTheCarrierAndClearsWhenTheChainStops()
    {
        using var link = new Link();
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(link, preferences);
        var config = new FleetConfigViewModel(host, link);
        var main = Entries[0] with { Status = ConnectionStatus.Connected };
        var reserve = main with { Name = "reserve" };
        var fleet = new FleetSnapshot(
            [new(main.Name, TunnelRoles.Primary, Wanted: true, Slot: TunnelRoles.Lead),
             new(reserve.Name, TunnelRoles.Reserve, Wanted: true, Slot: TunnelRoles.Lead + 1)],
            Primary: main.Name,
            Carrier: main.Name);
        var snapshot = new StatusSnapshot("test", main.Name, [main, reserve], MultiServer: true, Fleet: fleet);

        config.Apply(snapshot);
        Assert.Equal(main.Name, Assert.Single(config.Standing, card => card.IsCarrier).Name);

        config.Apply(snapshot with { Fleet = fleet with { Carrier = reserve.Name } });
        var active = Assert.Single(config.Standing, card => card.IsCarrier);
        Assert.Equal(reserve.Name, active.Name);
        Assert.False(active.IsPrimary);

        config.Apply(snapshot with { Fleet = fleet with { Carrier = main.Name } });
        Assert.Equal(main.Name, Assert.Single(config.Standing, card => card.IsCarrier).Name);

        config.Apply(snapshot with { Fleet = fleet with { Carrier = string.Empty } });
        Assert.DoesNotContain(config.Standing, card => card.IsCarrier);
    }

    [Fact]
    public void FleetHomeNamesTheOnlyRunningReserve()
    {
        using var link = new Link();
        var preferences = new UiPreferences(persist: false);
        var host = new MainWindowViewModel(link, preferences);
        var primary = Entries[0];
        var reserve = primary with { Name = "reserve", Status = ConnectionStatus.Connected };
        var fleet = new FleetSnapshot(
            [new(primary.Name, TunnelRoles.Primary, Slot: TunnelRoles.Lead),
             new(reserve.Name, TunnelRoles.Reserve, Wanted: true, Slot: TunnelRoles.Lead + 1)],
            Primary: primary.Name,
            Carrier: reserve.Name);
        var snapshot = new StatusSnapshot("test", reserve.Name, [primary, reserve], MultiServer: true, Fleet: fleet);

        host.Apply(snapshot);

        Assert.False(host.ShowHomeFleet);
        Assert.Equal(reserve.Name, host.Home.ActiveVpnText);
        host.Apply(snapshot with { Fleet = fleet with { Carrier = string.Empty } });
        Assert.False(host.Home.ShowActiveVpnText);
    }

    private static ConfigViewModel Open(Link link)
    {
        var preferences = new UiPreferences(persist: false);
        var settings = new MainWindowViewModel(link, preferences).Config;
        settings.Apply(Entries);
        settings.Configs[0].Linked.EnsureLoaded();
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
            else if (command.Op is IpcContract.OpPrioritizeVpnNode or IpcContract.OpSelectVpnNode
                or IpcContract.OpMoveVpnNode or IpcContract.OpRenameVpnNode)
            {
                Changes.Add(command);
                if (Reject)
                {
                    var failure = new IpcAck(false, "vpn-priority-invalid");
                    return Task.FromResult(failure);
                }
            }
            else
            {
                var unknown = new IpcAck(false, string.Empty);
                return Task.FromResult(unknown);
            }

            var payload = JsonSerializer.Serialize(Rows, IpcJson.Options);
            var success = new IpcAck(true, payload);
            return Task.FromResult(success);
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

        var initial = ServerOfferStore.VpnCatalogVersion(_store, "one");
        var list = await VpnPriorityCommands.ExecuteAsync(_store, new IpcCommand(IpcContract.OpListVpnNodes, ["one"]), ct,
            _ => VpnText).ConfigureAwait(false);
        Assert.True(list.Ok);
        using var payload = JsonDocument.Parse(list.Message);
        Assert.Equal(2, payload.RootElement.GetArrayLength());
        foreach (var row in payload.RootElement.EnumerateArray())
        {
            var fields = row.EnumerateObject().Select(field => field.Name).Order().ToArray();
            Assert.Equal(["canSelect", "displayOrder", "host", "id", "isXray", "port"], fields);
        }

        var id = payload.RootElement[1].GetProperty("id").GetString()!;
        foreach (var index in new[] { "-1", "2", "0.5" })
        {
            var rejected = await VpnPriorityCommands.ExecuteAsync(_store,
                new IpcCommand(IpcContract.OpPrioritizeVpnNode, ["one", id, index]), ct, _ => VpnText).ConfigureAwait(false);
            Assert.False(rejected.Ok);
        }

        var afterReads = ServerOfferStore.VpnCatalogVersion(_store, "one");
        Assert.Equal(initial, afterReads);
        var moved = await VpnPriorityCommands.ExecuteAsync(_store,
            new IpcCommand(IpcContract.OpPrioritizeVpnNode, ["one", id, "0"]), ct, _ => VpnText).ConfigureAwait(false);
        Assert.True(moved.Ok);
        var afterEdit = ServerOfferStore.VpnCatalogVersion(_store, "one");
        Assert.True(afterEdit > initial);
        Assert.Equal(id, JsonSerializer.Deserialize<VpnPriorityEntry[]>(moved.Message, IpcJson.Options)![0].Id);
    }
}
