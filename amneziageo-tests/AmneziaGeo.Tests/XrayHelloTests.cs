#if DEBUG
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030

[CollectionDefinition("XrayHello", DisableParallelization = true)]
public sealed class XrayHelloCollection
{
}

[Collection("XrayHello")]
public sealed class XrayHelloTests : IAsyncLifetime
{
    private const string Variable = "AG_XRAY_HELLO";
    private const string Link = "vless://2e423221-c20b-4adc-9362-88509bb08e2f@office.example:443#Office";
    private const string Digest = "bf0a97634c87b8af6c64ad5fc23ed6bcb0c0b3d5d01a2e2d27f3dba6f714cee2";
    private const string Name = "office";
    private const string Source = "https://subscription.example/list";
    private static readonly (string Config, string? Text)[] Targets = [(Name, Link)];
    private static readonly CancellationToken Token = CancellationToken.None;

    private readonly string? _previous = Environment.GetEnvironmentVariable(Variable);
    private readonly DirectoryInfo _folder = Directory.CreateTempSubdirectory("ag-xray-");
    private SqliteStateStore _store = null!;
    private string _path = string.Empty;
    private int _requests;

    public async ValueTask InitializeAsync()
    {
        _path = Path.Combine(_folder.FullName, "hello.json");
        var db = Path.Combine(_folder.FullName, "state.db");
        _store = new SqliteStateStore(db);
        await _store.InitializeAsync().ConfigureAwait(false);
        await _store.SaveConfigAsync(Name, Link).ConfigureAwait(false);
        Environment.SetEnvironmentVariable(Variable, _path);
    }

    public ValueTask DisposeAsync()
    {
        Environment.SetEnvironmentVariable(Variable, _previous);
        _store.ClearPool();
        _folder.Delete(true);
        return ValueTask.CompletedTask;
    }

    [Fact]
    public async Task WarmUnaskedBindsSubscriptionAndListsWithoutTransportProxies()
    {
        WriteOffer();
        var offers = Offers();
        var ready = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        offers.Received += name => ready.TrySetResult(name);
        var asking = await offers.WarmUnaskedAsync(Targets, null, Token).ConfigureAwait(false);
        Assert.Single(asking);
        var timeout = TimeSpan.FromSeconds(10);
        var received = await ready.Task.WaitAsync(timeout).ConfigureAwait(false);
        Assert.Equal(Name, received);
        var again = await offers.WarmUnaskedAsync(Targets, null, Token).ConfigureAwait(false);
        Assert.Empty(again);
        await offers.AskEachAsync(Targets, null, Token).ConfigureAwait(false);

        var kept = await offers.OfferAsync(Name, Link, Token).ConfigureAwait(false);
        Assert.True(kept.Ours);
        Assert.False(kept.HasProxyCatalog);
        Assert.Equal(0, kept.WebSocketPort);
        var proxies = await _store.GetTransportProxyStateAsync(Token).ConfigureAwait(false);
        Assert.Empty(proxies.Publications);
        Assert.Empty(proxies.Selections);
        var subscriptions = await _store.ListSubscriptionsAsync().ConfigureAwait(false);
        var bound = Assert.Single(subscriptions);
        Assert.True(bound.FromHello);
        Assert.Equal(Source, bound.Url);
        var members = await _store.ListSubscriptionMembersAsync().ConfigureAwait(false);
        var member = Assert.Single(members);
        Assert.Equal(Name, member.ConfigName);
        var lists = await _store.ListRoutingListsAsync().ConfigureAwait(false);
        var preset = Assert.Single(lists);
        Assert.Equal("Office", preset.Name);
        var selected = await ConfigRouting.SelectedListAsync(_store, Name, Token).ConfigureAwait(false);
        Assert.Equal(preset.Id, selected);
        Assert.Equal(0, _requests);
    }

    [Fact]
    public async Task CacheRequiresAnExactProfileAndAnExplicitSource()
    {
        WriteOffer();
        var offers = Offers();
        var answer = await offers.AskAsync(Name, Link, Token).ConfigureAwait(false);
        Assert.True(answer.Ours);
        var key = ServerOfferStore.Key(Name);
        var data = await _store.GetSettingAsync(key, Token).ConfigureAwait(false);
        Assert.DoesNotContain("2e423221", data);
        var other = Link.Replace("Office", "Elsewhere", StringComparison.Ordinal);
        var mismatch = await offers.OfferAsync(Name, other, Token).ConfigureAwait(false);
        Assert.False(mismatch.Ours);
        var skipped = await offers.AskAsync("other", other, Token).ConfigureAwait(false);
        Assert.False(skipped.Ours);

        File.WriteAllText(_path, "{");
        var stale = await offers.AskAsync(Name, Link, Token).ConfigureAwait(false);
        Assert.True(stale.Ours);
        Environment.SetEnvironmentVariable(Variable, null);
        var unavailable = await offers.OfferAsync(Name, Link, Token).ConfigureAwait(false);
        Assert.False(unavailable.Ours);
        var result = await offers.AskAsync(Name, Link, Token).ConfigureAwait(false);
        Assert.False(result.Ours);
        Assert.Equal(0, _requests);
    }

    [Fact]
    public async Task ManualRefreshAppliesPolicyChangesAndResetsRoutingCache()
    {
        WriteOffer();
        var offers = Offers();
        await offers.AskAsync(Name, Link, Token).ConfigureAwait(false);
        var notified = new List<string>();
        Task Notify(string name)
        {
            notified.Add(name);
            return Task.CompletedTask;
        }

        WriteOffer(holdTraffic: true);
        await offers.AskEachAsync(Targets, Notify, Token).ConfigureAwait(false);
        Assert.Single(notified);
        var before = ServerOfferStore.CacheGeneration(_store, Name);
        WriteOffer(holdTraffic: true, revision: 'b');
        await offers.AskEachAsync(Targets, Notify, Token).ConfigureAwait(false);
        Assert.Equal(2, notified.Count);
        var after = ServerOfferStore.CacheGeneration(_store, Name);
        Assert.True(after > before);
        var kept = await offers.OfferAsync(Name, Link, Token).ConfigureAwait(false);
        var expected = new string('b', 64);
        Assert.Equal(expected, kept.RoutingRevision);
        var local = new ConfigTransport(Name, false, HoldTraffic: false);
        var effective = ClientProfileSettings.Resolve(Name, Link, local, null, kept);
        Assert.Equal(ProfileChoice.Hold, effective.Locked);
        Assert.True(effective.Transport?.HoldTraffic);
        var subscriptions = await _store.ListSubscriptionsAsync().ConfigureAwait(false);
        var bound = Assert.Single(subscriptions);
        Assert.True(bound.Stale);
        Assert.Equal(0, _requests);
    }

    private ServerOffers Offers()
    {
        var files = new NoFiles();
        var geo = new GeoConfigurator(_store, files);
        return new ServerOffers(_store, geo: geo, ask: (_, _) =>
        {
            _requests++;
            throw new InvalidOperationException();
        });
    }

    private void WriteOffer(bool holdTraffic = false, char revision = 'a')
    {
        var version = new string(revision, 64);
        var response = new
        {
            server = "amneziageo",
            version = "1",
            features = new
            {
                subscription = new { url = Source, revision = version },
                routing = new { revision = version },
                clientSettings = new { holdTraffic = new { value = holdTraffic, policy = "required" } },
                websocket = new { port = 8446, path = "ws" },
                proxies = new { version = 1 },
                presets = new
                {
                    lists = new[]
                    {
                        new
                        {
                            id = "0f8fad5b-d9cb-469f-a165-70867728950e",
                            name = "Office",
                            rules = new[] { "proxy|geosite:youtube" },
                            @default = true,
                            source = "vpn.example-office",
                            updated = "2026-10-08T09:00:00+00:00"
                        }
                    }
                }
            }
        };
        var map = new Dictionary<string, object> { [Digest] = response };
        var json = JsonSerializer.Serialize(map);
        File.WriteAllText(_path, json);
    }

    private sealed class NoFiles : IGeoFileStore
    {
        public byte[]? Read(string name) => null;

        public Stream? OpenRead(string name) => null;

        public Task WriteAsync(string name, byte[] data, CancellationToken ct = default) => Task.CompletedTask;
    }
}
#endif
