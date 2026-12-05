using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// A config proves its keys to the services of its server and reads what they offer: the token counts the proof the
/// server counts, the sealed answer opens under the same keys and nonce alone, and the offer is kept per config for
/// the services its text asks.
/// </summary>
public sealed class ServerOfferTests : IAsyncLifetime
{
    private const string Answer = """{"server":"amneziageo","version":"0.0.1.0","client":"sticky","features":{"websocket":{"port":8446},"routing":{"allowed":false},"speed":{"inside":{"down":"https://10.9.1.1:8446/api/speed/down?ticket=t","up":"https://10.9.1.1:8446/api/speed/up?ticket=t"},"outside":{"down":"https://vpn.example:8446/api/speed/down?ticket=t","up":"https://vpn.example:8446/api/speed/up?ticket=t"},"limit":104857600,"expires":"2030-01-01T00:00:00+00:00"}}}""";

    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ageo-offer-{Guid.NewGuid():N}.db");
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
        foreach (var file in new[] { _path, _path + "-wal", _path + "-shm" })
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
    public void TheServices_TakeTheLineOfTheServerElseThePortOfTheEndpoint()
    {
        const string plain = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
        const string moved = "[Interface]\nPrivateKey = a\n# AmneziaGeo Services = 8446\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";

        Assert.Equal(new ServiceTarget("vpn.example", 51820, "a", "b"), ConfigServices.Target(plain));
        Assert.Equal(8446, ConfigServices.Port(moved));
        Assert.Equal(8446, ConfigServices.Port("#  amneziageo services =  8446 \r\nEndpoint = vpn.example:51820\r\n"));
        Assert.Equal(51820, ConfigServices.Port("# AmneziaGeo Services = 70000\nEndpoint = vpn.example:51820\n"));
        const string endpoint = "Endpoint = [2001:db8::1]:51820 # VPN";
        Assert.Equal("2001:db8::1", ConfigServices.Host(endpoint));
        Assert.Equal(51820, ConfigServices.EndpointPort(endpoint));
        Assert.Null(ConfigServices.Target("[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n"));
        Assert.Equal("vpn.example:51820", ConfigServices.Target(plain)!.ToString());
    }

    [Fact]
    public void TheSubscriptionTheServerNames_IsReadWithItsMarks()
    {
        var offer = ServerOffer.Parse(
            """{"server":"amneziageo","version":"1","client":"c","features":{"subscription":{"url":"https://vpn.example:51820/sub/abc","revision":"r1","pin":"ab12"}}}""");
        var odd = ServerOffer.Parse(
            """{"server":"amneziageo","version":"1","client":"c","features":{"subscription":{"url":"ftp://vpn.example/sub/abc","revision":"r1","pin":""}}}""");

        Assert.Equal(new OfferedSubscription("https://vpn.example:51820/sub/abc", "r1", "ab12"), offer.Subscription());
        Assert.Null(odd.Subscription());
        Assert.Null(ServerOffer.Parse(Answer).Subscription());
        Assert.Null(ServerOffer.None.Subscription());
    }

    [Fact]
    public void TheMarkOfTheServices_FollowsTheKeysAndThePortAlone()
    {
        var one = new ServiceTarget("vpn.example", 51820, "a", "b");

        Assert.Equal(one.Mark(), new ServiceTarget("vpn.example", 51820, "a", "b").Mark());
        Assert.NotEqual(one.Mark(), new ServiceTarget("vpn.example", 8446, "a", "b").Mark());
        Assert.NotEqual(one.Mark(), new ServiceTarget("vpn.example", 51820, "c", "b").Mark());
    }

    [Fact]
    public void ThePathOfTheWebSocket_IsReadWhenItIsOnePartOfLettersAndDigits()
    {
        static ServerOffer Of(string path) =>
            ServerOffer.Parse("""{"server":"amneziageo","version":"1","client":"c","features":{"websocket":{"port":8446,"path":""" + path + "}}}");

        Assert.Equal("q1w2-e3_r4", Of("\"q1w2-e3_r4\"").WebSocketPath);
        Assert.Equal(string.Empty, Of("\"a/b\"").WebSocketPath);
        Assert.Equal(string.Empty, Of("7").WebSocketPath);
        Assert.Equal(string.Empty, ServerOffer.Parse(Answer).WebSocketPath);
        Assert.False(Of("\"one\"").Settles(Of("\"two\"")));
        Assert.True(Of("\"one\"").Settles(Of("\"one\"")));
    }

    [Fact]
    public void AServerOfOurs_SettlesTheTunnelOtherwiseThanNoServerOfOurs()
    {
        var ours = ServerOffer.Parse("""{"server":"amneziageo","version":"1","client":"c","features":{}}""");

        Assert.False(ServerOffer.None.Settles(ours));
        Assert.False(ours.Settles(ServerOffer.None));
        Assert.True(ours.Settles(ServerOffer.Parse("""{"server":"amneziageo","version":"2","client":"d","features":{}}""")));
    }

    [Fact]
    public void AnAnswerOfAServerOfOurs_NamesItsFeatures()
    {
        var offer = ServerOffer.Read(Encoding.UTF8.GetBytes(Answer))!;

        Assert.True(offer.Ours);
        Assert.Equal("0.0.1.0", offer.Version);
        Assert.Equal("sticky", offer.Client);
        Assert.Equal(8446, offer.WebSocketPort);
        Assert.Equal("https://10.9.1.1:8446/api/speed/down?ticket=t", offer.Speed(true)!.Down);
        Assert.Equal("https://vpn.example:8446/api/speed/up?ticket=t", offer.Speed(false)!.Up);
        Assert.Equal(new DateTimeOffset(2030, 1, 1, 0, 0, 0, TimeSpan.Zero), offer.SpeedExpires);
        Assert.Equal(offer.ToPayload(), ServerOffer.Parse(offer.ToPayload()).ToPayload());
        Assert.Null(ServerOffer.Read("""{"server":"someone","version":"1","features":{}}"""u8));
        Assert.Null(ServerOffer.Read("not json"u8));
        Assert.False(ServerOffer.None.Ours);
        Assert.Null(ServerOffer.None.Speed(true));
    }

    [Fact]
    public async Task TheOrderedUpdateSourcesSurviveKeepingTheServerOffer()
    {
        const string firstUrl = "https://first.example/updates/";
        const string secondUrl = "https://second.example/updates/";
        var firstPin = new string('A', 64);
        var duplicatePin = new string('b', 64);
        var feature = $$"""
            {"url":"https://legacy.example/","sources":[null,{"url":"ftp://ignored.example/"},
              {"url":"https://first.example/updates","default":true,"pin":"{{firstPin}}"},
              {"url":"https://FIRST.example/updates/","pin":"{{duplicatePin}}"},
              {"url":"{{secondUrl}}","pin":"wrong"}]}
            """;
        const string config = "[Interface]\nPrivateKey = a\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
        var offer = WithUpdates(feature);
        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(config)!, offer, DateTimeOffset.UtcNow)
            .ConfigureAwait(false);
        var kept = await ServerOfferStore.ReadAsync(_store, "office", config).ConfigureAwait(false);

        var first = new OfferedUpdates(firstUrl, true, firstPin.ToLowerInvariant());
        Assert.Equal([first, new OfferedUpdates(secondUrl, false, string.Empty)], kept.UpdateFeeds());
        Assert.Equal(first, kept.Updates());
    }

    [Fact]
    public void MissingSourcesUseTheLegacySourceAndAnEmptyArrayClearsIt()
    {
        var old = WithUpdates("""{"url":"https://legacy.example/","default":true}""");
        var empty = WithUpdates("""{"url":"https://legacy.example/","default":true,"sources":[]}""");

        Assert.Equal(new OfferedUpdates("https://legacy.example/", true, string.Empty), Assert.Single(old.UpdateFeeds()));
        Assert.Empty(empty.UpdateFeeds());
        Assert.Null(empty.Updates());
    }

    [Fact]
    public void AConfigurationProvidesSourcesUntilItsHelloAnswers()
    {
        const string imported = "https://imported.example/updates/";
        const string next = "https://next.example/updates/";
        var firstPin = new string('a', 64);
        var laterPin = new string('b', 64);
        var configuration = WithUpdateComment(
            $$"""[{"url":"{{imported}}","default":false,"pin":"{{firstPin}}"}]""");
        var updated = WithUpdates(
            $$"""{"sources":[{"url":"{{imported}}","default":true,"pin":"{{laterPin}}"},{"url":"{{next}}"}]}""");
        var cleared = WithUpdates("""{"sources":[]}""");

        Assert.Equal(new OfferedUpdates(imported, false, firstPin), Assert.Single(ServerOffer.UpdateFeedsFromConfig(configuration)));
        Assert.Empty(UpdateSources.Servers([("removed", cleared, configuration)]));
        Assert.Equal(new UpdateServer(imported, laterPin, true, "refreshed"),
            UpdateSources.Servers([("refreshed", updated, configuration)])[0]);

        var servers = UpdateSources.Servers([
            ("imported", ServerOffer.None, configuration),
            ("refreshed", updated, configuration),
        ]);
        Assert.Equal([new UpdateServer(imported, firstPin, true, "imported"), new UpdateServer(next, "", false, "refreshed")], servers);
    }

    [Theory]
    [InlineData("not base64")]
    [InlineData("bm90IGpzb24")]
    [InlineData("e30")]
    public void AnInvalidConfigurationUpdateCommentOffersNoSources(string payload) =>
        Assert.Empty(ServerOffer.UpdateFeedsFromConfig("# AmneziaGeo Update Sources = " + payload));

    private static ServerOffer WithUpdates(string feature) =>
        ServerOffer.Parse("""{"server":"amneziageo","features":{"updates":""" + feature + "}}");

    private static string WithUpdateComment(string feeds) =>
        "# AmneziaGeo Update Sources = " + Convert.ToBase64String(Encoding.UTF8.GetBytes(feeds))
            .TrimEnd('=').Replace('+', '-').Replace('/', '_') + "\n";

    [Fact]
    public void TheToken_CarriesTheProofTheServerCounts()
    {
        var (clientPrivate, clientPublic) = Pair();
        var (serverPrivate, serverPublic) = Pair();

        var token = ServiceToken.Make(clientPrivate, serverPublic, 1790000000);
        var shared = Curve25519.Product(Curve25519.Bytes(serverPrivate), Curve25519.Bytes(clientPublic));
        var expected = Convert.ToBase64String(HMACSHA256.HashData(shared, Encoding.UTF8.GetBytes($"amneziageo-hello\n{token.Key}\n{token.Time}\n{token.Nonce}")));

        Assert.Equal(clientPublic, token.Key);
        Assert.Equal(1790000000, token.Time);
        Assert.Equal(16, Convert.FromBase64String(token.Nonce).Length);
        Assert.Equal(expected, token.Proof);
    }

    [Fact]
    public void TheHeader_CarriesTheTokenInBase64Url()
    {
        var (clientPrivate, clientPublic) = Pair();
        var (_, serverPublic) = Pair();

        var header = ServiceToken.Header(clientPrivate, serverPublic, DateTimeOffset.FromUnixTimeSeconds(1790000000));
        var text = header["AmneziaGeo ".Length..].Replace('-', '+').Replace('_', '/');
        using var json = JsonDocument.Parse(Convert.FromBase64String(text.PadRight(text.Length + ((4 - (text.Length % 4)) % 4), '=')));

        Assert.StartsWith("AmneziaGeo ", header, StringComparison.Ordinal);
        Assert.DoesNotContain('=', header[11..]);
        Assert.Equal(clientPublic, json.RootElement.GetProperty("key").GetString());
        Assert.Equal(1790000000, json.RootElement.GetProperty("time").GetInt64());
        Assert.True(json.RootElement.TryGetProperty("proof", out _));
    }

    [Fact]
    public void ASealedAnswer_OpensUnderItsKeysAndNonceAlone()
    {
        var (clientPrivate, clientPublic) = Pair();
        var (serverPrivate, serverPublic) = Pair();
        var token = ServiceToken.Make(clientPrivate, serverPublic, 1790000000);
        var shared = Curve25519.Product(Curve25519.Bytes(serverPrivate), Curve25519.Bytes(clientPublic));
        var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, shared, 32, Convert.FromBase64String(token.Nonce), Encoding.UTF8.GetBytes("amneziageo-reply"));
        var iv = RandomNumberGenerator.GetBytes(12);
        var body = Encoding.UTF8.GetBytes(Answer);
        var sealedBytes = new byte[body.Length + 16];
        using (var cipher = new AesGcm(key, 16))
        {
            cipher.Encrypt(iv, body, sealedBytes.AsSpan(0, body.Length), sealedBytes.AsSpan(body.Length));
        }

        var opened = ServiceToken.Open(clientPrivate, serverPublic, token.Nonce, Convert.ToBase64String(iv), Convert.ToBase64String(sealedBytes));
        var other = ServiceToken.Make(clientPrivate, serverPublic, 1790000000);

        Assert.Equal(body, opened);
        Assert.Null(ServiceToken.Open(clientPrivate, serverPublic, other.Nonce, Convert.ToBase64String(iv), Convert.ToBase64String(sealedBytes)));
        Assert.Null(ServiceToken.Open(clientPrivate, serverPublic, token.Nonce, "not base64", Convert.ToBase64String(sealedBytes)));
    }

    [Fact]
    public async Task AnOffer_IsKeptForTheServicesItsTextAsks()
    {
        const string text = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
        const string rekeyed = "[Interface]\nPrivateKey = c\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
        const string edited = "[Interface]\nPrivateKey = a\nDNS = 1.1.1.1\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
        var offer = ServerOffer.Parse(Answer);

        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(text)!, offer, DateTimeOffset.UtcNow);

        Assert.Equal(8446, (await ServerOfferStore.ReadAsync(_store, "office", text)).WebSocketPort);
        Assert.Equal(8446, (await ServerOfferStore.ReadAsync(_store, "office", edited)).WebSocketPort);
        Assert.False((await ServerOfferStore.ReadAsync(_store, "office", rekeyed)).Ours);
        Assert.False((await ServerOfferStore.ReadAsync(_store, "home", text)).Ours);

        await ServerOfferStore.MoveAsync(_store, "office", "work");

        Assert.False((await ServerOfferStore.ReadAsync(_store, "office", text)).Ours);
        Assert.True((await ServerOfferStore.ReadAsync(_store, "work", text)).Ours);

        await ServerOfferStore.ForgetAsync(_store, "work");

        Assert.Null(await ServerOfferStore.KeptAsync(_store, "work", text));
    }

    [Fact]
    public async Task AServerNotOfOurs_IsKeptAsAnsweredWithNothing()
    {
        const string text = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";

        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(text)!, ServerOffer.None, DateTimeOffset.UtcNow);
        var kept = await ServerOfferStore.KeptAsync(_store, "office", text);

        Assert.NotNull(kept);
        Assert.False(kept!.Offer.Ours);
    }

    [Fact]
    public async Task TheRoutingOfAStoredConfig_StaysItsOwnUnderTheBanOfAnOlderServer()
    {
        const string text = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";
        await _store.SaveConfigAsync("office", text);

        Assert.True(await ConfigRouting.AllowedAsync(_store, "office"));

        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(text)!, ServerOffer.Parse(Answer), DateTimeOffset.UtcNow);

        Assert.True(await ConfigRouting.AllowedAsync(_store, "office"));
    }

    [Fact]
    public async Task ServicesThatNeverAnswered_AreKeptAsSilentWithTheConnectsThatWaited()
    {
        const string text = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";

        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(text)!, ServerOffer.None, DateTimeOffset.UtcNow, false, 2);
        var kept = await ServerOfferStore.KeptAsync(_store, "office", text);

        Assert.NotNull(kept);
        Assert.False(kept!.Heard);
        Assert.Equal(2, kept.Waits);
        Assert.False(kept.Offer.Ours);
    }

    [Fact]
    public async Task AnAnswerKept_ReadsAsHeardWithNoWaits()
    {
        const string text = "[Interface]\nPrivateKey = a\n\n[Peer]\nPublicKey = b\nEndpoint = vpn.example:51820\n";

        await ServerOfferStore.WriteAsync(_store, "office", ConfigServices.Target(text)!, ServerOffer.None, DateTimeOffset.UtcNow);
        var kept = await ServerOfferStore.KeptAsync(_store, "office", text);

        Assert.NotNull(kept);
        Assert.True(kept!.Heard);
        Assert.Equal(0, kept.Waits);
    }

    private static (string Private, string Public) Pair()
    {
        var privateKey = Convert.ToBase64String(RandomNumberGenerator.GetBytes(32));

        return (privateKey, Curve25519.PublicOf(privateKey));
    }
}
