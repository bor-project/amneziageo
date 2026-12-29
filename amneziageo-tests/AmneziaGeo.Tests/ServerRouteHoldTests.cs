using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class ServerOffersTests
{
    [Fact]
    public async Task ManagedImportHoldsDirectTrafficUntilTunnelStartup()
    {
        var ct = TestContext.Current.CancellationToken;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var release = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            started.SetResult();
            return release.Task;
        });
        var calls = 0;
        var lease = new RouteLease();
        using (var guard = new ServerRouteHold(Open))
        {
            var importing = new RouteApplication(_store, "office");
            using (importing)
            {
                var waiting = await offers.NeedsRouteHoldAsync("office", null, ct).ConfigureAwait(false);
                var active = guard.Ensure(waiting);
                Assert.True(active);
                Assert.Equal(1, calls);
            }

            var marked = await offers.NeedsRouteHoldAsync("office", ManagedText, ct).ConfigureAwait(false);
            Assert.True(marked);
            var held = guard.Ensure(marked);
            Assert.True(held);
            var connecting = offers.BeforeConnectAsync("office", ManagedText, null, ct);
            var timeout = TimeSpan.FromSeconds(5);
            await started.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
            Assert.Equal(0, lease.Releases);
            var routes = RouteSamples.Build();
            var reply = RouteSamples.Reply(routes);
            release.SetResult(reply);
            await connecting.ConfigureAwait(false);
            Assert.Equal(1, calls);
            Assert.Equal(0, lease.Releases);
            guard.Dispose();
            Assert.Equal(1, lease.Releases);
        }

        Assert.Equal(1, lease.Releases);

        IDisposable Open()
        {
            calls++;
            return lease;
        }
    }

    [Fact]
    public async Task GuardSkipsUnmanagedProfilesAndFailsClosedWithoutFilters()
    {
        var ct = TestContext.Current.CancellationToken;
        var offers = new ServerOffers(_store);
        const string external = "vless://89025c9d-283b-4b79-9c5f-954a9c16e802@node.example:443?encryption=none&security=none";
        foreach (var text in new[] { Text, external })
        {
            var required = await offers.NeedsRouteHoldAsync("other", text, ct).ConfigureAwait(false);
            Assert.False(required);
        }

        using var guard = new ServerRouteHold(() => null);
        var skipped = guard.Ensure(false);
        var denied = guard.Ensure(true);
        Assert.True(skipped);
        Assert.False(denied);
    }

    [Fact]
    public async Task CancelledImportReleasesTheTrafficHold()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancellation = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var offers = new ServerOffers(_store);
        var lease = new RouteLease();
        using var importing = new RouteApplication(_store, "office");
        using (var hold = new ServerRouteHold(() => lease))
        {
            var needed = offers.Importing("office");
            var held = hold.Ensure(needed);
            Assert.True(held);
            var pending = offers.WaitForImportAsync("office", cancellation.Token);
            Assert.False(pending.IsCompleted);
            await cancellation.CancelAsync().ConfigureAwait(false);
            await Assert.ThrowsAnyAsync<OperationCanceledException>(() => pending).ConfigureAwait(false);
        }

        Assert.Equal(1, lease.Releases);
    }

    private sealed class RouteLease : IDisposable
    {
        public int Releases { get; private set; }

        public void Dispose()
        {
            Releases++;
        }
    }
}
#pragma warning restore xUnit1030
