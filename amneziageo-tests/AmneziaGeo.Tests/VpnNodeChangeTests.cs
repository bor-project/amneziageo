using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class VpnNodeChangeTests
{
    [Theory]
    [InlineData(true, "a", "b", true)]
    [InlineData(true, "b", "b", false)]
    [InlineData(true, "b", null, false)]
    [InlineData(true, null, "a", true)]
    [InlineData(false, null, null, false)]
    [InlineData(false, null, "a", true)]
    public void SwitchesOnlyWhenTheRequestedNodeChanges(
        bool requested,
        string? active,
        string? id,
        bool expected)
    {
        var selection = id is null ? null : new VpnNodeSelection(id);
        var dial = VpnNodeChange.NeedsDial(IpcContract.OpSelectVpnNode, requested, active, null, "a", selection);
        Assert.Equal(expected, dial);
    }

    [Theory]
    [InlineData(true, "a", "a", "b", true)]
    [InlineData(true, "b", "a", "b", false)]
    [InlineData(true, "c", "a", "a", false)]
    [InlineData(false, null, "a", "b", false)]
    [InlineData(true, "a", "a", null, false)]
    public void RedialsOnlyForANewAutomaticPrimary(
        bool requested,
        string? active,
        string? previous,
        string? primary,
        bool expected)
    {
        var op = IpcContract.OpPrioritizeVpnNode;
        var dial = VpnNodeChange.NeedsDial(op, requested, active, previous, primary, null);
        Assert.Equal(expected, dial);
    }

    [Fact]
    public void PriorityDoesNotOverrideExplicitSelection()
    {
        var selection = new VpnNodeSelection("c");
        var op = IpcContract.OpPrioritizeVpnNode;
        var dial = VpnNodeChange.NeedsDial(op, true, "c", "a", "b", selection);
        Assert.False(dial);
    }

    [Theory]
    [InlineData(IpcContract.OpRenameVpnNode)]
    [InlineData(IpcContract.OpMoveVpnNode)]
    [InlineData(IpcContract.OpListVpnNodes)]
    public void PresentationDoesNotRestartTheTunnel(string operation)
    {
        var dial = VpnNodeChange.NeedsDial(operation, true, "c", "a", "b", null);
        Assert.False(dial);
    }
}

public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(true, false, false)]
    [InlineData(false, false, false)]
    [InlineData(true, true, false)]
    [InlineData(true, false, true)]
    public async Task ReorderingOnlyRedialsAnActiveAutomaticDirectProfile(
        bool active,
        bool selected,
        bool proxyEnabled)
    {
        var ct = TestContext.Current.CancellationToken;
        using var owner = new Publisher();
        using var remote = new Publisher();
        var (node, entry) = Reserve(remote);
        var catalog = owner.Catalog(2, "one") with { Nodes = [node] };
        await KeepVpnAsync(catalog, entry).ConfigureAwait(false);
        var initial = await LinkedVpn.ListAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var reserve = initial[1].Id;
        if (selected)
        {
            var select = new IpcCommand(IpcContract.OpSelectVpnNode, ["one", LinkedVpn.Original]);
            var accepted = await VpnNodeChange.ApplyAsync(_store, select, true, LinkedVpn.Original, ct).ConfigureAwait(false);
            Assert.True(accepted.Ack.Ok);
            Assert.False(accepted.Dial);
        }

        if (proxyEnabled)
        {
            var proxies = TransportProxyCatalog.For(_store);
            var proxy = ProxyTransportModesTests.Http("GET", true);
            var reference = await proxies.SaveLocalAsync(null, proxy, ct).ConfigureAwait(false);
            await proxies.SelectAsync("one", reference, ct).ConfigureAwait(false);
        }

        var order = new IpcCommand(IpcContract.OpPrioritizeVpnNode, ["one", reserve, "0"]);
        var moved = await VpnNodeChange.ApplyAsync(_store, order, active, LinkedVpn.Original, ct).ConfigureAwait(false);
        Assert.True(moved.Ack.Ok);
        var expected = active && !selected && !proxyEnabled;
        Assert.Equal(expected, moved.Dial);
        var repeated = await VpnNodeChange.ApplyAsync(_store, order, active, LinkedVpn.Original, ct).ConfigureAwait(false);
        Assert.True(repeated.Ack.Ok);
        Assert.False(repeated.Dial);

        var choices = VpnNodeSelections.For(_store);
        var current = choices.Get("one");
        var expectedId = selected ? LinkedVpn.Original : null;
        Assert.Equal(expectedId, current?.Id);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task FailedOrRemovedSelectionResumesSavedPriorityForOnlyItsProfile(bool removed)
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
        var order = new IpcCommand(IpcContract.OpPrioritizeVpnNode, ["one", initial[2].Id, "0"]);
        var moved = await VpnNodeChange.ApplyAsync(_store, order, false, null, ct).ConfigureAwait(false);
        Assert.True(moved.Ack.Ok);
        var select = new IpcCommand(IpcContract.OpSelectVpnNode, ["one", initial[1].Id]);
        var asked = await VpnNodeChange.ApplyAsync(_store, select, true, LinkedVpn.Original, ct).ConfigureAwait(false);
        Assert.True(asked.Ack.Ok);
        Assert.True(asked.Dial);
        var choices = VpnNodeSelections.For(_store);
        var selection = choices.Get("one");
        Assert.NotNull(selection);
        choices.Set("another", selection);

        if (removed)
        {
            var updated = catalog with { Revision = catalog.Revision + 1, Nodes = [next.Node] };
            await KeepVpnAsync(updated, next.Entry).ConfigureAwait(false);
        }

        var nodes = await LinkedVpn.DialNodesAsync(_store, "one", VpnText, ct).ConfigureAwait(false);
        var failed = removed ? null : selection.Id;
        var attempts = new List<string>();
        var result = await LinkedVpnDial.RunAsync(nodes, Attempt, ct, failed, selection, OnFallback).ConfigureAwait(false);
        Assert.True(result.Up);
        Assert.Equal([initial[2].Id], attempts);
        var released = choices.Get("one");
        var other = choices.Get("another");
        Assert.Null(released);
        Assert.Same(selection, other);

        Task<DialOutcome> Attempt(LinkedVpnNode node, CancellationToken token)
        {
            attempts.Add(node.Id);
            return Task.FromResult(DialOutcome.Raised);
        }

        void OnFallback()
        {
            choices.ClearManual("one", selection);
        }
    }
}
