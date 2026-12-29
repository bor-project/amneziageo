using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

internal static class RouteSamples
{
    internal static OfferedRoutes Build(
        string address = "203.0.113.0/24",
        int version = 1,
        string source = "hello")
    {
        var stamp = DateTimeOffset.FromUnixTimeSeconds(1_750_000_000 + version);
        var data = new OfferedRoutes("ready", source, stamp, string.Empty, [address], ["10.0.0.1"], true, ["198.18.0.0/15"]);
        return data with { Revision = data.Digest() };
    }

    internal static RouteAnnouncement Stamp(OfferedRoutes routes, bool compact)
    {
        var stamp = new RouteAnnouncement(routes.State, routes.Source, routes.Updated, routes.Revision);
        return compact ? stamp : stamp with
        {
            Addresses = routes.Addresses, Dns = routes.Dns, FakeDns = routes.FakeDns, Pools = routes.Pools,
        };
    }

    internal static HelloReply Reply(OfferedRoutes routes, bool compact = false)
    {
        var stamp = Stamp(routes, compact);
        var payload = JsonSerializer.SerializeToElement(stamp, JsonSerializerOptions.Web);
        var features = new Dictionary<string, JsonElement> { [OfferedRoutes.Feature] = payload };
        var offer = new ServerOffer("2", "office", features);
        return new HelloReply(offer, true);
    }
}

#pragma warning disable xUnit1030
public sealed partial class ServerOffersTests
{
    private const string ManagedText = Text + OfferedRoutes.Marker + "\n";

    [Fact]
    public void MarkedVpnLinkDropsOnlyTheEmptyAllowedIpsPlaceholder()
    {
        const string empty = "AllowedIPs = \n";
        const string managed = ManagedText + empty;
        const string legacy = Text + empty;
        var link = VpnLinkCodec.Encode(managed, "office");
        var decoded = VpnLinkCodec.TryDecode(link);
        Assert.Equal(ManagedText, decoded?.ConfText);
        var original = VpnLinkCodec.Encode(legacy, "legacy");
        var ordinary = VpnLinkCodec.TryDecode(original);
        Assert.Equal(legacy, ordinary?.ConfText);
    }

    [Fact]
    public async Task RequiredRoutesWaitForOneHelloAndCancelOnlyTheirOwnCaller()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var offers = new ServerOffers(_store, ask: (point, _) =>
        {
            Interlocked.Increment(ref count);
            Assert.Equal("v1", point.RouteRevision);
            started.TrySetResult();
            return release.Task;
        });
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var first = offers.BeforeConnectAsync("office", ManagedText, null, cancel.Token);
        var limit = TimeSpan.FromSeconds(5);
        await started.Task.WaitAsync(limit, ct).ConfigureAwait(false);
        var second = offers.BeforeConnectAsync("office", ManagedText, null, ct);
        var other = await offers.BeforeConnectAsync("other", null, null, ct).ConfigureAwait(false);
        Assert.False(other.Ours);
        Assert.False(second.IsCompleted);
        await cancel.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => first).ConfigureAwait(false);
        var routes = RouteSamples.Build();
        var reply = RouteSamples.Reply(routes);
        release.SetResult(reply);
        var result = await second.WaitAsync(limit, ct).ConfigureAwait(false);
        Assert.Equal(1, count);
        Assert.Equal(routes.Revision, result.Routes?.Revision);
        var cached = await ServerOfferStore.ReadAsync(_store, "office", ManagedText, ct).ConfigureAwait(false);
        Assert.Equal(routes.Revision, cached.Routes?.Revision);
    }

    [Fact]
    public async Task RequiredRoutesNeverConnectWhenMissingOrDamaged()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = RouteSamples.Build();
        var bad = first with { Addresses = ["0.0.0.0/0"] };
        var invalid = RouteSamples.Reply(bad);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(invalid));
        var error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => offers.BeforeConnectAsync("office", ManagedText, null, ct)).ConfigureAwait(false);
        Assert.Equal(OfferedRoutes.Unavailable, error.Message);
        var missing = new HelloReply(null, false);
        var offline = new ServerOffers(_store, ask: (_, _) => Task.FromResult(missing));
        await Assert.ThrowsAsync<InvalidOperationException>(
            () => offline.BeforeConnectAsync("other", ManagedText, null, ct)).ConfigureAwait(false);
    }

    [Fact]
    public async Task CompactReplyReusesVerifiedAddressesAndLateResponseCannotReplaceThem()
    {
        var ct = TestContext.Current.CancellationToken;
        var first = RouteSamples.Build();
        var next = RouteSamples.Build("2001:db8::/32", 2);
        var revisions = new List<string>();
        var replies = new Queue<HelloReply>();
        var initial = RouteSamples.Reply(first);
        var compact = RouteSamples.Reply(first, true);
        var updated = RouteSamples.Reply(next);
        replies.Enqueue(initial);
        replies.Enqueue(compact);
        replies.Enqueue(updated);
        replies.Enqueue(initial);
        var offers = new ServerOffers(_store, ask: (point, _) =>
        {
            revisions.Add(point.RouteRevision);
            var reply = replies.Dequeue();
            return Task.FromResult(reply);
        });
        var transport = new ConfigTransport("office", false, UseRouting: false);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var changes = new List<string>();
        offers.RoutesChanged += changes.Add;
        var result = await offers.AskAsync("office", ManagedText, ct).ConfigureAwait(false);
        Assert.Equal(first.Revision, result.Routes?.Revision);
        result = await offers.AskAsync("office", ManagedText, ct).ConfigureAwait(false);
        Assert.Equal(first.Addresses, result.Routes?.Addresses);
        result = await offers.AskAsync("office", ManagedText, ct).ConfigureAwait(false);
        Assert.Equal(next.Revision, result.Routes?.Revision);
        result = await offers.AskAsync("office", ManagedText, ct).ConfigureAwait(false);
        Assert.Equal(next.Revision, result.Routes?.Revision);
        Assert.Equal(["v1", first.Revision, first.Revision, next.Revision], revisions);
        Assert.Equal(["office", "office"], changes);
    }

    [Fact]
    public async Task ManualAndStartupRequestsShareAnInProgressImport()
    {
        var ct = TestContext.Current.CancellationToken;
        var release = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            Interlocked.Increment(ref calls);
            started.TrySetResult();
            return release.Task;
        });

        var import = offers.AskAsync("office", ManagedText, ct);
        var timeout = TimeSpan.FromSeconds(5);
        await started.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        var connect = offers.BeforeConnectAsync("office", ManagedText, null, ct);
        var config = await offers.OfferAsync("office", ManagedText, ct).ConfigureAwait(false);
        Assert.Equal("pending", config.Routes?.State);
        Assert.False(connect.IsCompleted);
        var expected = RouteSamples.Build();
        var reply = RouteSamples.Reply(expected);
        release.SetResult(reply);
        await import.ConfigureAwait(false);
        var actual = await connect.ConfigureAwait(false);
        Assert.Equal(expected.Revision, actual.Routes?.Revision);
        Assert.Equal(1, calls);
    }
}

public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task PersonalRoutesAreBoundPerProfileAndSurviveRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Awg.Routes = RouteSamples.Build(source: "inline");
        panel.Xray.Routes = RouteSamples.Build("2001:db8::/48");
        panel.Xray.Compact = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var initial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(initial.Ack.Ok, initial.Ack.Message);
        var north = _library.Text("North");
        var office = _library.Text("Office");
        var awg = await ServerOfferStore.ReadAsync(_store, "Office", office, ct).ConfigureAwait(false);
        Assert.Equal(panel.Awg.Routes.Revision, awg.Routes?.Revision);
        Assert.Equal(0, panel.Awg.RouteRequests);
        var reopened = await ReopenPersonalAsync(http, ct).ConfigureAwait(false);
        var unchanged = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(unchanged.Ack.Ok, unchanged.Ack.Message);
        var xray = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(panel.Xray.Routes.Revision, xray.Routes?.Revision);
        Assert.Equal(1, panel.Xray.RouteRequests);
        panel.Version++;
        var transport = new ConfigTransport("North", false, UseRouting: false);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        panel.Xray.Routes = RouteSamples.Build("2001:db8:2::/48", 2);
        var changed = await reopened.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(changed.Ack.Ok, changed.Ack.Message);
        Assert.Equal(["North"], changed.Reconnect);
        Assert.Equal(1, panel.Xray.Requests);
        Assert.Equal(2, panel.Xray.RouteRequests);
        var applied = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(panel.Xray.Routes.Revision, applied.Routes?.Revision);
        var message = OfferReply.Render("North", applied);
        var visible = OfferReply.Parse(message);
        Assert.Equal(applied.Routes?.Revision, visible.Offer.Routes?.Revision);
        Assert.DoesNotContain(panel.Token, message, StringComparison.Ordinal);
    }

    [Fact]
    public async Task SubscriptionRouteUpdateHoldsOnlyItsOwnConnectionUntilCommit()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        panel.Xray.Routes = RouteSamples.Build();
        panel.Xray.Compact = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var initial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(initial.Ack.Ok, initial.Ack.Message);
        var north = _library.Text("North");
        panel.Version++;
        panel.Xray.Routes = RouteSamples.Build("192.0.2.0/24", 2);
        panel.PauseRoutes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        panel.ReadingRoutes = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var refresh = service.RefreshAsync(PersonalSource, ct);
        var limit = TimeSpan.FromSeconds(5);
        await panel.ReadingRoutes.Task.WaitAsync(limit, ct).ConfigureAwait(false);
        var offers = new ServerOffers(_store);
        var connect = offers.BeforeConnectAsync("North", north, null, ct);
        Assert.False(connect.IsCompleted);
        var other = await offers.BeforeConnectAsync("other", null, null, ct).ConfigureAwait(false);
        Assert.Null(other.Routes);
        panel.PauseRoutes.SetResult();
        var result = await refresh.ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        var ready = await connect.ConfigureAwait(false);
        Assert.Equal(panel.Xray.Routes.Revision, ready.Routes?.Revision);
        Assert.Equal(2, panel.Xray.RouteRequests);
    }

    [Fact]
    public async Task InvalidDetachedRoutesDoNotReplaceLastVerifiedSet()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var valid = RouteSamples.Build();
        panel.Xray.Routes = valid;
        panel.Xray.Compact = true;
        using var http = SubscriptionHttp.For(panel);
        var service = PersonalService(http);
        var initial = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(initial.Ack.Ok, initial.Ack.Message);
        panel.Version++;
        panel.Xray.Routes = RouteSamples.Build("192.0.2.0/24", 2);
        panel.Xray.CorruptRoutes = true;
        var rejected = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.False(rejected.Ack.Ok);
        var north = _library.Text("North");
        var cached = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(valid.Revision, cached.Routes?.Revision);
        Assert.DoesNotContain(panel.Version, panel.Reports);
        panel.Xray.CorruptRoutes = false;
        var again = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(again.Ack.Ok, again.Ack.Message);
        var recovered = await ServerOfferStore.ReadAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(panel.Xray.Routes.Revision, recovered.Routes?.Revision);
    }
}
#pragma warning restore xUnit1030
