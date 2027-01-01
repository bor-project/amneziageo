using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Fact]
    public async Task MixedRoutingCatalogApplicationAlsoAppliesPersonalAndExplicitWithdrawal()
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new PersonalPanel();
        var now = DateTimeOffset.UtcNow;
        PublishRouting(panel, OfficeCatalog, now);
        using var http = SubscriptionHttp.For(panel);
        var files = new CatalogFiles();
        var geo = new GeoConfigurator(_store, files);
        var offers = new ServerOffers(_store, geo: geo);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true, Offers = offers };
        var first = await EnrollAsync(service, panel, ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var origins = await _store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
        var shared = Assert.Single(origins);
        Assert.True(shared.ReadOnly);
        var office = _library.Text("Office");
        var north = _library.Text("North");
        var firstLimit = await ServerListsOnly.OfAsync(_store, "Office", office, ct).ConfigureAwait(false);
        var secondLimit = await ServerListsOnly.OfAsync(_store, "North", north, ct).ConfigureAwait(false);
        Assert.Equal(shared.ListId, firstLimit?.Pick);
        Assert.Equal(shared.ListId, secondLimit?.Pick);

        panel.Version++;
        var next = now.AddMinutes(1);
        var updated = OfficeCatalog.Replace("Office", "Updated", StringComparison.Ordinal);
        PublishRouting(panel, updated, next);
        var taken = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(taken.Ack.Ok, taken.Ack.Message);
        var applied = await _store.GetRoutingListStampAsync(shared.ListId, ct).ConfigureAwait(false);
        Assert.Equal("Updated", applied?.Name);
        panel.Version++;
        var removedAt = now.AddMinutes(2);
        PublishRouting(panel, string.Empty, removedAt);
        var removed = await service.RefreshAsync(PersonalSource, ct).ConfigureAwait(false);
        Assert.True(removed.Ack.Ok, removed.Ack.Message);
        var released = await _store.GetRoutingListOriginAsync(shared.ListId, ct).ConfigureAwait(false);
        Assert.False(released!.ReadOnly);
        var free = await ServerListsOnly.OfAsync(_store, "Office", office, ct).ConfigureAwait(false);
        Assert.Null(free);
    }

    [Fact]
    public async Task MixedRoutingCatalogApplicationKeepsSharedOwnerAndRestoresSelection()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = new CatalogFiles();
        var geo = new GeoConfigurator(_store, files);
        var offers = new ServerOffers(_store, geo: geo);
        var own = await geo.ApplyToRoutingListAsync(0, "Work", ["proxy|domain:mine.example"], ct).ConfigureAwait(false);
        var first = await CatalogMemberAsync("west", "home", "71", true, ct).ConfigureAwait(false);
        var second = await CatalogMemberAsync("west", "office", "72", false, ct).ConfigureAwait(false);
        var source = CatalogSource("west", "one.example", 1, true);
        await _store.SaveSubscriptionAsync(source, ct).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, "home", own, ct).ConfigureAwait(false);
        var disabled = new ConfigTransport("home", false, UseRouting: false);
        await _store.SetConfigTransportAsync(disabled, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);

        var origins = await _store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
        var applied = Assert.Single(origins);
        Assert.True(applied.ReadOnly);
        Assert.NotEqual(own, applied.ListId);
        var text = _library.Text("home");
        var limit = await ServerListsOnly.OfAsync(_store, "home", text, ct).ConfigureAwait(false);
        Assert.Equal(applied.ListId, limit?.Pick);
        var selected = await ConfigRouting.SelectedListAsync(_store, "home", ct).ConfigureAwait(false);
        Assert.Equal(applied.ListId, selected);
        var firstFree = first with { Profile = first.Profile! with { PresetIds = "[]", OnlyPresets = false } };
        await _store.SaveSubscriptionMemberAsync(firstFree, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);

        var restored = await ConfigRouting.SelectedListAsync(_store, "home", ct).ConfigureAwait(false);
        var transport = await _store.GetConfigTransportAsync("home", ct).ConfigureAwait(false);
        Assert.Equal(own, restored);
        Assert.False(transport!.UseRouting);
        var shared = await _store.GetRoutingListOriginAsync(applied.ListId, ct).ConfigureAwait(false);
        Assert.True(shared!.ReadOnly);

        var gone = second with { Present = false };
        await _store.SaveSubscriptionMemberAsync(gone, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var released = await _store.GetRoutingListOriginAsync(applied.ListId, ct).ConfigureAwait(false);
        Assert.False(released!.ReadOnly);
        var lists = await _store.ListRoutingListsAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, lists.Count);
    }

    [Fact]
    public async Task MixedRoutingCatalogApplicationSeparatesPublishersAndSurvivesRenameAndRestart()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = new CatalogFiles();
        var geo = new GeoConfigurator(_store, files);
        var offers = new ServerOffers(_store, geo: geo);
        await CatalogMemberAsync("west", "home", "71", false, ct).ConfigureAwait(false);
        await CatalogMemberAsync("east", "work", "72", false, ct).ConfigureAwait(false);
        var west = CatalogSource("west", "one.example", 1, true);
        var east = CatalogSource("east", "two.example", 1, true);
        await _store.SaveSubscriptionAsync(west, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionAsync(east, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var home = await ConfigRouting.SelectedListAsync(_store, "home", ct).ConfigureAwait(false);
        var work = await ConfigRouting.SelectedListAsync(_store, "work", ct).ConfigureAwait(false);
        Assert.NotNull(home);
        Assert.NotNull(work);
        Assert.NotEqual(home, work);

        var text = _library.Text("home");
        await _library.AddAsync("renamed", text, ct).ConfigureAwait(false);
        await _store.RenameSubscriptionMemberAsync("home", "renamed", ct).ConfigureAwait(false);
        await ConfigRouting.RenameListAsync(_store, "home", "renamed", ct).ConfigureAwait(false);
        var restarted = new ServerOffers(_store, geo: geo);
        await restarted.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var renamed = await ConfigRouting.SelectedListAsync(_store, "renamed", ct).ConfigureAwait(false);
        Assert.Equal(home, renamed);
        var lists = await _store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
        Assert.Equal(2, lists.Count);
        Assert.Contains(lists, item => item.Config == "renamed" && item.ReadOnly);
    }

    [Fact]
    public async Task MixedRoutingCatalogApplicationOffersEditableChangesAndTakesLockedRules()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = new CatalogFiles();
        var geo = new GeoConfigurator(_store, files);
        var offers = new ServerOffers(_store, geo: geo);
        await CatalogMemberAsync("west", "home", "71", false, ct).ConfigureAwait(false);
        var source = CatalogSource("west", "one.example", 1, false);
        await _store.SaveSubscriptionAsync(source, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var newer = CatalogSource("west", "one.example", 2, false);
        await _store.SaveSubscriptionAsync(newer, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var origins = await _store.ListRoutingListOriginsAsync(ct).ConfigureAwait(false);
        var editable = Assert.Single(origins);
        Assert.NotNull(editable.Pending);
        Assert.Contains("proxy|domain:site2.example", editable.Pending.Rules);
        var locked = CatalogSource("west", "one.example", 3, true);
        await _store.SaveSubscriptionAsync(locked, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var applied = await _store.GetRoutingListOriginAsync(editable.ListId, ct).ConfigureAwait(false);
        Assert.True(applied!.ReadOnly);
        Assert.Null(applied.Pending);
        var lists = await _store.ListRoutingListsAsync(ct).ConfigureAwait(false);
        var current = Assert.Single(lists);
        var rules = current.Rules.Select(GeoConfigurator.FormatWithRole);
        Assert.Contains("proxy|domain:site3.example", rules);
    }

    [Fact]
    public async Task MixedRoutingCatalogApplicationRetriesMissingGeoFilesWithoutMovingLocalSources()
    {
        var ct = TestContext.Current.CancellationToken;
        var files = new CatalogFiles();
        var geo = new GeoConfigurator(_store, files);
        var downloads = new List<GeoSource>();
        var offers = new ServerOffers(_store, geo: geo, fetch: downloads.AddRange);
        var local = new GeoSource("base", "geoip", "https://local.example/geoip.dat", 1);
        await _store.SaveGeoSourceAsync(local, ct).ConfigureAwait(false);
        await CatalogMemberAsync("west", "home", "71", false, ct).ConfigureAwait(false);
        var source = CatalogSource("west", "one.example", 1, false);
        await _store.SaveSubscriptionAsync(source, ct).ConfigureAwait(false);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        var first = Assert.Single(downloads);
        Assert.NotEqual(local.Name, first.Name);
        await offers.ApplySubscriptionsAsync(_library, ct).ConfigureAwait(false);
        Assert.Equal(2, downloads.Count);
        Assert.Equal(first, downloads[1]);
        var sources = await _store.ListGeoSourcesAsync(ct).ConfigureAwait(false);
        Assert.Contains(local, sources);
        Assert.Contains(first, sources);
    }

    private async Task<SubscriptionMember> CatalogMemberAsync(
        string source,
        string name,
        string id,
        bool only,
        CancellationToken ct)
    {
        var text = Config(name);
        await _library.AddAsync(name, text, ct).ConfigureAwait(false);
        var hash = ConfigurationRevision.Of(text);
        var profile = new SubscriptionProfile(id, 0)
        {
            AppliedHash = hash,
            PresetIds = """["common"]""",
            OnlyPresets = only,
        };
        var member = new SubscriptionMember(source, id, name) { Profile = profile };
        await _store.SaveSubscriptionMemberAsync(member, ct).ConfigureAwait(false);
        return member;
    }

    private static Subscription CatalogSource(string name, string host, int version, bool readOnly)
    {
        var updated = DateTimeOffset.UnixEpoch.AddDays(version);
        var rules = new[] { $"proxy|domain:site{version}.example" };
        var preset = new { id = "common", name = "Work", rules, updated, readOnly, @default = true };
        var file = new { name = "base", kind = "geoip", url = "https://geo.example/db.dat" };
        var wire = new { presets = new[] { preset }, sources = new { items = new[] { file } } };
        var body = JsonSerializer.Serialize(wire);
        var bytes = Encoding.UTF8.GetBytes(body);
        var revision = SubscriptionCodec.Digest(bytes);
        var url = $"https://{host}/s/{name}?format=mixed";
        return new Subscription(name, url) { RoutingCatalogRevision = revision, RoutingCatalogPayload = body };
    }

    private sealed class CatalogFiles : IGeoFileStore
    {
        public byte[]? Read(string name) => null;
        public Stream? OpenRead(string name) => null;
        public Task WriteAsync(string name, byte[] data, CancellationToken ct = default) => Task.CompletedTask;
    }
}
#pragma warning restore xUnit1030
