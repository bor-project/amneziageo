using System.Net;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task HappHeadersAndBodyBecomeScopedRecommendationsAlongsideWorkingXray(bool encoded)
    {
        var ct = TestContext.Current.CancellationToken;
        var bodyLink = HappProfile("Home", "10.0.0.0/8", 10, true);
        var headerLink = HappProfile("Work", "192.0.2.42", 20, false);
        var body = $"{bodyLink}\n{Vless}";
        using var feed = new HappFeed { Body = Packed(body, encoded), Headers = [headerLink] };
        using var http = SubscriptionHttp.For(feed);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var source = Fresh();
        var result = await service.AddAsync([source.Url, "happ"], ct).ConfigureAwait(false);
        Assert.True(result.Ack.Ok, result.Ack.Message);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var stored = Assert.Single(subscriptions);
        var memberRows = await _store.ListSubscriptionMembersAsync(stored.Name, ct).ConfigureAwait(false);
        var member = Assert.Single(memberRows);
        Assert.Null(member.Profile);
        Assert.Equal(Vless, _library.Text(member.ConfigName));

        using var doc = JsonDocument.Parse(stored.RoutingCatalogPayload);
        var root = doc.RootElement;
        var scope = root.GetProperty("happ").GetBoolean();
        Assert.True(scope);
        var presets = root.GetProperty("presets");
        var names = presets.EnumerateArray().Select(preset => preset.GetProperty("name").GetString()).ToArray();
        Assert.Equal(new[] { "Work", "Home" }, names);
        var offered = ServerOffer.Preset(presets[0]);
        Assert.NotNull(offered);
        Assert.False(offered.ReadOnly);
        Assert.False(offered.Default);
        Assert.False(offered.Full);
        Assert.Contains("direct|cidr:192.0.2.42/32", offered.Rules);
        Assert.Contains("block|geosite:ads", offered.Rules);
        Assert.Contains("proxy|domain:example.org", offered.Rules);
        Assert.DoesNotContain("direct|geoip:local-db", offered.Rules);
        var profile = root.GetProperty("profiles")[0];
        var sourceRules = profile.GetProperty("preset").GetProperty("rules");
        var recorded = sourceRules.EnumerateArray().Select(rule => rule.GetString()).ToArray();
        Assert.Contains("direct|geoip:local-db", recorded);
        var sources = root.GetProperty("sources").GetProperty("items").GetArrayLength();
        Assert.Equal(1, sources);
        var globalSources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        Assert.DoesNotContain(globalSources, item => item.Url == "https://example.test/geoip.dat");
    }

    [Fact]
    public async Task HappRefreshKeepsGoodConfigurationsAndRejectsAnOlderRoutingVersion()
    {
        var ct = TestContext.Current.CancellationToken;
        var current = HappProfile("Home", "192.0.2.0/24", 50, true);
        var stale = HappProfile("Home", "198.51.100.0/24", 49, true);
        var malformed = "happ://routing/add/" + new string('A', 100 * 1024);
        using var feed = new HappFeed { Body = $"{current}\n{Vless}" };
        using var http = SubscriptionHttp.For(feed);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var source = Fresh();
        var imported = await service.AddAsync([source.Url], ct).ConfigureAwait(false);
        Assert.True(imported.Ack.Ok, imported.Ack.Message);
        var rows = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var first = Assert.Single(rows);
        Assert.NotEmpty(first.RoutingCatalogRevision);

        var validLink = Vless.Replace("%2Fa", "%2Fb", StringComparison.Ordinal);
        feed.Body = $"{stale}\n{malformed}\n{validLink}";
        var refresh = await service.RefreshAsync([first.Name], ct).ConfigureAwait(false);
        Assert.True(refresh.Ack.Ok, refresh.Ack.Message);
        rows = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var kept = Assert.Single(rows);
        Assert.Equal(first.RoutingCatalogRevision, kept.RoutingCatalogRevision);
        Assert.Equal(validLink, _library.Text("Paris"));

        feed.Body = validLink;
        feed.Headers = ["happ://routing/off"];
        var revoked = await service.RefreshAsync([first.Name], ct).ConfigureAwait(false);
        Assert.True(revoked.Ack.Ok, revoked.Ack.Message);
        rows = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var cleared = Assert.Single(rows);
        Assert.Empty(cleared.RoutingCatalogRevision);
        Assert.Empty(cleared.RoutingCatalogPayload);
        Assert.Equal(validLink, _library.Text("Paris"));
    }

    [Fact]
    public void HappScopedGeoOnlyProfileStaysInMetadataWithoutBecomingAWorkingPreset()
    {
        var address = new Uri("https://example.test/subscribe");
        var payload = """{"Name":"Scoped","GlobalProxy":"true","Geoipurl":"https://example.test/own.dat","BlockIp":["geoip:private"]}""";
        var bytes = Encoding.UTF8.GetBytes(payload);
        var pack = Convert.ToBase64String(bytes);
        var link = "happ://routing/add/" + pack;
        var offered = HappRoutingCodec.Read(address, Vless, [link]);
        var catalog = HappRoutingCodec.Merge(offered, string.Empty, DateTimeOffset.UtcNow);
        Assert.NotNull(catalog);
        using var document = JsonDocument.Parse(catalog.Payload);
        var root = document.RootElement;
        var presets = root.GetProperty("presets");
        var length = presets.GetArrayLength();
        Assert.Equal(0, length);
        var profile = root.GetProperty("profiles")[0];
        var rules = profile.GetProperty("preset").GetProperty("rules");
        var saved = rules[0].GetString();
        Assert.Equal("block|geoip:private", saved);
    }

    private static string HappProfile(string name, string address, long version, bool full)
    {
        var profile = new
        {
            Name = name,
            LastUpdated = version,
            GlobalProxy = full,
            DirectIp = new[] { address, "geoip:local-db" },
            ProxySites = new[] { "domain:example.org" },
            BlockSites = new[] { "geosite:ads" },
            Geoipurl = "https://example.test/geoip.dat",
            RouteOrder = new[] { "block", "direct", "proxy" },
        };
        var bytes = JsonSerializer.SerializeToUtf8Bytes(profile);
        var encoded = Convert.ToBase64String(bytes);
        return "happ://routing/onadd/" + encoded;
    }

    private static string Packed(string body, bool encoded)
    {
        var bytes = Encoding.UTF8.GetBytes(body);
        return encoded ? Convert.ToBase64String(bytes) : body;
    }

    private sealed class HappFeed : HttpMessageHandler
    {
        public string Body { get; set; } = string.Empty;
        public string[] Headers { get; set; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            var response = new HttpResponseMessage(HttpStatusCode.OK)
            {
                Content = new StringContent(Body, Encoding.UTF8, "text/plain"),
            };
            response.Headers.TryAddWithoutValidation("routing", Headers);
            return Task.FromResult(response);
        }
    }
}
