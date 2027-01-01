using System.Security.Cryptography;
using System.Text;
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
    [InlineData("unchanged")]
    [InlineData("mixed")]
    [InlineData("empty")]
    [InlineData("legacy")]
    public async Task AcceptedSubscriptionReconcilesTheSignedProxyCatalogAfterHello(string snapshot)
    {
        const string source = "2dea6007-cfd9-45b1-a216-96ad2f485762";
        var wire = new JsonSerializerOptions(JsonSerializerDefaults.Web);
        var config = Config("phone");
        var target = ConfigServices.Target(config)!;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var statement = $"amneziageo.proxy-source.v1\n{source}\n{target.ServerKey}";
        var message = Encoding.UTF8.GetBytes(statement);
        var publicKey = key.ExportSubjectPublicKeyInfo();
        var signature = key.SignData(message, HashAlgorithmName.SHA256, DSASignatureFormat.IeeeP1363FixedFieldConcatenation);
        var publicIdentity = Convert.ToBase64String(publicKey);
        var signed = Convert.ToBase64String(signature);
        var proof = new OfferedProxySourceProof(publicIdentity, target.ServerKey, signed);
        var tls = new OfferedProxyTls("proxy.example.net", "");
        var bearer = new OfferedProxyAuth("bearer", "test-token");
        var quic = new OfferedProxyQuic(1, "webtransport", "framed-stream");
        var websocket = new OfferedProxy("own-ws", "Own", "websocket", "proxy.example.net", 443, "ws", tls, bearer, DateTimeOffset.UtcNow);
        var linked = websocket with { Id = "linked-test", Name = "Linked", Transport = "quic", Path = "webtransport", Quic = quic };
        var baseline = snapshot is "unchanged" or "mixed" ? new[] { websocket } : Array.Empty<OfferedProxy>();
        var isAutomatic = baseline.Length > 0;
        var original = new OfferedProxyCatalog(2, source, baseline, proof, isAutomatic);
        var initialConfig = isAutomatic ? WithCatalog(original) : config;
        using var panel = snapshot == "mixed" ? new RoutedCatalogHandler { WireGuardConfig = initialConfig } : null;
        using var http = panel is null ? null : SubscriptionHttp.For(panel);
        var reader = http is null ? _refresher : new SubscriptionRefresher(http, _store, _library);
        _feed.Body = Body(initialConfig);
        var subscription = panel is null ? Fresh() : new Subscription("native", NativeUrl);
        var imported = await reader.RefreshAsync(subscription, default).ConfigureAwait(false);
        Assert.True(imported.Ok, imported.Error);
        var candidates = _library.Names.Where(item => !XrayClientProfile.IsConfig(_library.Text(item)));
        var name = Assert.Single(candidates);
        var catalog = TransportProxyCatalog.For(_store, _ =>
        {
            var installed = _library.Names.ToDictionary(one => one, _library.Text, StringComparer.Ordinal);
            return Task.FromResult<IReadOnlyDictionary<string, string>>(installed);
        });
        var helloItems = baseline.Append(linked).ToArray();
        var newer = original with { Automatic = true, Items = helloItems };
        var body = JsonSerializer.SerializeToElement(newer, wire);
        var features = new Dictionary<string, JsonElement> { [ServerOffer.ProxiesV2Feature] = body };
        var hello = new ServerOffer("1", "phone", features);
        var port = ConfigServices.EndpointPort(config);
        await catalog.SynchronizeAsync(name, target, hello, port).ConfigureAwait(false);

        var firstProxy = websocket with { Name = "First local" };
        var secondProxy = websocket with { Name = "Second local" };
        var first = await catalog.SaveLocalAsync(null, firstProxy, ownerConfig: name).ConfigureAwait(false);
        var second = await catalog.SaveLocalAsync(null, secondProxy, ownerConfig: name).ConfigureAwait(false);
        var sourceId = ProxySourceIdentity.Signed(source);
        var linkedReference = new ProxyReference(sourceId, linked.Id);
        var websocketReference = new ProxyReference(sourceId, websocket.Id);
        var order = isAutomatic ? new[] { second, websocketReference, linkedReference, first } : [second, linkedReference, first];
        var disabled = Array.Empty<ProxyReference>();
        var local = new[] { first, second };
        var preferred = new ProxyFailoverPlan(true, true, order, disabled, local);
        await catalog.ConfigureFailoverAsync(name, preferred).ConfigureAwait(false);
        var before = await catalog.ListAsync().ConfigureAwait(false);
        Assert.Contains(before, item => item.Reference == linkedReference);

        var refreshedConfig = snapshot == "empty" ? WithCatalog(original) : initialConfig;
        _feed.Body = Body(refreshedConfig);
        var held = await Stored().ConfigureAwait(false);
        var refreshed = await reader.RefreshAsync(held, default).ConfigureAwait(false);
        Assert.True(refreshed.Ok, refreshed.Error);
        if (panel is not null)
        {
            Assert.Equal(1, panel.NotModified);
            Assert.Equal(2, panel.Files);
        }

        var after = await catalog.ListAsync().ConfigureAwait(false);
        var saved = await catalog.FailoverPlanAsync(name).ConfigureAwait(false);
        var selected = await catalog.ResolveAsync(name).ConfigureAwait(false);
        Assert.Equal(second, selected?.Record.Reference);
        Assert.True(saved.Enabled);
        if (snapshot == "legacy")
        {
            Assert.Contains(after, item => item.Reference == linkedReference);
            Assert.Equal(order, saved.Order);
        }
        else
        {
            var expected = order.Where(reference => reference != linkedReference);
            Assert.DoesNotContain(after, item => item.Reference == linkedReference);
            Assert.Equal(expected, saved.Order);
        }

        string WithCatalog(OfferedProxyCatalog offer)
        {
            var bytes = JsonSerializer.SerializeToUtf8Bytes(offer, wire);
            var payload = Convert.ToBase64String(bytes);
            return $"# AmneziaGeo Proxy List = {payload}\n{config}";
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(true, false)]
    [InlineData(false, true)]
    public async Task RefreshReconnectsOnlyWhenMoreThanProxyOrderOrDefaultChanges(bool updateAddress, bool updateProxy)
    {
        var config = Config("phone");
        var first = new { id = "first", host = "first.example" };
        var second = new { id = "second", host = "second.example" };
        var oldConfig = WithCatalog(config, false, [first, second]);
        _feed.Body = Body(oldConfig);
        var subscription = Fresh();
        var imported = await _refresher.RefreshAsync(subscription, default).ConfigureAwait(false);
        Assert.True(imported.Ok, imported.Error);
        var name = Assert.Single(_library.Names);

        var text = updateAddress ? Config("phone", "updated.example:51820") : config;
        var primary = updateProxy ? new { id = "second", host = "updated-proxy.example" } : second;
        var newConfig = WithCatalog(text, true, [primary, first]);
        _feed.Body = Body(newConfig);
        _feed.Tag = "new-policy";
        var held = await Stored().ConfigureAwait(false);
        var refreshed = await _refresher.RefreshAsync(held, default).ConfigureAwait(false);

        Assert.True(refreshed.Ok, refreshed.Error);
        Assert.Equal([name], refreshed.Rewritten);
        var expectedReconnect = updateAddress || updateProxy ? new[] { name } : [];
        Assert.Equal(expectedReconnect, refreshed.Reconnect);
        var installed = _library.Text(name);
        var matches = SubscriptionMerge.SameText(installed, newConfig);
        Assert.True(matches);

        static string WithCatalog(string text, bool useProxyByDefault, object[] items)
        {
            var feature = new
            {
                version = 2,
                source = "2dea6007-cfd9-45b1-a216-96ad2f485762",
                proof = new { key = "test" },
                automatic = true,
                useProxyByDefault,
                items,
            };
            var bytes = JsonSerializer.SerializeToUtf8Bytes(feature);
            var payload = Convert.ToBase64String(bytes);
            return $"# AmneziaGeo Proxy List = {payload}\n{text}";
        }
    }

    [Fact]
    public async Task AutomaticRefreshDownloadsChangedRevisionOnlyOnce()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var names = _library.Names;
        var changed = Config("phone").Replace("PersistentKeepalive = 25", "PersistentKeepalive = 20");
        var started = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        var before = _feed.Requests;
        await HelloRevisionAsync(names[0], changed).ConfigureAwait(false);
        await HelloRevisionAsync(names[1], _library.Text(names[1])).ConfigureAwait(false);
        _feed.Tag = "revision-2";
        _feed.Body = Body(changed, Config("laptop"));

        var updated = await _refresher.AutoRefreshAsync(Fresh().Name, started, default).ConfigureAwait(false);
        Assert.Null(await ServerOfferStore.KeptAsync(_store, names[0], changed).ConfigureAwait(false));
        await HelloRevisionAsync(names[0], changed).ConfigureAwait(false);
        var repeated = await _refresher.AutoRefreshAsync(Fresh().Name, started, default).ConfigureAwait(false);

        Assert.True(updated.Ok, updated.Error);
        Assert.True(repeated.Ok, repeated.Error);
        Assert.Equal([names[0]], updated.Rewritten);
        Assert.Empty(repeated.Rewritten);
        Assert.Equal(before + 1, _feed.Requests);
        Assert.True(SubscriptionMerge.SameText(_library.Text(names[0]), changed));
        Assert.Equal("revision-2", (await Stored().ConfigureAwait(false)).Revision);
    }

    [Fact]
    public async Task AutomaticRefreshKeepsProfilesOnInvalidOrStaleDownload()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var names = _library.Names;
        var originals = names.Select(_library.Text).ToArray();
        var changed = Config("phone", "next.example:1234");
        var invalid = Config("laptop").Replace("PersistentKeepalive = 25", "PersistentKeepalive = invalid");
        _feed.Body = Body(changed, invalid);
        var result = await _refresher.AutoRefreshAsync(Fresh().Name, DateTimeOffset.UtcNow, default).ConfigureAwait(false);
        Assert.False(result.Ok);
        Assert.Equal(originals, names.Select(_library.Text));

        var started = DateTimeOffset.FromUnixTimeSeconds(DateTimeOffset.UtcNow.ToUnixTimeSeconds());
        await HelloRevisionAsync(names[0], changed).ConfigureAwait(false);
        _feed.Body = Body(Config("phone"), Config("laptop"));
        var stale = await _refresher.AutoRefreshAsync(Fresh().Name, started, default).ConfigureAwait(false);
        Assert.Equal("configuration-update-stale", stale.Error);
        Assert.Equal(originals, names.Select(_library.Text));
    }

    [Fact]
    public async Task AutomaticRefreshReadsTheFeedWhenHelloDoesNotFinish()
    {
        var original = Config("phone");
        _feed.Body = Body(original);
        Assert.True((await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false)).Ok);
        var name = Assert.Single(_library.Names);
        var changed = original.Replace("PersistentKeepalive = 25", "PersistentKeepalive = 29");
        _feed.Body = Body(changed);
        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        var asked = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var offers = new ServerOffers(_store, ask: async (_, ct) =>
        {
            asked.TrySetResult();
            await Task.Delay(Timeout.InfiniteTimeSpan, ct).ConfigureAwait(false);
            return new(null, false);
        });
        var service = new SubscriptionService(
            SubscriptionHttp.For(_feed),
            _store, _library);
        var outcomes = new List<SubscriptionOutcome>();

        await service.AutoRefreshAsync(24, true, offers, [(name, _library.Text(name))], _ => Task.CompletedTask,
            outcome =>
            {
                outcomes.Add(outcome);
                return Task.CompletedTask;
            }, deadline.Token).ConfigureAwait(false);

        Assert.True(asked.Task.IsCompletedSuccessfully);
        Assert.Equal([name], Assert.Single(outcomes).Rewritten);
        Assert.True(SubscriptionMerge.SameText(_library.Text(name), changed));
    }

    [Fact]
    public async Task ScheduledRefreshSelectsDueProfilesAndReturnsTheNextDeadline()
    {
        var ct = TestContext.Current.CancellationToken;
        var now = DateTimeOffset.UtcNow;
        var due = Fresh() with { IntervalHours = 1, CheckedAt = now.AddHours(-2) };
        var recent = new Subscription("recent", "https://example.net:9080/sub/path/recent", CheckedAt: now.AddHours(-11));
        var selected = Config("phone");
        var other = Config("laptop");
        await _store.SaveSubscriptionAsync(due, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionAsync(recent, ct).ConfigureAwait(false);
        var dueMember = new SubscriptionMember(due.Name, "phone", "phone");
        await _store.SaveSubscriptionMemberAsync(dueMember, ct).ConfigureAwait(false);
        var recentMember = new SubscriptionMember(recent.Name, "laptop", "laptop");
        await _store.SaveSubscriptionMemberAsync(recentMember, ct).ConfigureAwait(false);
        await _store.SaveConfigAsync("phone", selected, ct).ConfigureAwait(false);
        await _store.SaveConfigAsync("laptop", other, ct).ConfigureAwait(false);
        await _library.AddAsync("phone", selected, ct).ConfigureAwait(false);
        await _library.AddAsync("laptop", other, ct).ConfigureAwait(false);
        _feed.Body = Body(selected);
        var hellos = 0;
        var offers = new ServerOffers(_store, ask: (_, _) =>
        {
            Interlocked.Increment(ref hellos);
            var reply = new HelloReply(null, false);
            return Task.FromResult(reply);
        });
        var service = new SubscriptionService(SubscriptionHttp.For(_feed), _store, _library);
        var results = new List<SubscriptionOutcome>();
        Task Applied(SubscriptionOutcome outcome)
        {
            results.Add(outcome);
            return Task.CompletedTask;
        }

        var next = await service.RefreshDueAsync(12, offers, _ => Task.CompletedTask, Applied, ct).ConfigureAwait(false);

        var result = Assert.Single(results);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        Assert.Equal(due.Name, result.Name);
        Assert.Equal(1, hellos);
        Assert.Equal(1, _feed.Requests);
        var expectedDeadline = now.AddHours(1);
        Assert.Equal(expectedDeadline, next);
    }

    [Fact]
    public async Task AutomaticRefreshFallsBackToLegacyFeedAndRetainsLocalOverrides()
    {
        _feed.Body = Body(Config("phone"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var name = Assert.Single(_library.Names);
        await _store.SetConfigDnsAsync(new ConfigDns(name, "1.1.1.1")).ConfigureAwait(false);
        await _library.AddAsync("local", Config("local"), default).ConfigureAwait(false);
        _feed.Status = System.Net.HttpStatusCode.ServiceUnavailable;
        var failed = await _refresher.AutoRefreshAsync(Fresh().Name, DateTimeOffset.UtcNow, default).ConfigureAwait(false);
        Assert.False(failed.Ok);
        Assert.Empty(failed.Rewritten);
        Assert.Contains("51821", _library.Text(name));

        _feed.Status = System.Net.HttpStatusCode.OK;
        _feed.Body = Body(Config("phone", "next.example:1234"), Config("another"));
        var result = await _refresher.AutoRefreshAsync(Fresh().Name, DateTimeOffset.UtcNow, default).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal([name], result.Rewritten);
        Assert.Equal([name, "local"], _library.Names);
        Assert.Equal("1.1.1.1", (await _store.GetConfigDnsAsync(name).ConfigureAwait(false))?.Servers);
        Assert.Contains("next.example:1234", _library.Text(name));
    }

    [Fact]
    public async Task CheckingAllAwgParametersRetainsTheRunningFileUntilConfirmation()
    {
        var original = Config("phone");
        _feed.Body = Body(original);
        Assert.True((await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false)).Ok);
        var name = Assert.Single(_library.Names);
        var before = _library.Text(name);
        var keys = new[] { "Jc", "Jmin", "Jmax", "S1", "S2", "S3", "S4", "H1", "H2", "H3", "H4", "I1", "I2", "I3", "I4", "I5", "HeaderProtectionKey", "ContentPaddingAddition", "RekeyAfterTime", "RekeyTimeout", "RejectAfterTime", "KeepaliveTimeout", "MaxHandshakeAttempts", "RandomTrailers", "DisableCookies", "FutureSetting" };
        var offered = original.Replace("[Peer]", string.Join('\n', keys.Select(key => key + " = new-value")) + "\n[Peer]");
        _feed.Body = Body(offered);
        var checkedUpdate = await _refresher.CheckAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false);
        Assert.True(checkedUpdate.Ok, checkedUpdate.Error);
        Assert.Empty(checkedUpdate.Rewritten);
        Assert.Equal(before, _library.Text(name));
        var pending = await ConfigurationUpdates.ReadAsync(_store, name, default).ConfigureAwait(false);
        Assert.NotNull(pending);
        foreach (var key in keys)
        {
            Assert.Contains(pending.Fields, field => field.EndsWith("." + key, StringComparison.OrdinalIgnoreCase));
        }
        var restarted = new SubscriptionRefresher(SubscriptionHttp.For(_feed), _store, _library);
        var applied = await restarted.ApplyAsync(await Stored().ConfigureAwait(false), name, pending.Revision, default).ConfigureAwait(false);
        Assert.True(applied.Ok, applied.Error);
        Assert.Equal([name], applied.Rewritten);
        Assert.True(SubscriptionMerge.SameText(_library.Text(name), offered));
        Assert.Null(await ConfigurationUpdates.ReadAsync(_store, name, default).ConfigureAwait(false));
    }

    [Fact]
    public async Task ConfirmingOneConfigurationLeavesOtherUpdatesPending()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var names = _library.Names.ToArray();
        var untouched = _library.Text(names[1]);
        _feed.Body = Body(Config("phone", "next.example:1234"), Config("laptop", "next.example:1234"));
        await _refresher.CheckAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false);
        var pending = await ConfigurationUpdates.ReadAsync(_store, names[0], default).ConfigureAwait(false);
        var result = await _refresher.ApplyAsync(await Stored().ConfigureAwait(false), names[0], pending!.Revision, default).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(untouched, _library.Text(names[1]));
        Assert.NotNull(await ConfigurationUpdates.ReadAsync(_store, names[1], default).ConfigureAwait(false));
    }

    [Fact]
    public async Task ANewServerRevisionRequiresAnotherConfirmation()
    {
        _feed.Body = Body(Config("phone"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var name = Assert.Single(_library.Names);
        var before = _library.Text(name);
        _feed.Body = Body(Config("phone", "second.example:1234"));
        await _refresher.CheckAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false);
        var second = await ConfigurationUpdates.ReadAsync(_store, name, default).ConfigureAwait(false);
        _feed.Body = Body(Config("phone", "third.example:1234"));
        var result = await _refresher.ApplyAsync(await Stored().ConfigureAwait(false), name, second!.Revision, default).ConfigureAwait(false);
        Assert.False(result.Ok);
        Assert.Equal("configuration-update-stale", result.Error);
        Assert.Equal(before, _library.Text(name));
        var third = await ConfigurationUpdates.ReadAsync(_store, name, default).ConfigureAwait(false);
        Assert.NotEqual(second.Revision, third!.Revision);
    }

    [Fact]
    public async Task LocalEditsAndFailedFetchesDoNotGetOverwritten()
    {
        _feed.Body = Body(Config("phone"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var name = Assert.Single(_library.Names);
        _feed.Body = Body(Config("phone", "second.example:1234"));
        await _refresher.CheckAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false);
        var pending = await ConfigurationUpdates.ReadAsync(_store, name, default).ConfigureAwait(false);
        var edited = _library.Text(name) + "\n# local edit";
        await _library.EditAsync(name, edited, default).ConfigureAwait(false);
        Assert.False((await _refresher.ApplyAsync(await Stored().ConfigureAwait(false), name, pending!.Revision, default).ConfigureAwait(false)).Ok);
        Assert.Equal(edited, _library.Text(name));
        _feed.Status = System.Net.HttpStatusCode.ServiceUnavailable;
        Assert.False((await _refresher.CheckAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false)).Ok);
        Assert.Equal(edited, _library.Text(name));
        Assert.NotNull(await ConfigurationUpdates.ReadAsync(_store, name, default).ConfigureAwait(false));
    }

    [Fact]
    public async Task FailedChecksKeepNewerSubscriptionMetadata()
    {
        _feed.Body = Body(Config("phone"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var before = await Stored().ConfigureAwait(false);
        await _store.SaveSubscriptionAsync(before with { Offered = "newer-offer", Revision = "newer-revision" }, default).ConfigureAwait(false);
        _feed.Status = System.Net.HttpStatusCode.ServiceUnavailable;
        Assert.False((await _refresher.CheckAsync(before, default).ConfigureAwait(false)).Ok);
        var after = await Stored().ConfigureAwait(false);
        Assert.Equal("newer-offer", after.Offered);
        Assert.Equal("newer-revision", after.Revision);
        Assert.NotEmpty(after.LastError);
    }

    [Fact]
    public async Task UnchangedConfigurationsHaveNoPendingUpdateAndManualRefreshClearsIt()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));
        await _refresher.RefreshAsync(Fresh(), default).ConfigureAwait(false);
        var names = _library.Names.ToArray();
        _feed.Body = Body(Config("phone", "next.example:1234"), Config("laptop"));
        await _refresher.CheckAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false);
        Assert.NotNull(await ConfigurationUpdates.ReadAsync(_store, names[0], default).ConfigureAwait(false));
        Assert.Null(await ConfigurationUpdates.ReadAsync(_store, names[1], default).ConfigureAwait(false));
        await _refresher.RefreshAsync(await Stored().ConfigureAwait(false), default).ConfigureAwait(false);
        Assert.Null(await ConfigurationUpdates.ReadAsync(_store, names[0], default).ConfigureAwait(false));
    }
}
