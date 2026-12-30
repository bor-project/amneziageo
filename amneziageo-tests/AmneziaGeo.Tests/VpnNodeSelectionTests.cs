using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class VpnNodeSelectionTests
{
    private static readonly LinkedVpnNode[] Nodes =
    [
        new("original", "home.example", 51820, true),
        new("b", "b.example", 51820, false),
        new("c", "c.example", 51820, false),
    ];

    [Theory]
    [InlineData("b", null, "b", "b", 0)]
    [InlineData("b", null, "original", "b original", 1)]
    [InlineData("b", "b", "original", "original", 1)]
    [InlineData("c", "b", "original", "c original", 1)]
    [InlineData("gone", null, "original", "original", 1)]
    [InlineData("original", null, "b", "original b", 1)]
    [InlineData("c", null, "none", "c original b", 1)]
    [InlineData("c", "c", "none", "original b c", 1)]
    public async Task SelectionControlsDialWithoutChangingPriority(
        string id,
        string? failed,
        string success,
        string expected,
        int resets)
    {
        var selection = new VpnNodeSelection(id);
        var calls = new List<string>();
        var ct = TestContext.Current.CancellationToken;
        var count = 0;
        var result = await LinkedVpnDial.RunAsync(Nodes, Attempt, ct, failed, selection, Reset).ConfigureAwait(false);
        var observed = string.Join(' ', calls);
        var succeeded = calls.Contains(success);
        Assert.Equal(expected, observed);
        Assert.Equal(succeeded, result.Up);
        Assert.Equal(resets, count);
        Assert.Equal("original", Nodes[0].Id);

        Task<DialOutcome> Attempt(LinkedVpnNode node, CancellationToken token)
        {
            calls.Add(node.Id);
            var outcome = node.Id == success ? DialOutcome.Raised : DialOutcome.Failed(ConnectFailureReason.Timeout);
            return Task.FromResult(outcome);
        }

        void Reset()
        {
            count++;
        }
    }

    [Fact]
    public async Task PermissionFailureDoesNotTryOtherServers()
    {
        var selection = new VpnNodeSelection("c");
        var ct = TestContext.Current.CancellationToken;
        var attempts = new List<string>();
        var result = await LinkedVpnDial.RunAsync(Nodes, Attempt, ct, selection: selection).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.PermissionDenied, result.Reason);
        Assert.Equal(["c"], attempts);

        Task<DialOutcome> Attempt(LinkedVpnNode node, CancellationToken token)
        {
            attempts.Add(node.Id);
            var failure = DialOutcome.Failed(ConnectFailureReason.PermissionDenied);
            return Task.FromResult(failure);
        }
    }

    [Fact]
    public void DelayedFallbackCannotClearAnotherSessionOrAnotherTunnel()
    {
        var store = new VpnNodeSelections();
        var first = new VpnNodeSelection("b");
        var second = new VpnNodeSelection("b");
        var otherChoice = new VpnNodeSelection("c");
        store.Set("one", first);
        store.Set("two", otherChoice);
        store.Set("ONE", otherChoice);
        var separate = store.Get("one");
        Assert.Same(first, separate);
        store.Set("one", second);
        store.ClearManual("one", first);
        var retained = store.Get("one");
        Assert.Same(second, retained);
        store.Rename("one", "renamed");
        var old = store.Get("one");
        Assert.Null(old);
        store.ClearManual("renamed", second);
        var removed = store.Get("renamed");
        var other = store.Get("two");
        Assert.Null(removed);
        Assert.Same(otherChoice, other);
    }
}

public sealed partial class SubscriptionRefreshTests
{
    private Task<IpcAck> SendNodeCommandAsync(string op, params string[] args)
    {
        var ct = TestContext.Current.CancellationToken;
        var command = new IpcCommand(op, args);
        return VpnPriorityCommands.ExecuteAsync(_store, command, ct);
    }

    private async Task<VpnPriorityEntry[]> VpnRowsAsync()
    {
        var ack = await SendNodeCommandAsync(IpcContract.OpListVpnNodes, "one").ConfigureAwait(false);
        Assert.True(ack.Ok, ack.Message);
        var nodes = JsonSerializer.Deserialize<VpnPriorityEntry[]>(ack.Message, IpcJson.Options);
        Assert.NotNull(nodes);
        return nodes;
    }

    [Fact]
    public async Task VpnNodeCatalogKeepsIndependentPrioritiesAndLayoutAcrossRestart()
    {
        using var owner = new Publisher();
        using var a = new Publisher();
        using var b = new Publisher();
        using var c = new Publisher();
        var first = Reserve(a);
        var second = Reserve(b, "second.example.net");
        var third = Reserve(c, "third.example.net");
        var catalog = owner.Catalog(2, "one") with { Nodes = [first.Node, second.Node, third.Node] };
        await KeepVpnAsync(catalog, first.Entry, second.Entry, third.Entry).ConfigureAwait(false);
        var before = await VpnRowsAsync().ConfigureAwait(false);
        Assert.Equal(4, before.Length);
        Assert.Equal(LinkedVpn.Original, before[0].Id);
        var rename = await SendNodeCommandAsync(IpcContract.OpRenameVpnNode, "one", before[1].Id, "  Рига  ").ConfigureAwait(false);
        Assert.True(rename.Ok);
        var move = await SendNodeCommandAsync(IpcContract.OpMoveVpnNode, "one", before[3].Id, "0").ConfigureAwait(false);
        Assert.True(move.Ok);
        var rank = await SendNodeCommandAsync(IpcContract.OpPrioritizeVpnNode, "one", before[2].Id, "0").ConfigureAwait(false);
        Assert.True(rank.Ok);
        var manual = await SendNodeCommandAsync(IpcContract.OpSelectVpnNode, "one", before[1].Id).ConfigureAwait(false);
        Assert.True(manual.Ok);
        var choices = VpnNodeSelections.For(_store);
        var active = choices.Get("one");
        Assert.Equal(before[1].Id, active?.Id);
        var invalid = await SendNodeCommandAsync(IpcContract.OpSelectVpnNode, "one", "missing").ConfigureAwait(false);
        Assert.False(invalid.Ok);
        var after = choices.Get("one");
        Assert.Same(active, after);
        var extra = await SendNodeCommandAsync(IpcContract.OpSelectVpnNode, "one", "extra", before[1].Id).ConfigureAwait(false);
        Assert.False(extra.Ok);
        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync().ConfigureAwait(false);
        var restarted = VpnNodeSelections.For(_store);
        var cleared = restarted.Get("one");
        Assert.Null(cleared);
        var nodes = await VpnRowsAsync().ConfigureAwait(false);
        Assert.Equal(before[2].Id, nodes[0].Id);
        var visual = nodes.OrderBy(row => row.DisplayOrder).ToArray();
        Assert.Equal(before[3].Id, visual[0].Id);
        Assert.Equal(before[0].Id, visual[1].Id);
        Assert.Equal("Рига", visual[2].Alias);
        Assert.Equal(before[2].Id, visual[3].Id);
        var updated = Reserve(a, "renamed.example.net");
        var refresh = catalog with { Revision = catalog.Revision + 1, Nodes = [updated.Node] };
        await KeepVpnAsync(refresh, updated.Entry).ConfigureAwait(false);
        var latest = await VpnRowsAsync().ConfigureAwait(false);
        Assert.Equal(2, latest.Length);
        Assert.Equal("Рига", latest[1].Alias);
        Assert.Equal("renamed.example.net", latest[1].Host);
        var stale = await SendNodeCommandAsync(IpcContract.OpSelectVpnNode, "one", before[3].Id).ConfigureAwait(false);
        Assert.False(stale.Ok);
    }

    [Fact]
    public async Task VpnNodeCommandsRejectProxyAndInvalidLayout()
    {
        using var owner = new Publisher();
        using var remote = new Publisher();
        var reserve = Reserve(remote);
        var ct = TestContext.Current.CancellationToken;
        var catalog = owner.Catalog(2, "one") with { Nodes = [reserve.Node] };
        await KeepVpnAsync(catalog, reserve.Entry).ConfigureAwait(false);
        var rows = await VpnRowsAsync().ConfigureAwait(false);
        var id = rows[1].Id;
        var proxies = TransportProxyCatalog.For(_store);
        var local = ProxyTransportModesTests.Http("GET", true);
        var proxy = await proxies.SaveLocalAsync(null, local, ct).ConfigureAwait(false);
        await proxies.SelectAsync("one", proxy, ct, enabled: true).ConfigureAwait(false);
        var denied = await SendNodeCommandAsync(IpcContract.OpSelectVpnNode, "one", id).ConfigureAwait(false);
        Assert.False(denied.Ok);
        var blocked = await VpnRowsAsync().ConfigureAwait(false);
        Assert.False(blocked[1].CanSelect);
        var invalid = await SendNodeCommandAsync(IpcContract.OpRenameVpnNode, "one", id, "bad\ninput").ConfigureAwait(false);
        Assert.False(invalid.Ok);
        var outOfRange = await SendNodeCommandAsync(IpcContract.OpMoveVpnNode, "one", id, "2").ConfigureAwait(false);
        Assert.False(outOfRange.Ok);
    }
}
