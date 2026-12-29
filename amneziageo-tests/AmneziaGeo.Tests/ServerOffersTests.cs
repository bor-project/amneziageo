using System.Collections.Concurrent;
using System.Globalization;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// The servers of the configs are asked what they offer: an answer is kept, a server that answered nothing leaves the
/// kept offer alone, a server of another kind does not hold a connect back, and a speed run measures at the server of
/// the config where it offers that.
/// </summary>
public sealed partial class ServerOffersTests : IAsyncLifetime
{
    private const string Text = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ageo-offers-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_path);
        await _store.InitializeAsync();
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm", _path + ".secrets" })
        {
            try
            {
                File.Delete(file);
            }
            catch (IOException)
            {
            }
        }

        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task XrayProbeIgnoresAStoredWebSocketProxy()
    {
        var text = "vless://cda26884-b9cd-4ce2-9188-34ebb59560ab@node.example:443/?type=xhttp&security=reality";
        var transport = new ConfigTransport("one", true, WebSocketHost: "old-proxy.example", WebSocketPort: 8443);
        var ct = CancellationToken.None;
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var saved = await _store.GetConfigTransportAsync("one", ct).ConfigureAwait(false);
        var proxyEnabled = await ServerOffers.UsesProxyAsync(_store, "one", ct).ConfigureAwait(false);
        Assert.True(proxyEnabled);

        var endpoint = await ServerProbe.EndpointAsync(_store, "one", text, saved, ct).ConfigureAwait(false);

        var expected = ("node.example", 443);
        Assert.Equal(expected, endpoint);
    }

    [Fact]
    public async Task DirectAmneziaWgProbeUsesEchoInsteadOfTheTunnelPort()
    {
        var transport = new ConfigTransport("one", false);
        var ct = CancellationToken.None;
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);

        var endpoint = await ServerProbe.EndpointAsync(_store, "one", Text, transport, ct).ConfigureAwait(false);

        var expected = ("vpn.example", 0);
        Assert.Equal(expected, endpoint);
    }

    [Fact]
    public async Task OnlySuccessfulHelloNotifiesTheOwningTunnel()
    {
        var events = new List<string>();
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var answer = Offer(8446, expires);
        var reply = new HelloReply(answer, true);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(reply));
        offers.Received += events.Add;
        await offers.AskAsync("one", Text, CancellationToken.None).ConfigureAwait(false);
        reply = new HelloReply(null, false);
        await offers.AskAsync("one", Text, CancellationToken.None).ConfigureAwait(false);
        await offers.AskAsync("two", Text, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(["one"], events);
    }

    [Fact]
    public async Task ResetAndRefreshDeliversTheSavedDnsToTheRunningTunnel()
    {
        const string json = """
            {"server":"amneziageo","version":"1","client":"c","features":{"dns":{"mode":"routing","servers":["10.217.85.3"]}}}
            """;
        var answer = ServerOffer.Parse(json);
        var reply = new HelloReply(answer, true);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(reply));
        await ServerOfferStore.ResetAsync(_store, "one", CancellationToken.None).ConfigureAwait(false);
        var notified = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        offers.Received += name => notified.TrySetResult(name);
        offers.WarmFresh("one", Text, null, CancellationToken.None);
        var timeout = TimeSpan.FromSeconds(10);
        var config = await notified.Task.WaitAsync(timeout).ConfigureAwait(false);
        var offer = await ServerOfferStore.ReadAsync(_store, config, Text, CancellationToken.None).ConfigureAwait(false);
        var dns = offer.Dns();

        Assert.Equal("one", config);
        Assert.NotNull(dns);
        Assert.Equal(["10.217.85.3"], dns.Servers);
    }

    [Fact]
    public async Task AnAnswer_IsKeptAndASilenceLeavesIt()
    {
        var replies = new Queue<HelloReply>([new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true), new HelloReply(null, false)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));

        var first = await offers.AskAsync("office", Text, CancellationToken.None);
        var second = await offers.AskAsync("office", Text, CancellationToken.None);

        Assert.Equal(8446, first.WebSocketPort);
        Assert.Equal(8446, second.WebSocketPort);
        Assert.Equal(8446, (await offers.OfferAsync("office", Text, CancellationToken.None)).WebSocketPort);
    }

    [Fact]
    public async Task AServerThatAnswersNothingOfOursOnARefresh_TakesTheOfferBack()
    {
        var replies = new Queue<HelloReply>([new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true), new HelloReply(null, true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));

        await offers.AskAsync("office", Text, CancellationToken.None);
        await offers.AskEachAsync([("office", Text)], null, CancellationToken.None);

        Assert.False((await offers.OfferAsync("office", Text, CancellationToken.None)).Ours);
    }

    [Fact]
    public async Task AServerOfAnotherKind_IsAskedBehindTheConnect()
    {
        var held = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return asked == 1 ? Task.FromResult(new HelloReply(null, true)) : held.Task;
        });

        await offers.AskAsync("office", Text, CancellationToken.None);
        var connect = offers.BeforeConnectAsync("office", Text, null, CancellationToken.None);

        Assert.False((await connect.WaitAsync(TimeSpan.FromSeconds(10))).Ours);
        held.SetResult(new HelloReply(null, true));
    }

    [Fact]
    public async Task AServerOfOurs_IsTakenAsKeptAtTheConnect()
    {
        var later = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var asked = 0;
        var offers = new ServerOffers(_store, ask: (_, _) => Interlocked.Increment(ref asked) == 1
            ? Task.FromResult(new HelloReply(Offer(0, DateTimeOffset.UtcNow.AddMinutes(5)), true)) : later.Task);

        await offers.AskAsync("office", Text, CancellationToken.None);
        var offer = await offers.BeforeConnectAsync("office", Text, _ =>
        {
            changed.TrySetResult();
            return Task.CompletedTask;
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.Equal(0, offer.WebSocketPort);
        later.SetResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true));
        await changed.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(8446, (await offers.OfferAsync("office", Text, CancellationToken.None)).WebSocketPort);
    }

    [Fact]
    public async Task APassThatStillStands_IsTakenWithoutAskingAgain()
    {
        var asked = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            asked++;
            return Task.FromResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(asked == 1 ? 5 : 10)), true));
        });

        await offers.AskAsync("office", Text, CancellationToken.None);
        var speed = await offers.SpeedAsync("office", Text, CancellationToken.None);

        Assert.NotNull(speed);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task APassAboutToEnd_IsAskedForAgain()
    {
        var asked = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            asked++;
            return Task.FromResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddSeconds(asked == 1 ? 10 : 300)), true));
        });

        await offers.AskAsync("office", Text, CancellationToken.None);
        var speed = await offers.SpeedAsync("office", Text, CancellationToken.None);

        Assert.NotNull(speed);
        Assert.Equal(2, asked);
    }

    [Fact]
    public async Task AnAddressTheServerNames_BindsTheConfigToASubscription()
    {
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Named("r1"), true)));

        await offers.AskAsync("office", Text, CancellationToken.None);

        var subscription = Assert.Single(await _store.ListSubscriptionsAsync());
        var member = Assert.Single(await _store.ListSubscriptionMembersAsync(null));
        Assert.Equal("vpn.example", subscription.Name);
        Assert.Equal("https://vpn.example:51820/sub/abc", subscription.Url);
        Assert.True(subscription.FromHello);
        Assert.Equal("ab12", subscription.Pin);
        Assert.NotNull(subscription.CheckedAt);
        Assert.False(subscription.Stale);
        Assert.Equal(("vpn.example", "office"), (member.Subscription, member.ConfigName));
        Assert.Equal(SubscriptionMerge.KeyRemark(Text), member.Remark);
    }

    [Fact]
    public async Task AServerThatKeepsItsSubscriptionOff_SaysWhyOnTheSubscriptionUntilItHandsItOutAgain()
    {
        var replies = new Queue<HelloReply>([new HelloReply(Off("r1"), true), new HelloReply(Named("r1"), true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));

        var offer = await offers.AskAsync("office", Text, CancellationToken.None);
        var off = Assert.Single(await _store.ListSubscriptionsAsync());
        await offers.AskAsync("office", Text, CancellationToken.None);
        var back = Assert.Single(await _store.ListSubscriptionsAsync());

        Assert.Equal(("certificate-expired", "2026-10-20"), (offer.Subscription()!.Fault, offer.Subscription()!.Detail));
        Assert.Equal(("certificate-expired", "2026-10-20", string.Empty), (off.Fault, off.FaultDetail, off.Pin));
        Assert.Equal((string.Empty, string.Empty, "ab12"), (back.Fault, back.FaultDetail, back.Pin));
    }

    [Fact]
    public async Task AServerOfOursThatKeepsItsSubscriptionOff_IsAskedAgainWhenTheWindowOpens()
    {
        var replies = new Queue<HelloReply>([new HelloReply(Off("r1"), true), new HelloReply(Named("r1"), true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await offers.AskAsync("office", Text, CancellationToken.None);
        offers.Warm([("office", Text)], config =>
        {
            changed.TrySetResult(config);
            return Task.CompletedTask;
        });

        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(replies);
        Assert.Equal(string.Empty, Assert.Single(await _store.ListSubscriptionsAsync()).Fault);
    }

    [Fact]
    public async Task AServerOfOursThatKeepsItsSubscriptionOff_IsAskedAgainBehindTheConnect()
    {
        var replies = new Queue<HelloReply>([new HelloReply(Off("r1"), true), new HelloReply(Named("r1"), true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);

        await offers.AskAsync("office", Text, CancellationToken.None);
        var offer = await offers.BeforeConnectAsync("office", Text, config =>
        {
            changed.TrySetResult(config);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal("certificate-expired", offer.Subscription()!.Fault);
        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Empty(replies);
        Assert.Equal(string.Empty, Assert.Single(await _store.ListSubscriptionsAsync()).Fault);
    }

    [Fact]
    public async Task AnotherRevisionOfTheServer_MarksTheSubscriptionStale()
    {
        var replies = new Queue<HelloReply>([new HelloReply(Named("r1"), true), new HelloReply(Named("r2"), true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));

        await offers.AskAsync("office", Text, CancellationToken.None);
        await offers.AskAsync("office", Text, CancellationToken.None);

        Assert.True(Assert.Single(await _store.ListSubscriptionsAsync()).Stale);
        Assert.Equal(["vpn.example"], await SubscriptionBinding.StaleAsync(_store, CancellationToken.None));
    }

    [Fact]
    public async Task ASubscriptionAtTheAddress_TakesTheConfigIn()
    {
        await _store.SaveSubscriptionAsync(new Subscription("mine", "https://vpn.example:51820/sub/abc", Revision: "r0"));
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Named("r1"), true)));

        await offers.AskAsync("office", Text, CancellationToken.None);

        var subscription = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal("mine", Assert.Single(await _store.ListSubscriptionMembersAsync(null)).Subscription);
        Assert.False(subscription.FromHello);
        Assert.True(subscription.Stale);
    }

    [Fact]
    public async Task AConfigSubscribedElsewhere_KeepsItsSubscription()
    {
        await _store.SaveSubscriptionAsync(new Subscription("mine", "https://panel.example/sub/xyz"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("mine", SubscriptionMerge.KeyRemark(Text), "office"));
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Named("r1"), true)));

        await offers.AskAsync("office", Text, CancellationToken.None);

        var subscription = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal("https://panel.example/sub/xyz", subscription.Url);
        Assert.Equal(string.Empty, subscription.Offered);
    }

    [Fact]
    public async Task AnAddressThatMoved_IsFollowedByTheSubscriptionTheServerNamed()
    {
        var replies = new Queue<HelloReply>(
            [new HelloReply(Named("r1"), true), new HelloReply(Named("r1", "http://vpn.example:2096/sub/abc"), true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));

        await offers.AskAsync("office", Text, CancellationToken.None);
        await offers.AskAsync("office", Text, CancellationToken.None);

        Assert.Equal("http://vpn.example:2096/sub/abc", Assert.Single(await _store.ListSubscriptionsAsync()).Url);
    }

    [Fact]
    public async Task ABindingInTheBackground_NamesTheConfig()
    {
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Named("r1"), true)));

        offers.Warm([("office", Text)], config =>
        {
            changed.TrySetResult(config);
            return Task.CompletedTask;
        });

        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AServerOfOursThatFirstAnswers_NamesTheConfigWithoutAWebSocket()
    {
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Offer(0, DateTimeOffset.UtcNow.AddMinutes(5)), true)));

        offers.Warm([("office", Text)], config =>
        {
            changed.TrySetResult(config);
            return Task.CompletedTask;
        });

        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task AConfigNeverAsked_IsAskedInTheBackgroundAndGetsTheWebSocketOfItsServer()
    {
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true)));

        var asked = await offers.WarmUnaskedAsync(
            [("office", Text)],
            config =>
            {
                changed.TrySetResult(config);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(["office"], asked);
        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(8446, (await offers.OfferAsync("office", Text, CancellationToken.None)).WebSocketPort);
    }

    [Fact]
    public async Task AConfigAskedUnderItsText_AndOneWithoutKeys_AreLeftAlone()
    {
        var asked = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            Interlocked.Increment(ref asked);
            return Task.FromResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true));
        });
        await offers.AskAsync("office", Text, CancellationToken.None);

        var warmed = await offers.WarmUnaskedAsync([("office", Text), ("foreign", "[Interface]\nAddress = 10.0.0.2/32\n")], null, CancellationToken.None);

        Assert.Empty(warmed);
        Assert.Equal(1, asked);
    }

    [Fact]
    public async Task AConfigWhoseTextNamesOtherServices_IsAskedAgain()
    {
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true)));
        await offers.AskAsync("office", Text, CancellationToken.None);
        var moved = Text.Replace("51820", "51821", StringComparison.Ordinal);

        var asked = await offers.WarmUnaskedAsync(
            [("office", moved)],
            config =>
            {
                changed.TrySetResult(config);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(["office"], asked);
        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
    }

    [Fact]
    public async Task TheServersAskedTogether_AreAllWaitedForAndAFailureStaysWithItsConfig()
    {
        var offers = new ServerOffers(_store, ask: (point, _) => point.Host == "down.example"
            ? throw new HttpRequestException("down")
            : Task.FromResult(new HelloReply(Named("r1"), true)));
        var named = new ConcurrentQueue<string>();

        await offers.AskEachAsync(
            [("office", Text), ("broken", Text.Replace("vpn.example", "down.example", StringComparison.Ordinal))],
            config =>
            {
                named.Enqueue(config);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(["office"], named.ToArray());
        Assert.Equal("https://vpn.example:51820/sub/abc", Assert.Single(await _store.ListSubscriptionsAsync()).Url);
    }

    [Fact]
    public async Task FirstConnectDoesNotWaitForAnUnansweredHello()
    {
        var requested = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var reply = new TaskCompletionSource<HelloReply>(TaskCreationOptions.RunContinuationsAsynchronously);
        var applied = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            requested.TrySetResult();
            return reply.Task;
        });

        var cached = await offers.BeforeConnectAsync("office", Text, _ =>
        {
            applied.TrySetResult();
            return Task.CompletedTask;
        }, CancellationToken.None).WaitAsync(TimeSpan.FromSeconds(10));

        Assert.False(cached.Ours);
        await requested.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.False(applied.Task.IsCompleted);
        reply.SetResult(new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true));
        await applied.Task.WaitAsync(TimeSpan.FromSeconds(10));
        Assert.Equal(8446, (await offers.OfferAsync("office", Text, CancellationToken.None)).WebSocketPort);
    }

    [Fact]
    public async Task AConfigWhoseServerNeverAnswered_IsAskedAgainInTheBackground()
    {
        var changed = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        var replies = new Queue<HelloReply>([new HelloReply(null, false), new HelloReply(Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5)), true)]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(replies.Dequeue()));
        await offers.AskAsync("office", Text, CancellationToken.None);

        var asked = await offers.WarmUnaskedAsync(
            [("office", Text)],
            config =>
            {
                changed.TrySetResult(config);
                return Task.CompletedTask;
            },
            CancellationToken.None);

        Assert.Equal(["office"], asked);
        Assert.Equal("office", await changed.Task.WaitAsync(TimeSpan.FromSeconds(10)));
        Assert.Equal(8446, (await offers.OfferAsync("office", Text, CancellationToken.None)).WebSocketPort);
    }

    [Fact]
    public async Task TheFirstSilenceOfAServer_IsNotedOnce()
    {
        var notes = new ConcurrentQueue<string>();
        var offers = new ServerOffers(_store, (message, _) => notes.Enqueue(message), (_, _) => Task.FromResult(new HelloReply(null, false)));

        await offers.AskAsync("office", Text, CancellationToken.None);
        await offers.AskAsync("office", Text, CancellationToken.None);

        Assert.Equal(["office: the services at vpn.example:51820 did not answer; they are asked again before the next connects"], notes.ToArray());
    }

    [Fact]
    public void TheUpload_GoesToTheServerOfTheConfigUnlessAnotherIsChosen()
    {
        var offer = Offer(8446, DateTimeOffset.UtcNow.AddMinutes(5));

        Assert.Equal(("https://my.example/up", false), ServerOffers.Upload("https://my.example/up", offer, ProbePaths.Auto));
        Assert.Equal(("https://10.9.1.1:8446/api/speed/up?ticket=t", true), ServerOffers.Upload(string.Empty, offer, ProbePaths.Tunnel));
        Assert.Equal(("https://vpn.example:8446/api/speed/up?ticket=t", true), ServerOffers.Upload(string.Empty, offer, ProbePaths.Bypass));
        Assert.Equal((string.Empty, false), ServerOffers.Upload(string.Empty, ServerOffer.None, ProbePaths.Auto));
        Assert.Equal("https://10.9.1.1:8446/api/speed/down?ticket=t", ServerOffers.Download(offer, true));
        Assert.Equal(string.Empty, ServerOffers.Download(null, false));
    }

    [Fact]
    public async Task ASelectedProxyWithoutInsidePathKeepsItsCachedOfferAndRejectsDirectRefresh()
    {
        await _store.SetConfigTransportAsync(new ConfigTransport("office", true));
        var cached = Fronted(8446, "first");
        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(Text)!, cached, DateTimeOffset.UtcNow).ConfigureAwait(false);
        var asked = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            asked++;
            return Task.FromResult(new HelloReply(Fronted(8447, "second"), true));
        });
        Assert.Equal(8446, (await offers.BeforeConnectAsync("office", Text, null, CancellationToken.None).ConfigureAwait(false)).WebSocketPort);
        var error = await Assert.ThrowsAsync<TransportProxyFault>(() => offers.FrontAsync("office", Text, CancellationToken.None)).ConfigureAwait(false);
        Assert.Equal("proxy-service-unavailable", error.Code);
        Assert.Equal(0, asked);
        Assert.Equal("first", (await offers.OfferAsync("office", Text, CancellationToken.None).ConfigureAwait(false)).WebSocketPath);
    }

    [Theory]
    [InlineData("10.217.85.5/32", "10.217.85.1", "10.217.85.0/24", "http://10.217.85.1:17851")]
    [InlineData("fd00:1::5/128", "fd00:1::1", "fd00:1::/64", "http://[fd00:1::1]:17851")]
    public async Task ColdProxyAsksTheConfiguredGatewayInsideItsTunnel(
        string address,
        string dns,
        string network,
        string origin)
    {
        var text = $"[Interface]\nAddress = {address}\nDNS = 1.1.1.1, {dns}\nPrivateKey = a\n"
            + $"[Peer]\nPublicKey = b\nAllowedIPs = {network}\nEndpoint = vpn.example:17851\n";
        var transport = new ConfigTransport("office", true, AllowSignal: false) { ServicesPort = 17852 };
        await _store.SetConfigTransportAsync(transport).ConfigureAwait(false);
        var reply = ServerOffer.Parse("""
            {"server":"amneziageo","version":"2","client":"office","features":{"disconnect":{"port":28561,"allowed":true}}}
            """);
        var hello = new HelloReply(reply, true);
        var requests = new List<ServiceTarget>();
        var offers = new ServerOffers(
            _store,
            ask: (_, _) => throw new InvalidOperationException("Unexpected external hello."),
            carried: name => name == "office",
            insidePath: (name, ip, _) => Task.FromResult(name == "office" && ip.ToString() == dns),
            askConfined: (_, point, _) =>
            {
                requests.Add(point);
                return Task.FromResult(hello);
            });
        await ServerOfferStore.ResetAsync(_store, "office", CancellationToken.None).ConfigureAwait(false);
        var result = await offers.AskAsync("office", text, CancellationToken.None).ConfigureAwait(false);
        var sent = Assert.Single(requests);
        Assert.True(sent.InsideTunnel);
        Assert.Equal(origin, sent.Origin);
        Assert.Equal("vpn.example", sent.Host);
        Assert.False(sent.TakesSignal);
        Assert.True(result.SignalAllowed);
        var kept = await offers.OfferAsync("office", text, CancellationToken.None).ConfigureAwait(false);
        Assert.True(kept.SignalAllowed);
    }

    [Theory]
    [InlineData("10.217.85.1", false)]
    [InlineData("10.217.85.2", true)]
    [InlineData("10.217.85.5", true)]
    [InlineData("8.8.8.8", true)]
    public async Task AColdProxySkipsUnroutedOrUnrelatedResolvers(
        string dns,
        bool reachable)
    {
        var text = $"[Interface]\nAddress = 10.217.85.5/32\nDNS = {dns}\nPrivateKey = a\n"
            + "[Peer]\nPublicKey = b\nAllowedIPs = 10.217.85.0/24\nEndpoint = vpn.example:17851\n";
        var transport = new ConfigTransport("office", true);
        await _store.SetConfigTransportAsync(transport).ConfigureAwait(false);
        var unknown = new HelloReply(null, false);
        var offers = new ServerOffers(
            _store,
            ask: (_, _) => throw new InvalidOperationException("Unexpected external hello."),
            carried: _ => true,
            insidePath: (_, _, _) => Task.FromResult(reachable),
            askConfined: (_, point, _) =>
            {
                Assert.Empty(point.Origin);
                Assert.True(point.InsideTunnel);
                return Task.FromResult(unknown);
            });
        var error = await Assert.ThrowsAsync<TransportProxyFault>(
            () => offers.AskAsync("office", text, CancellationToken.None)).ConfigureAwait(false);
        Assert.Equal("proxy-service-unavailable", error.Code);
    }

    [Fact]
    public async Task AProxyUsesATunnelConfinedFreshHelloAfterCacheReset()
    {
        await _store.SetConfigTransportAsync(new ConfigTransport("office", true));
        await ServerOfferStore.ResetAsync(_store, "office", CancellationToken.None);
        var asked = new TaskCompletionSource<ServiceTarget>(TaskCreationOptions.RunContinuationsAsynchronously);
        var read = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var outside = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            Interlocked.Increment(ref outside);
            return Task.FromResult(new HelloReply(null, false));
        }, carried: _ => true, askConfined: (_, point, _) =>
        {
            asked.TrySetResult(point);
            return Task.FromResult(new HelloReply(Fronted(8446, "first"), true));
        });

        offers.WarmFresh("office", Text, _ =>
        {
            read.TrySetResult();
            return Task.CompletedTask;
        }, CancellationToken.None);
        var target = await asked.Task.WaitAsync(TimeSpan.FromSeconds(10));
        await read.Task.WaitAsync(TimeSpan.FromSeconds(10));

        Assert.True(target.InsideTunnel);
        Assert.Equal("vpn.example", target.Host);
        Assert.Equal(0, Volatile.Read(ref outside));
        Assert.Equal(8446, (await offers.OfferAsync("office", Text, CancellationToken.None)).WebSocketPort);
    }

    [Theory]
    [InlineData("vpn.example", 443, "b", true)]
    [InlineData("relay.example", 443, "b", false)]
    [InlineData("vpn.example", 8443, "b", false)]
    [InlineData("vpn.example", 443, "a-different-key", false)]
    public async Task AProxyWithoutAnInsideHello_UsesOnlyTheRunningWebSocketAtTheSameServiceAddress(
        string frontHost, int frontPort, string serverKey, bool allowed)
    {
        const string text = "# AmneziaGeo Services = 443\n" + Text;
        await _store.SetConfigTransportAsync(new ConfigTransport("office", true)).ConfigureAwait(false);
        var front = new RunningProxyFront("front", "websocket", frontHost, frontPort, "/", false, "");
        var running = new RunningTransportProxy(null, "vpn.example", 51820, serverKey, front);
        var calls = new List<ServiceTarget>();
        var offer = ServerOffer.Parse("""
            {"server":"amneziageo","version":"2","client":"office","features":{"disconnect":{"port":28561,"allowed":true}}}
            """);
        var offers = new ServerOffers(_store, ask: (_, _) => throw new InvalidOperationException("Unexpected direct hello."),
            carried: _ => true, askConfined: (_, _, _) => Task.FromResult(new HelloReply(null, false)),
            askManual: (target, _) =>
            {
                calls.Add(target);
                return Task.FromResult(new HelloReply(offer, true));
            },
            runningProxy: _ => running);

        if (!allowed)
        {
            var fault = await Assert.ThrowsAsync<TransportProxyFault>(() => offers.AskAsync("office", text, CancellationToken.None))
                .ConfigureAwait(false);
            Assert.Equal("proxy-service-unavailable", fault.Code);
            Assert.Empty(calls);
            return;
        }

        Assert.True((await offers.AskAsync("office", text, CancellationToken.None).ConfigureAwait(false)).SignalAllowed);
        var requested = Assert.Single(calls);
        Assert.Equal("vpn.example", requested.Host);
        Assert.Equal(443, requested.Port);
        Assert.False(requested.InsideTunnel);
        Assert.True((await offers.OfferAsync("office", text, CancellationToken.None).ConfigureAwait(false)).SignalAllowed);
    }

    [Fact]
    public async Task AChangedRoutingRevisionClearsTheOldEndpointAndKeepsTheVerifiedOffer()
    {
        var before = new string('a', 64);
        var after = new string('b', 64);
        var config = "office";
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Routing(after), true)));
        await ServerOfferStore.WriteAsync(_store, config, ConfigServices.Target(Text)!, Routing(before), DateTimeOffset.UtcNow);
        await _store.SetSettingAsync(ServerOfferStore.EndpointKey(config), "192.0.2.10");
        var generation = ServerOfferStore.CacheGeneration(_store, config);
        var notified = new List<string>();

        await offers.AskEachAsync([(config, Text)], name =>
        {
            notified.Add(name);
            return Task.CompletedTask;
        }, CancellationToken.None);

        Assert.Equal([config], notified);
        Assert.Null(await _store.GetSettingAsync(ServerOfferStore.EndpointKey(config)));
        Assert.True(ServerOfferStore.CacheGeneration(_store, config) > generation);
        Assert.Equal(after, (await offers.OfferAsync(config, Text, CancellationToken.None)).RoutingRevision);

        static ServerOffer Routing(string revision) => new("2", "office",
            new Dictionary<string, System.Text.Json.JsonElement>
            {
                [ServerOffer.RoutingFeature] = System.Text.Json.JsonSerializer.SerializeToElement(new
                {
                    revision,
                    port = 51820,
                    from = new[] { "10.8.0.1" },
                }),
            });
    }

    [Fact]
    public async Task AVerifiedInsidePathCanWithdrawTheLegacyFrontWithoutExternalHello()
    {
        await _store.SetConfigTransportAsync(new ConfigTransport("office", true));
        var first = Fronted(8446, "first");
        var features = first.Features.ToDictionary(one => one.Key, one => one.Value);
        features[ServerOffer.InsideFeature] = System.Text.Json.JsonSerializer.SerializeToElement(new { origin = "http://10.8.0.1:8443" });
        var cached = new ServerOffer(first.Version, first.Client, features);
        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(Text)!, cached, DateTimeOffset.UtcNow).ConfigureAwait(false);
        var outside = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            outside++;
            return Task.FromResult(new HelloReply(null, false));
        }, carried: _ => true, insidePath: (_, _, _) => Task.FromResult(true),
            askConfined: (_, point, _) =>
            {
                Assert.True(point.InsideTunnel);
                Assert.Equal("http://10.8.0.1:8443", point.Origin);
                return Task.FromResult(new HelloReply(Fronted(0, ""), true));
            });
        Assert.Null(await offers.FrontAsync("office", Text, CancellationToken.None).ConfigureAwait(false));
        Assert.Equal(0, outside);
    }

    [Fact]
    public async Task AConfigNotCarriedInsideAWebSocket_HasNoFront()
    {
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(Fronted(8446, "first"), true)));

        var unset = await offers.FrontAsync("office", Text, CancellationToken.None);
        await _store.SetConfigTransportAsync(new ConfigTransport("office", false));
        var off = await offers.FrontAsync("office", Text, CancellationToken.None);

        Assert.Null(unset);
        Assert.Null(off);
    }

    [Fact]
    public async Task AChangedUploadAuthorityNotifiesTheProbeScreen()
    {
        var expires = DateTimeOffset.UtcNow.AddMinutes(5);
        var first = Offer(8446, expires);
        var firstPayload = first.ToPayload();
        var nextPayload = firstPayload.Replace("vpn.example:8446/api/speed/", "vpn.example:9443/api/speed/", StringComparison.Ordinal);
        var next = ServerOffer.Parse(nextPayload);
        var renewedPayload = nextPayload.Replace("ticket=t", "ticket=new", StringComparison.Ordinal);
        var renewed = ServerOffer.Parse(renewedPayload);
        var replies = new Queue<ServerOffer>([first, next, renewed]);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(replies.Dequeue(), true)));
        var events = new List<string>();
        Task Changed(string config)
        {
            events.Add(config);
            return Task.CompletedTask;
        }

        Assert.True(first.Settles(next));
        await offers.AskEachAsync([("office", Text)], Changed, CancellationToken.None).ConfigureAwait(false);
        events.Clear();
        await offers.AskEachAsync([("office", Text)], Changed, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(["office"], events);
        var held = await offers.OfferAsync("office", Text, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal("vpn.example:9443", ProbeOffer.ReadUploadAuthority(held));

        events.Clear();
        await offers.AskEachAsync([("office", Text)], Changed, CancellationToken.None).ConfigureAwait(false);
        Assert.Empty(events);
    }

    private static ServerOffer Fronted(int port, string path)
    {
        var websocket = port > 0
            ? "\"websocket\":{\"port\":" + port.ToString(CultureInfo.InvariantCulture) + ",\"path\":\"" + path + "\"},"
            : string.Empty;

        const string answer = """{"server":"amneziageo","version":"1","client":"c","features":{WEBSOCKET"routing":{"allowed":true}}}""";

        return ServerOffer.Parse(answer.Replace("WEBSOCKET", websocket, StringComparison.Ordinal));
    }

    private static ServerOffer Named(string revision, string url = "https://vpn.example:51820/sub/abc")
    {
        const string answer = """{"server":"amneziageo","version":"1","client":"c","features":{"subscription":{"url":"URL","revision":"REVISION","pin":"ab12"}}}""";

        return ServerOffer.Parse(answer.Replace("URL", url, StringComparison.Ordinal).Replace("REVISION", revision, StringComparison.Ordinal));
    }

    private static ServerOffer Off(string revision)
    {
        const string answer = """{"server":"amneziageo","version":"1","client":"c","features":{"subscription":{"url":"https://vpn.example:51820/sub/abc","revision":"REVISION","pin":"","fault":"certificate-expired","detail":"2026-10-20"}}}""";

        return ServerOffer.Parse(answer.Replace("REVISION", revision, StringComparison.Ordinal));
    }

    private static ServerOffer Offer(int port, DateTimeOffset expires)
    {
        var websocket = port > 0 ? "\"websocket\":{\"port\":" + port.ToString(CultureInfo.InvariantCulture) + "}," : string.Empty;
        var stamp = expires.ToString("O", CultureInfo.InvariantCulture);

        const string answer = """{"server":"amneziageo","version":"1","client":"c","features":{WEBSOCKET"speed":{"inside":{"down":"https://10.9.1.1:8446/api/speed/down?ticket=t","up":"https://10.9.1.1:8446/api/speed/up?ticket=t"},"outside":{"down":"https://vpn.example:8446/api/speed/down?ticket=t","up":"https://vpn.example:8446/api/speed/up?ticket=t"},"limit":1,"expires":"STAMP"}}}""";

        return ServerOffer.Parse(answer.Replace("WEBSOCKET", websocket, StringComparison.Ordinal).Replace("STAMP", stamp, StringComparison.Ordinal));
    }
}
