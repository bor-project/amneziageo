using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ServerRoutesUiTests
{
    [Fact]
    public void ReadOnlyViewFollowsAgentRevisionsAndLeavesTheDraftAlone()
    {
        var link = new Link();
        var prefs = new UiPreferences(false);
        var window = new MainWindowViewModel(link, prefs);
        var vm = window.Config;
        var first = Routes("192.0.2.0/24");
        var firstKey = ServerRoutePlan.Revision(first);
        var entry = new ConfigEntry("tablet", "vpn.example:443", false, ConnectionStatus.Disconnected, [],
            UseRouting: false, ServerRouteRevision: firstKey);
        var entries = new[] { entry };
        vm.Apply(entries);
        vm.OpenConfig = "tablet";
        vm.ConfigRename = "draft";
        link.Answer = first;
        Assert.NotNull(vm.ConfigTransport);
        var action = vm.ConfigTransport.ShowServerRoutes;
        Assert.NotNull(action);
        action.Execute(null);
        Assert.True(vm.IsSectionRoutes);
        Assert.False(vm.ShowSaveBar);
        var page = vm.ServerRoutes;
        Assert.NotNull(page);
        Assert.True(page.Ready);
        Assert.Equal(first.Addresses, page.Addresses);
        Assert.False(page.CanRetry);
        var reads = Assert.Single(link.Reads);
        var name = Assert.Single(reads.Args);
        Assert.Equal("tablet", name);
        vm.Apply(entries);
        Assert.Single(link.Reads);
        var second = Routes("203.0.113.0/24");
        link.Answer = second;
        var secondKey = ServerRoutePlan.Revision(second);
        var updated = entry with { ServerRouteRevision = secondKey };
        var snapshot = new[] { updated };
        vm.Apply(snapshot);
        Assert.Equal(2, link.Reads.Count);
        Assert.Equal(second.Addresses, vm.ServerRoutes!.Addresses);
        var repeated = second with { Updated = second.Updated.AddMinutes(2) };
        link.Answer = repeated;
        var repeatedKey = ServerRoutePlan.Revision(repeated);
        snapshot[0] = updated with { ServerRouteRevision = repeatedKey };
        vm.Apply(snapshot);
        var date = repeated.Updated.ToLocalTime().ToString("g");
        Assert.Equal(3, link.Reads.Count);
        Assert.Equal(date, vm.ServerRoutes!.Date);
        var moved = vm.TryNavigateBack();
        Assert.True(moved);
        Assert.True(vm.IsSectionConfig);
        Assert.Equal("draft", vm.ConfigRename);
        Assert.Null(vm.ServerRoutes);
        Assert.False(vm.ConfigTransport.RoutingSwitch);
    }

    [Fact]
    public async Task FailedLoadCanBeRetriedWithoutEditingTheProfile()
    {
        var link = new Link { Answer = OfferedRoutes.Waiting(true) };
        var prefs = new UiPreferences(false);
        var window = new MainWindowViewModel(link, prefs);
        var vm = window.Config;
        var entry = new ConfigEntry("tablet", "vpn.example:443", false, ConnectionStatus.Disconnected, []);
        var entries = new[] { entry };
        vm.Apply(entries);
        vm.OpenConfig = entry.Name;
        vm.OpenServerRoutesCommand.Execute(null);
        var page = vm.ServerRoutes;
        Assert.NotNull(page);
        Assert.True(page.CanRetry);
        link.Answer = Routes("2001:db8::/32");
        await page.RetryCommand.ExecuteAsync(null).ConfigureAwait(false);
        Assert.True(page.Ready);
        Assert.False(page.CanRetry);
        Assert.Equal("routes", link.Reads[1].Args[1]);
        Assert.False(vm.IsEditDirty);
    }

    private static OfferedRoutes Routes(string address)
    {
        var data = new OfferedRoutes("ready", "inline", DateTimeOffset.UtcNow, "", [address], ["10.0.0.1"], false, []);
        return data with { Revision = data.Digest() };
    }

    private sealed class Link : IAgentConnection
    {
        internal List<IpcCommand> Reads { get; } = [];
        internal OfferedRoutes? Answer { get; set; }
        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }
        public void Start() { }
        public void Dispose() { }

        public Task<IpcAck> SendCommandAsync(IpcCommand command) => SendCommandRawAsync(command);

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command)
        {
            var result = string.Empty;
            if (command.Op == IpcContract.OpServerOffer)
            {
                Reads.Add(command);
                var offer = ServerOffer.None.WithRoutes(Answer);
                result = OfferReply.Render("tablet", offer);
            }

            var reply = new IpcAck(true, result);
            return Task.FromResult(reply);
        }
    }
}
