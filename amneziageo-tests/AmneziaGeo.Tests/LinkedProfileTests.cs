using System.Buffers.Text;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    private static readonly JsonSerializerOptions Wire = LinkedProfileReader.Json;

    private sealed class Publisher : IDisposable
    {
        private readonly ECDsa _signer = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        private readonly Guid _issuer = Guid.NewGuid();
        private readonly Guid _mirror = Guid.NewGuid();
        public readonly DateTimeOffset Now = DateTimeOffset.UtcNow;
        public const string Address = "https://mirror.example.net/api/federation/public/member";
        public string Key => Base64Url.EncodeToString(_signer.ExportSubjectPublicKeyInfo());

        public void Dispose() => _signer.Dispose();

        public SignedProfileData Sign<T>(T data)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(data, Wire);
            return new(_issuer, Base64Url.EncodeToString(bytes), Base64Url.EncodeToString(_signer.SignData(bytes, HashAlgorithmName.SHA256)));
        }

        public LinkedNodes Catalog(long member, string client)
        {
            var expires = Now.AddHours(1).UtcTicks;
            return new(1, _issuer, Key, new string('a', 64), member, 1, Curve25519.PublicOf(ClientKey(client)), ServerKey,
                Now.UtcTicks, [new(_mirror, "subscriptions", "profile", "mirror.example.net", 443, "https", true, Key, expires)]);
        }

        public static string Text(string client) => Config(client) + "\nPresharedKey = " + ClientKey("psk-" + client);

        public ServerOffer Offer(LinkedNodes? catalog)
        {
            var features = new Dictionary<string, JsonElement>
            {
                [ServerOffer.SubscriptionFeature] = JsonSerializer.SerializeToElement(new { url = Fresh().Url }),
            };
            if (catalog is { } nodes)
            {
                features[LinkedNodes.Feature] = JsonSerializer.SerializeToElement(nodes, Wire);
                var entries = nodes.Nodes.Where(one => one.Id == "profile").Select(node =>
                {
                    var address = $"https://{node.Host}/api/federation/public/member";
                    var pass = Sign(new ProfilePass("profile-read-v1", _issuer, node.Server, "link", node.Role, "scope",
                        nodes.Subscription, nodes.Member, nodes.Vpn, nodes.ClientKey, nodes.ServerKey, node.Expires, address));
                    return new LinkedAccess(node.Server, node.Role, address, new string('0', 64), pass);
                }).ToArray();
                features[LinkedNodes.Access] = JsonSerializer.SerializeToElement(new LinkedAccessList(nodes.Revision, entries), Wire);
            }

            return new("1", "same", features);
        }

        public LinkedProfile Response(LinkedNodes nodes, string client, long advance = 1, string? psk = null, int port = 51820)
        {
            var profile = new LinkedProfile(nodes.Member, nodes.ClientKey, nodes.ServerKey, $"vpn{nodes.Member}.example.net",
                port, [$"10.0.0.{nodes.Member}/32"], ["0.0.0.0/0"], ["10.0.0.1"], 1310, 15);
            var digest = Convert.ToHexStringLower(SHA256.HashData(JsonSerializer.SerializeToUtf8Bytes(profile, Wire)));
            var shared = Curve25519.Product(Curve25519.Bytes(ClientKey(client)), Curve25519.Bytes(nodes.ServerKey));
            var binding = HMACSHA256.HashData(shared, Encoding.UTF8.GetBytes("profile-keys-v1:" + (psk ?? ClientKey("psk-" + client))));
            return profile with
            {
                Proof = Sign(new ProfileStamp("profile-v1", nodes.Issuer, nodes.Subscription, nodes.Member, nodes.Vpn,
                    nodes.Revision + advance, nodes.Nodes[0].Role, digest, Convert.ToHexStringLower(binding))),
            };
        }
    }

    private async Task RememberAsync(Publisher source, LinkedNodes nodes, string name, CancellationToken ct)
    {
        var text = Publisher.Text(name);
        await _store.SaveSubscriptionAsync(Fresh(), ct).ConfigureAwait(false);
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember(Fresh().Name, SubscriptionMerge.KeyRemark(text), name), ct).ConfigureAwait(false);
        await _library.AddAsync(name, text, ct).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, name, ConfigServices.Target(text)!, source.Offer(nodes), source.Now, ct).ConfigureAwait(false);
        _feed.Status = HttpStatusCode.ServiceUnavailable;
    }

    private SubscriptionRefresher Reader(Func<Uri, byte[], CancellationToken, Task<byte[]>> read) =>
        new(SubscriptionHttp.For(_feed), _store, _library) { ReadLinked = read };

    [Fact]
    public async Task LinkedCatalogSurvivesLegacyAndRestartAndHonorsNewerRevocation()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        var node = nodes.Nodes[0];
        var update = node with { Role = "updates", Id = "service" };
        var proxy = node with { Role = "proxy", Id = "3", Protocol = "websocket" };
        var vpn = node with { Role = "amnezia", Id = "1", Protocol = "amneziawg" };
        await RememberAsync(source, nodes with { Nodes = [node, update, proxy, vpn, proxy] }, "one", ct).ConfigureAwait(false);
        var text = _library.Text("one");
        var target = ConfigServices.Target(text)!;
        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync().ConfigureAwait(false);
        async Task<LinkedNodes?> Read() => LinkedNodes.Read(await ServerOfferStore.ReadAsync(_store, "one", text, ct).ConfigureAwait(false), source.Now);
        Task Write(LinkedNodes? catalog) => ServerOfferStore.WriteAsync(_store, "one", target, source.Offer(catalog), source.Now, ct);
        await Write(null).ConfigureAwait(false);
        Assert.Equal(4, (await Read().ConfigureAwait(false))!.Nodes.Length);
        await Write(nodes with { Revision = nodes.Revision + 1, Nodes = [proxy] }).ConfigureAwait(false);
        await Write(nodes).ConfigureAwait(false);
        Assert.Equal(proxy, Assert.Single((await Read().ConfigureAwait(false))!.Nodes));
        await Write(nodes with { Revision = nodes.Revision + 2, Nodes = [] }).ConfigureAwait(false);
        await Write(nodes).ConfigureAwait(false);
        Assert.Empty((await Read().ConfigureAwait(false))!.Nodes);
        await ServerOfferStore.ResetAsync(_store, "one", ct).ConfigureAwait(false);
        Assert.Null(await Read().ConfigureAwait(false));
    }

    [Fact]
    public async Task LinkedRefreshAfterRestartKeepsKeysAndBindsEachMemberByIdentity()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var transport = new ConfigTransport("one", false, 1370, true, MtuMode.Custom, UseRouting: false, AllowSignal: false);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var local = Guid.NewGuid().ToString("D");
        CatalogTransportProxy Proxy(string host) => new(new ProxyReference(local, host),
            new OfferedProxy(host, host, "websocket", host, 443, "ws", new OfferedProxyTls(host, ""),
                new OfferedProxyAuth("bearer", "local-only"), source.Now), Local: true);
        var proxies = new TransportProxyState
        {
            Revision = 1,
            LocalSource = local,
            Locals = [Proxy("second.example.net"), Proxy("first.example.net")],
            Selections = [new TransportProxySelection("one", new ProxyReference(local, "second.example.net"))],
        };
        Assert.True(await _store.TrySaveTransportProxyStateAsync(proxies, 0, ct).ConfigureAwait(false));
        var storedProxies = (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).ToPayload();
        var first = source.Catalog(2, "one");
        var second = source.Catalog(3, "two");
        await RememberAsync(source, second, "two", ct).ConfigureAwait(false);
        await RememberAsync(source, first, "one", ct).ConfigureAwait(false);
        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync().ConfigureAwait(false);
        var refresh = Reader((uri, bytes, _) =>
        {
            Assert.Equal(Publisher.Address, uri.AbsoluteUri);
            var request = JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!;
            var ticket = LinkedProfileReader.Verify<ProfilePass>(request, first)!;
            var decoded = Encoding.UTF8.GetString(Base64Url.DecodeFromChars(request.Payload));
            Assert.DoesNotContain(Fresh().Url, decoded);
            Assert.DoesNotContain("local-only", decoded);
            Assert.DoesNotContain(ClientKey("one"), decoded);
            Assert.DoesNotContain(ClientKey("psk-two"), decoded);
            var profile = ticket.Member == 2 ? source.Response(first, "one") : source.Response(second, "two");
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(profile, Wire));
        });
        var result = await refresh.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(2, result.Updated);
        foreach (var (name, id) in new[] { ("one", 2), ("two", 3) })
        {
            var text = _library.Text(name);
            Assert.Contains($"Endpoint = vpn{id}.example.net:51820", text);
            Assert.Contains("PrivateKey = " + ClientKey(name), text);
            Assert.Contains("PresharedKey = " + ClientKey("psk-" + name), text);
            Assert.Contains("Jc = 6", text);
            Assert.Contains("DNS = 10.0.0.1", text);
            Assert.NotNull(LinkedNodes.Read(await ServerOfferStore.ReadAsync(_store, name, text, ct).ConfigureAwait(false), source.Now));
        }

        Assert.Empty(_library.Removed);
        Assert.Empty(_library.Dropped);
        Assert.Equal(transport, await _store.GetConfigTransportAsync("one", ct).ConfigureAwait(false));
        Assert.Equal(storedProxies, (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).ToPayload());
        var repeated = await refresh.AutoRefreshAsync(Fresh().Name, source.Now, ct).ConfigureAwait(false);
        Assert.True(repeated.Ok, repeated.Error);
        Assert.Equal(0, repeated.Updated);
    }

    [Fact]
    public async Task LinkedPreviewChecksTheSameProfileAgainBeforeApplying()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var response = source.Response(nodes, "one", 10);
        var refresh = Reader((_, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(response, Wire)));
        Assert.True((await refresh.CheckAsync(Fresh(), ct).ConfigureAwait(false)).Ok);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
        var pending = await ConfigurationUpdates.ReadAsync(_store, "one", ct).ConfigureAwait(false);
        Assert.NotNull(pending);
        var result = await refresh.ApplyAsync(Fresh(), "one", pending.Revision, ct, pending.BaseRevision).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.Updated);
        response = source.Response(nodes, "one", 5);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, (await refresh.RefreshAsync(Fresh(), ct).ConfigureAwait(false)).Error);
    }

    [Theory]
    [InlineData("other")]
    [InlineData("psk")]
    [InlineData("sub")]
    [InlineData("vpn")]
    [InlineData("tampered")]
    [InlineData("old")]
    [InlineData("issuer")]
    [InlineData("key")]
    [InlineData("reset")]
    public async Task LinkedRejectsMismatchWithoutChangingConfig(string reason)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        using var other = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        var response = reason switch
        {
            "other" => source.Response(nodes with { Member = 3 }, "one"),
            "psk" => source.Response(nodes, "one", psk: ""),
            "sub" => source.Response(nodes with { Subscription = new string('b', 64) }, "one"),
            "vpn" => source.Response(nodes with { Vpn = 9 }, "one"),
            "old" => source.Response(nodes, "one", -1),
            "issuer" => other.Response(nodes, "one"),
            "key" => source.Response(nodes with { ClientKey = Curve25519.PublicOf(ClientKey("two")) }, "two"),
            "reset" => source.Response(nodes, "one"),
            _ => source.Response(nodes, "one") with { Host = "wrong.example.net" },
        };
        var refresh = Reader(async (_, _, token) =>
        {
            if (reason == "reset")
            {
                await ServerOfferStore.ResetAsync(_store, "one", token).ConfigureAwait(false);
            }
            return JsonSerializer.SerializeToUtf8Bytes(response, Wire);
        });
        var result = await refresh.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.Equal(reason == "reset" ? "configuration-update-stale" : SubscriptionRefresher.NeedsOriginal, result.Error);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }

    [Fact]
    public void LinkedMetadataRejectsInvalidAddressesForeignKeysAndExpiredEntries()
    {
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        var node = nodes.Nodes[0];
        var target = ConfigServices.Target(Publisher.Text("one"))!;
        var fresh = source.Offer(nodes);
        var invalid = new[]
        {
            nodes with { Nodes = [node with { Host = "https://evil.example/secret" }] },
            nodes with { Nodes = [node with { Port = 0 }] },
            nodes with { Nodes = [node, node with { Host = "another.example.net" }] },
            nodes with { Nodes = [node with { Protocol = "http" }] },
            nodes with { Revision = source.Now.AddHours(1).UtcTicks },
            nodes with { Version = 9 },
        };
        foreach (var bad in invalid)
        {
            Assert.Null(LinkedNodes.Read(source.Offer(bad), source.Now));
        }

        Assert.Empty(LinkedNodes.Read(fresh, source.Now.AddHours(2))!.Nodes);
        var forged = LinkedNodes.Reconcile(fresh, null, target, source.Now, Curve25519.PublicOf(ClientKey("other")));
        Assert.False(forged.Features.ContainsKey(LinkedNodes.Access));
        Assert.False(forged.Features.ContainsKey(LinkedNodes.Feature));
        var access = fresh.Features[LinkedNodes.Access].Deserialize<LinkedAccessList>(Wire)!.Entries[0];
        Assert.Null(LinkedProfileReader.Target(nodes, access with { Address = "https://evil.example/api/federation/public/member" }, source.Now));
        Assert.Null(LinkedProfileReader.Target(nodes, access, source.Now.AddHours(2)));
    }

    [Theory]
    [InlineData("one", false, false)]
    [InlineData("one", true, false)]
    [InlineData("one", false, true)]
    [InlineData("two", false, true)]
    [InlineData("one", true, true)]
    [InlineData("two", true, true)]
    public async Task ChangedKeysRejectTheWholeSelectionBeforeAnyMirrorRead(string name, bool serverKey, bool group)
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        await RememberAsync(source, source.Catalog(2, "one"), "one", ct).ConfigureAwait(false);
        if (group)
        {
            await RememberAsync(source, source.Catalog(3, "two"), "two", ct).ConfigureAwait(false);
        }

        var edited = _library.Text(name).Replace(serverKey ? ServerKey : ClientKey(name), ClientKey("changed"), StringComparison.Ordinal);
        await _library.EditAsync(name, edited, ct).ConfigureAwait(false);
        var services = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(null, false)));
        Assert.False((await services.AskAsync(name, edited, ct).ConfigureAwait(false)).Ours);
        var rejected = new ServerOffers(_store, ask: (_, _) => Task.FromResult(new HelloReply(null, true, "hello-auth")));
        Assert.False((await rejected.AskAsync(name, edited, ct).ConfigureAwait(false)).Ours);
        _store.ClearPool();
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync().ConfigureAwait(false);
        Assert.False((await ServerOfferStore.ReadAsync(_store, name, edited, ct).ConfigureAwait(false)).Ours);
        var refresh = Reader((_, _, _) => throw new InvalidOperationException("unexpected mirror access"));
        var result = await refresh.RefreshAsync(Fresh(), ct).ConfigureAwait(false);

        Assert.Equal(SubscriptionRefresher.NeedsOriginal, result.Error);
        Assert.Equal(result.Error, (await Stored().ConfigureAwait(false)).LastError);
        Assert.Equal(0, result.Updated);
        Assert.Empty(result.Rewritten);
        Assert.True(edited == _library.Text(name));
        if (group)
        {
            var other = name == "one" ? "two" : "one";
            Assert.True(Publisher.Text(other) == _library.Text(other));
        }

        var check = await refresh.CheckForConfigAsync(Fresh(), name, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, check.Error);
    }

    [Fact]
    public async Task MixedSubscriptionRequiresOriginalOnlyWhenTheLegacyProfileIsSelectedWithCopies()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, source.Catalog(3, "two"), "two", ct).ConfigureAwait(false);
        await ServerOfferStore.ResetAsync(_store, "two", ct).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, "two", ConfigServices.Target(_library.Text("two"))!, source.Offer(null), source.Now, ct)
            .ConfigureAwait(false);
        var requests = 0;
        var refresh = Reader((_, _, _) =>
        {
            requests++;
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire));
        });

        var result = await refresh.AutoRefreshAsync(Fresh().Name, source.Now, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, result.Error);
        Assert.Equal(0, requests);
        Assert.True(Publisher.Text("one") == _library.Text("one"));
        var preview = await refresh.CheckAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, preview.Error);
        Assert.Null(await ConfigurationUpdates.ReadAsync(_store, "one", ct).ConfigureAwait(false));
        Assert.Equal(0, requests);

        var legacy = await refresh.AutoRefreshAsync(Fresh().Name, source.Now, ct, "two").ConfigureAwait(false);
        Assert.Contains("503", legacy.Error);
        Assert.Equal(0, requests);
        var stale = Fresh() with { Revision = "first", Offered = "second" };
        var check = await refresh.CheckForConfigAsync(stale, "one", ct).ConfigureAwait(false);
        Assert.True(check.Ok, check.Error);
        Assert.NotNull(await ConfigurationUpdates.ReadAsync(_store, "one", ct).ConfigureAwait(false));
        Assert.Equal(1, requests);
        var single = await refresh.AutoRefreshAsync(Fresh().Name, source.Now, ct, "one").ConfigureAwait(false);
        Assert.Equal("one", Assert.Single(single.Rewritten));
        Assert.True(Publisher.Text("two") == _library.Text("two"));
        Assert.Equal(2, requests);
    }

    [Fact]
    public async Task ChangedStandaloneKeyBlocksTheOldCopyUntilTheCacheIsReset()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var catalog = source.Catalog(2, "one");
        var nodes = catalog with { Nodes = [catalog.Nodes[0] with { Role = "amnezia" }] };
        var features = source.Offer(nodes).Features.Where(pair => pair.Key != ServerOffer.SubscriptionFeature)
            .ToDictionary(StringComparer.Ordinal);
        var original = Publisher.Text("one");
        var edited = original.Replace(ServerKey, ClientKey("changed"), StringComparison.Ordinal);
        await _library.AddAsync("one", edited, ct).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, "one", ConfigServices.Target(original)!, new ServerOffer("1", "same", features),
            source.Now, ct).ConfigureAwait(false);
        var refresh = Reader((_, _, _) => throw new InvalidOperationException("unexpected mirror access"));
        var result = await refresh.RefreshStandaloneAsync("one", false, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, result.Error);
        Assert.True(edited == _library.Text("one"));

        await ServerOfferStore.ResetAsync(_store, "one", ct).ConfigureAwait(false);
        var cleared = await refresh.RefreshStandaloneAsync("one", false, ct).ConfigureAwait(false);
        Assert.True(cleared.Ok, cleared.Error);
        Assert.Empty(cleared.Rewritten);
    }

    [Fact]
    public async Task WrongSharedKeyLeavesAllMembersAndPendingUpdatesUntouched()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var one = source.Catalog(2, "one");
        var two = source.Catalog(3, "two");
        await RememberAsync(source, one, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, two, "two", ct).ConfigureAwait(false);
        var edited = Publisher.Text("two").Replace(ClientKey("psk-two"), ClientKey("other-psk"), StringComparison.Ordinal);
        await _library.EditAsync("two", edited, ct).ConfigureAwait(false);
        var refresh = Reader((_, bytes, _) =>
        {
            var ticket = LinkedProfileReader.Verify<ProfilePass>(JsonSerializer.Deserialize<SignedProfileData>(bytes, Wire)!, one)!;
            var profile = ticket.Member == 2 ? source.Response(one, "one") : source.Response(two, "two");
            return Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(profile, Wire));
        });

        Assert.Equal(SubscriptionRefresher.NeedsOriginal, (await refresh.CheckAsync(Fresh(), ct).ConfigureAwait(false)).Error);
        Assert.Null(await ConfigurationUpdates.ReadAsync(_store, "one", ct).ConfigureAwait(false));
        Assert.Null(await ConfigurationUpdates.ReadAsync(_store, "two", ct).ConfigureAwait(false));
        var result = await refresh.RefreshAsync(Fresh(), ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, result.Error);
        Assert.Empty(result.Rewritten);
        Assert.True(Publisher.Text("one") == _library.Text("one"));
        Assert.True(edited == _library.Text("two"));
    }

    [Fact]
    public async Task LinkedAutomaticRefreshUsesOnlyTheRequestedMember()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var nodes = source.Catalog(2, "one");
        await RememberAsync(source, nodes, "one", ct).ConfigureAwait(false);
        await RememberAsync(source, source.Catalog(3, "two"), "two", ct).ConfigureAwait(false);
        var refresh = Reader((_, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire)));
        var result = await refresh.AutoRefreshAsync(Fresh().Name, source.Now, ct, "one").ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("one", Assert.Single(result.Rewritten));
        Assert.Equal(Publisher.Text("two"), _library.Text("two"));
        Assert.Equal(2, (await _store.ListSubscriptionMembersAsync(Fresh().Name, ct).ConfigureAwait(false)).Count);
    }

    [Fact]
    public async Task LinkedVpnProfileCanRefreshLocallyWithoutASubscription()
    {
        var ct = TestContext.Current.CancellationToken;
        using var source = new Publisher();
        var catalog = source.Catalog(2, "one");
        var nodes = catalog with { Nodes = [catalog.Nodes[0] with { Role = "amnezia" }] };
        var features = source.Offer(nodes).Features.Where(pair => pair.Key != ServerOffer.SubscriptionFeature)
            .ToDictionary(StringComparer.Ordinal);
        var text = Publisher.Text("one");
        await _library.AddAsync("one", text, ct).ConfigureAwait(false);
        await ServerOfferStore.WriteAsync(_store, "one", ConfigServices.Target(text)!, new ServerOffer("1", "same", features),
            source.Now, ct).ConfigureAwait(false);
        var refresh = Reader((_, _, _) => Task.FromResult(JsonSerializer.SerializeToUtf8Bytes(source.Response(nodes, "one"), Wire)));
        var result = await refresh.RefreshStandaloneAsync("one", false, ct).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal("one", Assert.Single(result.Rewritten));
        Assert.Contains("Endpoint = vpn2.example.net:51820", _library.Text("one"));
        Assert.Empty(await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false));
        Assert.Equal(0, _feed.Requests);
    }

    [Fact]
    public async Task LinkedPublicProfileCannotBootstrapOrOverrideAuthorizationFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        _feed.Body = """{"view":"public","role":"subscriptions","profiles":[]}""";
        var first = await _refresher.FirstReadAsync(Fresh(), null, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, first.Error);
        _feed.Status = HttpStatusCode.ServiceUnavailable;
        var offline = await _refresher.FirstReadAsync(Fresh(), null, ct).ConfigureAwait(false);
        Assert.Equal(SubscriptionRefresher.NeedsOriginal, offline.Error);
        Assert.Empty(_library.Names);
        using var source = new Publisher();
        await RememberAsync(source, source.Catalog(2, "one"), "one", ct).ConfigureAwait(false);
        _feed.Status = HttpStatusCode.Forbidden;
        var refresh = Reader((_, _, _) => throw new InvalidOperationException("unexpected mirror access"));
        Assert.False((await refresh.RefreshAsync(Fresh(), ct).ConfigureAwait(false)).Ok);
        Assert.Equal(Publisher.Text("one"), _library.Text("one"));
    }
}
