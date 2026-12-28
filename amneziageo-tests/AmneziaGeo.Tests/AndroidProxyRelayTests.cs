using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Android.Engine;
using AmneziaGeo.Routing;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class AndroidProxyRelayTests
{
    private const string Host = "video.example.test";
    private static readonly IPAddress Alternate = IPAddress.Parse("127.0.0.2");
    private static readonly IPAddress[] Previous = [IPAddress.Loopback];
    private static readonly IPAddress[] Replacement = [Alternate];

    [Fact]
    public Task CachedHost_MovesToNewAddressWhileOldSessionRemainsOpen()
    {
        return CheckReplacementAsync(Previous, Replacement, GeoRoutingPlan.Full, ProxyOutcome.Ok, 2);
    }

    [Fact]
    public Task CachedHost_TriesAllSavedAddressesBeforeLookingUpAgain()
    {
        var both = new[] { IPAddress.Loopback, Alternate };
        var empty = Array.Empty<IPAddress>();
        return CheckReplacementAsync(both, empty, GeoRoutingPlan.Full, ProxyOutcome.Ok, 1);
    }

    [Fact]
    public Task CachedHost_RetestsRouteOfNewAddress()
    {
        var plan = GeoRoutingPlan.Full with { DirectRoutes = ["127.0.0.1/32"], BlockRoutes = ["127.0.0.2/32"] };
        return CheckReplacementAsync(Previous, Replacement, plan, ProxyOutcome.Blocked, 2);
    }

    [Fact]
    public Task CachedHost_DoesNotRedialTheSameFailedAddress()
    {
        var plan = GeoRoutingPlan.Full with { FullTunnel = false };
        return CheckReplacementAsync(Previous, Previous, plan, ProxyOutcome.Failed, 2);
    }

    [Fact]
    public Task CachedHost_ConcurrentFailuresUseOneNewAnswer()
    {
        return CheckReplacementAsync(Previous, Replacement, GeoRoutingPlan.Full, ProxyOutcome.Ok, 2, true);
    }

    [Theory]
    [InlineData(Host, false, 1)]
    [InlineData("127.0.0.1", false, 0)]
    [InlineData(Host, true, 0)]
    public Task FreshAnswerLiteralOrCancellation_DoNotTriggerRefresh(string host, bool cancel, int queries)
    {
        return CheckFailureAsync(host, cancel, queries);
    }

    private static async Task CheckFailureAsync(string host, bool cancel, int queries)
    {
        using var cts = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        if (cancel)
        {
            cts.Cancel();
        }

        using var closed = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
        var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
        closed.Bind(endpoint);
        var port = ((IPEndPoint)closed.LocalEndPoint!).Port;
        var dns = new Resolver();
        using var relay = dns.BuildRelay(GeoRoutingPlan.Full);
        var result = await relay.ConnectAsync(host, port, cts.Token).ConfigureAwait(false);
        using var link = result.Link;
        Assert.Equal(ProxyOutcome.Failed, result.Outcome);
        Assert.Equal(queries, dns.Calls);
    }

    private static async Task CheckReplacementAsync(
        IPAddress[] previous,
        IPAddress[] replacement,
        GeoRoutingPlan plan,
        ProxyOutcome expected,
        int queries,
        bool concurrent = false)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(TestContext.Current.CancellationToken);
        timeout.CancelAfter(15000);
        var ct = timeout.Token;
        using var old = new TcpListener(IPAddress.Loopback, 0);
        old.Start();
        var port = ((IPEndPoint)old.LocalEndpoint).Port;
        using var next = new TcpListener(Alternate, port);
        next.Start();
        var dns = new Resolver { Answer = previous };
        using var relay = dns.BuildRelay(plan);
        var first = await relay.ConnectAsync(Host, port, ct).ConfigureAwait(false);
        using var original = first.Link;
        Assert.Equal(ProxyOutcome.Ok, first.Outcome);
        using var peer = await old.AcceptSocketAsync(ct).ConfigureAwait(false);
        old.Stop();
        dns.Answer = replacement;

        var attempts = expected == ProxyOutcome.Ok ? 3 : 1;
        var outcomes = new List<Task<ProxyOutcome>>();
        for (var i = 0; i < attempts; i++)
        {
            var task = ConnectAsync();
            outcomes.Add(task);
            if (!concurrent)
            {
                await task.ConfigureAwait(false);
            }
        }

        var results = await Task.WhenAll(outcomes).ConfigureAwait(false);
        Assert.All(results, outcome => Assert.Equal(expected, outcome));
        Assert.Equal(queries, dns.Calls);
        var listening = next.Pending();
        var accepted = expected == ProxyOutcome.Ok;
        Assert.Equal(accepted, listening);
        if (expected == ProxyOutcome.Failed)
        {
            Assert.Equal(2, dns.DirectAttempts);
        }

        Assert.NotNull(original);
        var data = new byte[] { 42 };
        var sent = await original.Socket.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
        Assert.Equal(1, sent);
        var buffer = new byte[1];
        var received = await peer.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
        Assert.Equal(1, received);
        Assert.Equal(data, buffer);

        async Task<ProxyOutcome> ConnectAsync()
        {
            var result = await relay.ConnectAsync(Host, port, ct).ConfigureAwait(false);
            using var link = result.Link;
            return result.Outcome;
        }
    }

    private sealed class Resolver
    {
        private int _calls;
        private int _directAttempts;

        public IPAddress[] Answer { get; set; } = [IPAddress.Loopback];
        public int Calls => Volatile.Read(ref _calls);
        public int DirectAttempts => Volatile.Read(ref _directAttempts);

        public ProxyRelay BuildRelay(GeoRoutingPlan plan)
        {
            return new ProxyRelay(plan, Protect, _ => { }, (op, ex) => throw new InvalidOperationException(op, ex),
                1, (_, _) => 1, null, null, ResolveAsync);
        }

        private bool Protect(int handle)
        {
            Interlocked.Increment(ref _directAttempts);
            return true;
        }

        private Task<IPAddress[]> ResolveAsync(string host, CancellationToken ct)
        {
            Interlocked.Increment(ref _calls);
            return Task.FromResult(Answer);
        }
    }
}
