using System.Net;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    private const string Vless = "vless://11111111-2222-3333-4444-555555555555@one.example:443?security=tls&type=ws&path=%2Fa#Paris";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task XrayImportIsDeferredWithoutSavingProfilesOrSubscriptions(bool encoded)
    {
        var ct = TestContext.Current.CancellationToken;
        var subscription = Fresh();
        var bytes = Encoding.UTF8.GetBytes(Vless);
        _feed.Body = encoded ? Convert.ToBase64String(bytes) : Vless;
        using var http = SubscriptionHttp.For(_feed);
        var service = new SubscriptionService(http, _store, _library);

        var result = await service.AddAsync([subscription.Url], ct).ConfigureAwait(false);

        Assert.False(result.Ack.Ok);
        Assert.True(IpcMessage.TryParse(result.Ack.Message, out var key, out _));
        Assert.Equal(XrayLinkCodec.ImportUnavailableMessageKey, key);
        Assert.Empty(_library.Names);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        Assert.Empty(subscriptions);
    }

    [Fact]
    public async Task ReimportOfAnXraySubscriptionUsesTheExistingProfile()
    {
        var ct = TestContext.Current.CancellationToken;
        var subscription = Fresh();
        var bytes = Encoding.UTF8.GetBytes(Vless);
        _feed.Body = Convert.ToBase64String(bytes);
        using var http = SubscriptionHttp.For(_feed);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var first = await service.AddAsync([subscription.Url, "source", "custom"], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var changed = Vless.Replace("%2Fa", "%2Fb", StringComparison.Ordinal);
        _feed.Body = changed;
        var repeated = await service.AddAsync([subscription.Url, "other"], ct).ConfigureAwait(false);
        Assert.True(repeated.Ack.Ok, repeated.Ack.Message);
        Assert.Equal("source", repeated.Name);
        Assert.Equal(0, repeated.Added);
        Assert.Equal(1, repeated.Updated);
        var name = Assert.Single(_library.Names);
        Assert.Equal("custom", name);
        var actual = _library.Text(name);
        Assert.Equal(changed, actual);
    }

    [Fact]
    public async Task ExplicitImportAfterHelloDoesNotAddTheSameNodeTwice()
    {
        var ct = TestContext.Current.CancellationToken;
        var original = Fresh();
        var offered = new OfferedSubscription(original.Url, "revision", "");
        var now = DateTimeOffset.UtcNow;
        await _library.AddAsync("personal", Vless, ct).ConfigureAwait(false);
        var bound = await SubscriptionBinding.BindAsync(_store, "personal", Vless, offered, now, ct).ConfigureAwait(false);
        Assert.True(bound);
        var rebound = await SubscriptionBinding.BindAsync(_store, "personal", Vless, offered, now, ct).ConfigureAwait(false);
        Assert.False(rebound);
        var duplicate = await SubscriptionBinding.BindAsync(_store, "copy", Vless, offered, now, ct).ConfigureAwait(false);
        Assert.False(duplicate);
        _feed.Body = Vless;
        using var http = SubscriptionHttp.For(_feed);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var result = await service.AddAsync([original.Url], ct).ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Updated);
        var members = await _store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        var member = Assert.Single(members);
        Assert.Equal("personal", member.ConfigName);
        Assert.Single(_library.Names);
    }

    [Fact]
    public async Task ForeignXraySourceCannotImportAwg()
    {
        var ct = TestContext.Current.CancellationToken;
        var subscription = Fresh();
        var config = Config("work");
        var link = Link(config);
        var mixed = $"{Vless}\n{link}";
        using var http = SubscriptionHttp.For(_feed);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        _feed.Body = mixed;
        var refused = await service.AddAsync([subscription.Url], ct).ConfigureAwait(false);
        Assert.True(refused.Foreign);
        Assert.Empty(_library.Names);
        _feed.Body = Vless;
        var first = await service.AddAsync([subscription.Url], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        _feed.Body = mixed;
        var result = await service.RefreshAsync([], ct).ConfigureAwait(false);
        Assert.False(result.Ack.Ok);
        Assert.Single(_library.Names);
        Assert.Empty(_library.Dropped);
    }

#if DEBUG
    private static ServerOffer MirrorOffer(string url, params object[] entries)
    {
        var features = new Dictionary<string, JsonElement>
        {
            [ServerOffer.SubscriptionFeature] = JsonSerializer.SerializeToElement(new { url }),
            [SubscriptionRefresher.XrayMirrors] = JsonSerializer.SerializeToElement(new { entries }),
        };
        return new ServerOffer("1", "sample", features);
    }

    [Fact]
    public async Task TrustedXrayMirrorChangesOnlyTheEndpointAndSupportsPreview()
    {
        var ct = TestContext.Current.CancellationToken;
        var subscription = Fresh();
        _feed.Body = Vless;
        await _refresher.RefreshAsync(subscription, ct).ConfigureAwait(false);
        var key = SubscriptionMerge.KeyRemark(Vless);
        var node = new { key, host = "new.example", port = 1443 };
        var mirror = new { type = "trusted", revision = 2, members = new[] { node } };
        var offer = MirrorOffer(subscription.Url, mirror);
        using var http = SubscriptionHttp.For(_feed);
        var reader = new SubscriptionRefresher(http, _store, _library)
        {
            ReadXrayOffer = (_, _, _) => Task.FromResult(offer),
        };
        _feed.Status = HttpStatusCode.ServiceUnavailable;
        var preview = await reader.CheckAsync(subscription, ct).ConfigureAwait(false);
        Assert.True(preview.Ok, preview.Error);
        var held = _library.Text("Paris");
        Assert.Equal(Vless, held);
        var pending = await ConfigurationUpdates.ReadAsync(_store, "Paris", ct).ConfigureAwait(false);
        Assert.NotNull(pending);
        var result = await reader.ApplyAsync(subscription, "Paris", pending.Revision, ct).ConfigureAwait(false);
        Assert.True(result.Ok, result.Error);
        Assert.Equal(1, result.Updated);
        var expected = Vless.Replace("one.example:443", "new.example:1443", StringComparison.Ordinal);
        var actual = _library.Text("Paris");
        Assert.Equal(expected, actual);
        var repeat = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.True(repeat.Ok, repeat.Error);
        Assert.Equal(0, repeat.Updated);
        var older = new { type = "trusted", revision = 1, members = new[] { node } };
        offer = MirrorOffer(subscription.Url, older);
        var rejected = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.False(rejected.Ok);
        _feed.Status = HttpStatusCode.OK;
        _feed.Body = expected;
        var restored = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.True(restored.Ok, restored.Error);
        Assert.Equal(0, restored.Added);
        Assert.Single(_library.Names);
    }

    [Theory]
    [InlineData("trusted", false)]
    [InlineData("own", true)]
    public async Task OnlyAnOwnXrayMirrorMaySupplyTheWholeProfile(string type, bool accept)
    {
        var ct = TestContext.Current.CancellationToken;
        var subscription = Fresh();
        _feed.Body = Vless;
        await _refresher.RefreshAsync(subscription, ct).ConfigureAwait(false);
        var key = SubscriptionMerge.KeyRemark(Vless);
        var link = Vless.Replace("11111111", "99999999", StringComparison.Ordinal);
        var node = new { key, link };
        var mirror = new { type, revision = 2, members = new[] { node } };
        var offer = MirrorOffer(subscription.Url, mirror);
        using var http = SubscriptionHttp.For(_feed);
        var reader = new SubscriptionRefresher(http, _store, _library)
        {
            ReadXrayOffer = (_, _, _) => Task.FromResult(offer),
        };

        _feed.Status = HttpStatusCode.Forbidden;
        var denied = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.False(denied.Ok);
        var before = _library.Text("Paris");
        Assert.Equal(Vless, before);
        _feed.Status = HttpStatusCode.ServiceUnavailable;
        var result = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.Equal(accept, result.Ok);
        var expected = accept ? link : Vless;
        var current = _library.Text("Paris");
        Assert.Equal(expected, current);
        Assert.Single(_library.Names);
    }

    [Fact]
    public async Task MixedFeedNeedsAllMirrorsBeforeWritingAnyChanges()
    {
        var ct = TestContext.Current.CancellationToken;
        var subscription = Fresh();
        var config = Config("work");
        var link = Link(config);
        _feed.Body = $"{Vless}\n{link}";
        var initial = await _refresher.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.Equal(2, initial.Added);
        var key = SubscriptionMerge.KeyRemark(Vless);
        var node = new { key, host = "new.example", port = 1443 };
        var mirror = new { type = "trusted", revision = 2, members = new[] { node } };
        var offer = MirrorOffer(subscription.Url, mirror);
        using var http = SubscriptionHttp.For(_feed);
        var reader = new SubscriptionRefresher(http, _store, _library)
        {
            ReadXrayOffer = (_, _, _) => Task.FromResult(offer),
        };
        _feed.Status = HttpStatusCode.ServiceUnavailable;
        var result = await reader.RefreshAsync(subscription, ct).ConfigureAwait(false);
        Assert.False(result.Ok);
        Assert.Equal(0, result.Updated);
        var current = _library.Text("Paris");
        Assert.Equal(Vless, current);
        Assert.Equal(2, _library.Names.Count);
    }
#endif
}
