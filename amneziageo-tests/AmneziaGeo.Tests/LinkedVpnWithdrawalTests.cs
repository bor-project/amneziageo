using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ReceivedVpnWithdrawalSelectsNextSavedPriorityAndRejectsRemovedId(bool manual)
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var first = new Publisher();
        using var second = new Publisher();
        var chosen = Reserve(first);
        var next = Reserve(second, "next.example.net");
        var catalog = owner.Catalog(2, "one") with { Nodes = [chosen.Node, next.Node] };
        await KeepVpnAsync(catalog, chosen.Entry, next.Entry).ConfigureAwait(false);
        var initial = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var active = initial[1].Id;
        var fallback = initial[2].Id;
        var promoted = await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, fallback, 0, ct).ConfigureAwait(false);
        Assert.True(promoted);
        var select = new IpcCommand(IpcContract.OpSelectVpnNode, ["one", active]);
        if (manual)
        {
            var selected = await VpnNodeChange.ApplyAsync(_store, select, true, fallback, ct).ConfigureAwait(false);
            Assert.True(selected.Dial);
        }
        else
        {
            var prioritized = await LinkedVpn.PrioritizeAsync(_store, "one", VpnText, active, 0, ct).ConfigureAwait(false);
            Assert.True(prioritized);
        }

        var update = catalog with { Revision = catalog.Revision + 1, Nodes = [next.Node] };
        var reply = VpnCatalogReply(update, [next.Entry]);
        var removed = await RemovedOnRefreshAsync(active, reply, manual).ConfigureAwait(false);
        Assert.True(removed);
        var retained = await LinkedVpn.IsRemovedAsync(_store, "one", fallback, ct).ConfigureAwait(false);
        var original = await LinkedVpn.IsRemovedAsync(_store, "one", LinkedVpn.Original, ct).ConfigureAwait(false);
        Assert.False(retained);
        Assert.False(original);
        var denied = await VpnNodeChange.ApplyAsync(_store, select, true, active, ct).ConfigureAwait(false);
        Assert.False(denied.Ack.Ok);
        var available = await LinkedVpn.DialNodesAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.Equal(fallback, available[0].Id);

        var restored = catalog with { Revision = update.Revision + 1 };
        var fresh = VpnCatalogReply(restored, [chosen.Entry, next.Entry]);
        var revoked = await RemovedOnRefreshAsync(active, fresh, manual).ConfigureAwait(false);
        Assert.False(revoked);
        var returned = await LinkedVpn.DialNodesAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var expected = manual ? fallback : active;
        Assert.Equal(expected, returned[0].Id);
    }

    [Fact]
    public async Task CatalogUpdateReportsTheProfileAfterWithdrawalAndReissueWithoutASubscriptionChange()
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var reserve = Reserve(remote);
        var catalog = owner.Catalog(2, "one") with { Nodes = [reserve.Node] };
        await KeepVpnAsync(catalog, reserve.Entry).ConfigureAwait(false);
        var withdrawn = catalog with { Revision = catalog.Revision + 1, Nodes = [] };
        var restored = catalog with { Revision = withdrawn.Revision + 1 };
        var reply = VpnCatalogReply(withdrawn, []);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(reply));
        var updates = new List<string>();
        var initial = ServerOfferStore.VpnCatalogVersion(_store, "one");
        offers.VpnCatalogUpdated += updates.Add;
        var targets = new (string Config, string? Text)[] { ("one", VpnText) };

        await offers.AskEachAsync(targets, null, ct).ConfigureAwait(false);
        var left = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.Single(left);
        Assert.Equal(["one"], updates);
        var afterRemoval = ServerOfferStore.VpnCatalogVersion(_store, "one");
        Assert.True(afterRemoval > initial);

        reply = new HelloReply(null, false);
        await offers.AskEachAsync(targets, null, ct).ConfigureAwait(false);
        Assert.Single(updates);
        var afterMiss = ServerOfferStore.VpnCatalogVersion(_store, "one");
        Assert.Equal(afterRemoval, afterMiss);
        reply = VpnCatalogReply(restored, [reserve.Entry]);
        await offers.AskEachAsync(targets, null, ct).ConfigureAwait(false);
        var available = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        Assert.Equal(2, available.Length);
        Assert.Equal(["one", "one"], updates);
        var afterReturn = ServerOfferStore.VpnCatalogVersion(_store, "one");
        Assert.True(afterReturn > afterRemoval);
    }

    [Theory]
    [InlineData("missing")]
    [InlineData("partial")]
    [InlineData("revision")]
    [InlineData("proof")]
    [InlineData("older")]
    [InlineData("foreign")]
    [InlineData("unanswered")]
    [InlineData("empty")]
    public async Task OnlyAnExplicitCompleteWithdrawalRemovesTheLastVpnNode(string scenario)
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var first = new Publisher();
        using var second = new Publisher();
        var chosen = Reserve(first);
        var extra = Reserve(second);
        var catalog = owner.Catalog(2, "one") with { Nodes = [chosen.Node] };
        await KeepVpnAsync(catalog, chosen.Entry).ConfigureAwait(false);
        var initial = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var active = initial[1].Id;
        var update = catalog with { Revision = catalog.Revision + 1, Nodes = [] };
        var different = second.Catalog(2, "one") with { Revision = update.Revision, Nodes = [] };
        var other = update with { Nodes = [extra.Node] };
        var invalid = extra.Entry with { Profile = extra.Entry.Profile with { Proof = null } };
        var older = update with { Revision = catalog.Revision - 1 };
        var reply = scenario switch
        {
            "missing" => VpnCatalogReply(update, null),
            "partial" => VpnCatalogReply(other, []),
            "revision" => VpnCatalogReply(update, [], catalog.Revision),
            "proof" => VpnCatalogReply(other, [invalid]),
            "older" => VpnCatalogReply(older, []),
            "foreign" => VpnCatalogReply(different, []),
            "unanswered" => new HelloReply(null, false),
            _ => VpnCatalogReply(update, []),
        };

        var withdrawn = await RemovedOnRefreshAsync(active, reply).ConfigureAwait(false);
        var expected = scenario == "empty";
        Assert.Equal(expected, withdrawn);
        var fromStore = await LinkedVpn.IsRemovedAsync(_store, "one", active, ct).ConfigureAwait(false);
        Assert.Equal(expected, fromStore);
    }

    private async Task<bool> RemovedOnRefreshAsync(string active, HelloReply reply, bool manual = false)
    {
        var ct = TestContext.Current.CancellationToken;
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(reply));
        var pending = default(Task<bool>);
        offers.Received += name => pending = LinkedVpn.IsRemovedAsync(_store, name, active, ct, VpnText);
        var targets = new (string Config, string? Text)[] { ("one", VpnText) };
        if (manual)
        {
            await offers.RefreshProxiesAsync("one", targets, null, ct).ConfigureAwait(false);
        }
        else
        {
            await offers.AskEachAsync(targets, null, ct).ConfigureAwait(false);
        }

        if (!reply.Heard)
        {
            Assert.Null(pending);
            return false;
        }

        Assert.NotNull(pending);
        return await pending.ConfigureAwait(false);
    }

    private static HelloReply VpnCatalogReply(LinkedNodes nodes, VpnEntry[]? entries, long? revision = null)
    {
        var features = new Dictionary<string, JsonElement>
        {
            [LinkedNodes.Feature] = JsonSerializer.SerializeToElement(nodes, Wire),
        };
        if (entries is not null)
        {
            var profiles = new VpnEntries(revision ?? nodes.Revision, entries);
            features[LinkedNodes.VpnFeature] = JsonSerializer.SerializeToElement(profiles, Wire);
        }

        var offer = new ServerOffer("1", "one", features);
        return new HelloReply(offer, true);
    }
}
