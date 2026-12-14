using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    private sealed class ResetStream : MemoryStream
    {
        public override ValueTask<int> ReadAsync(Memory<byte> buffer, CancellationToken cancellationToken = default)
        {
            var reset = new SocketException((int)SocketError.ConnectionReset);
            return ValueTask.FromException<int>(new IOException("Connection reset", reset));
        }
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task MirrorUpdatesBothMembersWhenOriginClosesDuringTlsHandshake(bool reset)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var one = source.Catalog(2, "one");
        var two = source.Catalog(3, "two");
        await RememberAsync(source, one, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, two, "two", ct).ConfigureAwait(false);
        using var client = new HttpClient();
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance,
            (_, _) => ValueTask.FromResult<Stream>(reset ? new ResetStream() : new MemoryStream()));
        var reader = new SubscriptionRefresher(http, _store, _library)
        {
            ReadLinked = (address, bytes, _) =>
            {
                Assert.Equal(Publisher.Address, address.AbsoluteUri);
                var pass = LinkedProfileReader.Verify<ProfilePass>(JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!, one)!;
                var reply = pass.Member == one.Member ? source.Response(one, "one") : source.Response(two, "two");
                return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(reply, Wire));
            },
        };

        var result = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);

        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.Updated);
        Assert.Equal(["one", "two"], _library.Names);
        foreach (var name in _library.Names)
        {
            Assert.Contains("PersistentKeepalive = 15", _library.Text(name));
            Assert.Contains("PrivateKey = " + ClientKey(name), _library.Text(name));
            Assert.Contains("PresharedKey = " + ClientKey("psk-" + name), _library.Text(name));
        }

        Assert.Empty((await Stored().ConfigureAwait(false)).LastError);
    }

    [Fact]
    public async Task UnavailableMirrorAfterTlsDisconnectKeepsTheOriginalProfiles()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        await RememberAsync(source, source.Catalog(2, "one"), "one", ct).ConfigureAwait(false);
        using var client = new HttpClient();
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance, (_, _) => ValueTask.FromResult<Stream>(new MemoryStream()));
        var calls = 0;
        var reader = new SubscriptionRefresher(http, _store, _library)
        {
            ReadLinked = (_, _, _) =>
            {
                calls++;
                throw new HttpRequestException("offline");
            },
        };

        var result = await reader.CheckAsync(Fresh(), ct).ConfigureAwait(false);

        Assert.Equal(1, calls);
        Assert.Equal(SubscriptionEntry.ConnectionInterrupted, result.Error);
        Assert.Equal(result.Error, (await Stored().ConfigureAwait(false)).LastError);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }

    [Fact]
    public async Task MirrorIsNotAskedWhenTheOriginCertificateIsRejected()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        await RememberAsync(source, source.Catalog(2, "one"), "one", ct).ConfigureAwait(false);
        using var origin = new TlsPanel(name: "example.net");
        using var client = new HttpClient();
        using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance, async (_, token) =>
        {
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, origin.Port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        });
        var reader = new SubscriptionRefresher(http, _store, _library)
        {
            ReadLinked = (_, _, _) => throw new InvalidOperationException("unexpected mirror access"),
        };

        var result = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);

        Assert.Equal("the certificate of the server is not trusted by this device", result.Error);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
        Assert.Equal(0, origin.Served);
    }

    [Fact]
    public async Task MirrorChecksRedirectsAndUsesOnlyTheAuthorizedHttpsEndpoints()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var body = JsonSerializer.Serialize(source.Response(nodes, "one"), Wire);
        using var target = new TlsPanel(name: "second.example.net", body: body);
        using var redirect = new TlsPanel(name: "mirror.example.net", status: 307)
        {
            Redirect = new Uri("https://unknown.example.net/redirection"),
        };
        var hosts = new List<string>();
        using var http = new GeoHttp(new HttpClient(), NullLogger<GeoHttp>.Instance, async (context, token) =>
        {
            var host = context.DnsEndPoint.Host;
            hosts.Add(host);
            var port = host switch
            {
                "example.net" => throw new SocketException((int)SocketError.ConnectionRefused),
                "mirror.example.net" => redirect.Port,
                "second.example.net" => target.Port,
                _ => throw new InvalidOperationException("unexpected redirect"),
            };
            var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            await socket.ConnectAsync(IPAddress.Loopback, port, token).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }, [redirect.Root, target.Root]);
        var result = await new SubscriptionRefresher(http, _store, _library).RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("one", Assert.Single(result.Rewritten));
        Assert.Equal(["example.net", "mirror.example.net", "second.example.net"], hosts);
        Assert.Equal(1, redirect.Served);
        Assert.Equal(1, target.Served);
    }

    [Fact]
    public async Task PrimarySubscriptionRefusesRedirectWithOrWithoutPin()
    {
        var ct = TestContext.Current.CancellationToken;
        using var foreign = new TlsPanel(body: Body(Config("unexpected")));
        using var origin = new TlsPanel(status: 307) { Redirect = new Uri(foreign.Url("/sub/other")) };
        using var http = new GeoHttp(new HttpClient(), NullLogger<GeoHttp>.Instance, roots: [origin.Root, foreign.Root]);
        var reader = new SubscriptionRefresher(http, _store, _library);
        foreach (var pin in new[] { origin.Pin, string.Empty })
        {
            await Assert.ThrowsAsync<HttpRequestException>(() => reader.FetchAsync(origin.Url("/sub/id"), pin, ct)).ConfigureAwait(false);
        }

        Assert.Equal(2, origin.Served);
        Assert.Equal(0, foreign.Served);
    }

    [Fact]
    public async Task MirrorRevocationDuringRefreshStopsBeforeWritingAnyMember()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var one = source.Catalog(2, "one");
        var two = source.Catalog(3, "two");
        await RememberAsync(source, one, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, two, "two", ct).ConfigureAwait(false);
        var reader = Reader(async (_, bytes, token) =>
        {
            var pass = LinkedProfileReader.Verify<ProfilePass>(JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!, one)!;
            if (pass.Member == two.Member)
            {
                var revoked = source.Offer(two with { Revision = two.Revision + 1, Nodes = [] });
                await ServerOfferStore.WriteAsync(_store, "two", ConfigServices.Target(_library.Text("two"))!, revoked,
                    DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            }

            return JsonSerializer.SerializeToUtf8Bytes(pass.Member == one.Member
                ? source.Response(one, "one") : source.Response(two, "two"), Wire);
        });

        var result = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.Equal("configuration-update-stale", result.Error);
        Assert.Empty(result.Rewritten);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
        Assert.Equal(Publisher.Text("two"), _library.Text("two"));
    }

    [Fact]
    public async Task MirrorAllOfflineRecordsFailureAndKeepsTheNextAttemptAvailable()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var calls = 0;
        var reader = Reader((_, _, _) =>
        {
            calls++;
            throw new HttpRequestException("offline");
        });

        var outcome = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.False(outcome.Ok);
        Assert.Equal(2, calls);
        Assert.Equal(outcome.Error, (await Stored().ConfigureAwait(false)).LastError);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
        var retry = Reader((_, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire)));
        Assert.True((await retry.CheckAsync(await Stored().ConfigureAwait(false), ct).ConfigureAwait(false)).Ok);
        Assert.Empty((await Stored().ConfigureAwait(false)).LastError);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }

    [Fact]
    public async Task MirrorDoesNotUseAnUnrelatedRoleOrARevokedAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var next = nodes with { Revision = nodes.Revision + 1, Nodes = [nodes.Nodes[1] with { Role = "amnezia" }] };
        await ServerOfferStore.WriteAsync(_store, "one", ConfigServices.Target(_library.Text("one"))!, source.Offer(next),
            DateTimeOffset.UtcNow, ct).ConfigureAwait(false);
        var reader = Reader((_, _, _) => throw new InvalidOperationException("unexpected mirror access"));
        var result = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, result.Error);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }

    [Fact]
    public async Task MirrorCannotBeUndoneByThePreviousFullResponse()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var subscription = Fresh() with { Revision = "v1" };
        await _store.SaveSubscriptionAsync(subscription, ct).ConfigureAwait(false);
        var reader = Reader((_, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire)));
        Assert.True((await reader.RefreshAsync(subscription, ct).ConfigureAwait(false)).Ok);
        var current = _library.Text("one");
        _feed.Status = HttpStatusCode.OK;
        _feed.Body = Body(Publisher.Text("one"));
        _feed.Tag = "v1";
        Assert.Equal("configuration-update-stale", (await reader.RefreshAsync(subscription, ct).ConfigureAwait(false)).Error);
        Assert.Equal(current, _library.Text("one"));
        _feed.Tag = "v3";
        _feed.Body = Body(Publisher.Text("one").Replace("example.net:51821", "new.example.net:443", StringComparison.Ordinal));
        var result = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Contains("new.example.net:443", _library.Text("one"));
        Assert.Single(_library.Names);
    }

    [Fact]
    public async Task MirrorRevokedBetweenAttemptsDoesNotReceiveThePass()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var calls = 0;
        var reader = Reader(async (_, _, token) =>
        {
            calls++;
            var revoked = source.Offer(nodes with { Revision = nodes.Revision + 1, Nodes = [] });
            await ServerOfferStore.WriteAsync(_store, "one", ConfigServices.Target(_library.Text("one"))!, revoked,
                DateTimeOffset.UtcNow, token).ConfigureAwait(false);
            throw new HttpRequestException("offline");
        });

        Assert.False((await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false)).Ok);
        Assert.Equal(1, calls);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }

    [Fact]
    public async Task MirrorCancellationDoesNotContinueOrApplyThePreviousReply()
    {
        var ct = TestContext.Current.CancellationToken;
        using var cancel = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var calls = 0;
        var reader = Reader((_, _, _) =>
        {
            calls++;
            cancel.Cancel();
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire));
        });

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => reader.RefreshAsync(Fresh(), cancel.Token)).ConfigureAwait(false);
        Assert.Equal(1, calls);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }

    private static LinkedNodes WithSecondMirror(LinkedNodes catalog)
    {
        var other = catalog.Nodes[0] with { Server = Guid.NewGuid(), Host = "second.example.net" };
        return catalog with { Nodes = [catalog.Nodes[0], other] };
    }

    [Fact]
    public async Task MirrorTimeoutLeavesTimeForTheNextAuthorizedAddress()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var calls = new List<string>();
        var reader = new SubscriptionRefresher(SubscriptionHttp.For(_feed),
            _store, _library, TimeSpan.FromSeconds(2))
        {
            ReadLinked = async (uri, bytes, token) =>
            {
                calls.Add(uri.Host);
                if (uri.AbsoluteUri == Publisher.Address)
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, token).ConfigureAwait(false);
                }

                token.ThrowIfCancellationRequested();
                var pass = LinkedProfileReader.Verify<ProfilePass>(JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!, nodes);
                Assert.Equal(nodes.Nodes[1].Server, pass!.Recipient);
                return JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire);
            },
        };

        var outcome = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.True(outcome.Ok, outcome.Error);
        Assert.Equal(["mirror.example.net", "second.example.net"], calls);
        Assert.Equal("one", Assert.Single(outcome.Rewritten));
        Assert.Equal(Fresh().Url, (await Stored().ConfigureAwait(false)).Url);
    }

    [Fact]
    public async Task MirrorChoosesNewestRevisionAndKeepsItAfterRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = WithSecondMirror(source.Catalog(2, "one"));
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var first = source.Response(nodes, "one", 1);
        var last = source.Response(nodes, "one", 2, port: 52345);
        var reader = Reader((uri, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(
            uri.AbsoluteUri == Publisher.Address ? first : last, Wire)));
        Assert.True((await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false)).Ok);
        var text = _library.Text("one");
        Assert.Contains("vpn2.example.net:52345", text);

        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync().ConfigureAwait(false);
        foreach (var rejected in new[] { first, source.Response(nodes, "one", 2, port: 12345) })
        {
            var next = Reader((_, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(rejected, Wire)));
            var result = await next.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
            Assert.False(result.Ok);
            Assert.Equal(text, _library.Text("one"));
            Assert.Equal(result.Error, (await Stored().ConfigureAwait(false)).LastError);
        }
    }

    [Fact]
    public async Task MirrorConflictAtSameRevisionLeavesBothMembersUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var one = WithSecondMirror(source.Catalog(2, "one"));
        var two = WithSecondMirror(source.Catalog(3, "two"));
        await RememberAsync(source, one, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, two, "two", ct).ConfigureAwait(false);
        var reader = Reader((uri, bytes, _) =>
        {
            var pass = LinkedProfileReader.Verify<ProfilePass>(JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!, one)!;
            var response = pass.Member == 2 ? source.Response(one, "one")
                : source.Response(two, "two", port: uri.AbsoluteUri == Publisher.Address ? 50001 : 50002);
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response, Wire));
        });

        var result = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.False(result.Ok);
        Assert.Empty(result.Rewritten);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
        Assert.Equal(Publisher.Text("two"), _library.Text("two"));
    }

    [Fact]
    public async Task MirrorCannotMixTwoSubscriptionsWithTheSameUrl()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var one = source.Catalog(2, "one");
        var two = source.Catalog(3, "two") with { Subscription = new string('b', 64) };
        await RememberAsync(source, one, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, two, "two", ct).ConfigureAwait(false);
        var reader = Reader((_, bytes, _) =>
        {
            var pass = LinkedProfileReader.Verify<ProfilePass>(JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!, one)!;
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(pass.Member == 2
                ? source.Response(one, "one") : source.Response(two, "two"), Wire));
        });
        var result = await reader.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.False(result.Ok);
        Assert.Empty(result.Rewritten);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task PartialOriginCannotRemoveAProfile(bool range)
    {
        var ct = TestContext.Current.CancellationToken;
        _feed.Body = Body(Config("one"), Config("two"));
        Assert.Equal(2, (await _refresher.RefreshAsync(Fresh(), ct).ConfigureAwait(false)).Added);
        _feed.Status = range ? HttpStatusCode.PartialContent : HttpStatusCode.OK;
        _feed.Body = Link(Config("one")) + (range ? "" : "\nvpn://broken");
        Assert.False((await _refresher.CheckAsync(Fresh(), ct).ConfigureAwait(false)).Ok);
        Assert.False((await _refresher.RefreshAsync(Fresh(), ct).ConfigureAwait(false)).Ok);
        Assert.Empty(_library.Dropped);
        Assert.Equal(2, _library.Names.Count);
    }
}

internal static class SubscriptionHttp
{
    internal static GeoHttp For(HttpMessageHandler feed)
    {
        var client = new HttpClient(feed);
        return new GeoHttp(client, NullLogger<GeoHttp>.Instance) { SubscriptionTransport = client };
    }
}
