using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Exercises an exported panel profile with an isolated persistent installation.
/// </summary>
public sealed class XrayPanelTests
{
    private const string Config = "round-trip";

    [Fact]
    public Task SignedXrayPanelRoundTrip() => CheckAsync("offered");

    [Fact]
    public Task SignedXrayPanelUnpublished() => CheckAsync("unpublished");

    [Fact]
    public Task SignedXrayPanelRevoked() => CheckAsync("revoked");

    private static async Task CheckAsync(string expected)
    {
        var file = Environment.GetEnvironmentVariable("AG_XRAY_PANEL_FILE");
        var directory = Environment.GetEnvironmentVariable("AG_XRAY_PANEL_STATE");
        var mode = Environment.GetEnvironmentVariable("AG_XRAY_PANEL_EXPECT") ?? "offered";
        if (string.IsNullOrEmpty(file) || expected != mode)
        {
            Assert.Skip("An isolated live panel fixture is required.");
        }

        Assert.True(!string.IsNullOrEmpty(directory) && Path.IsPathFullyQualified(directory) && Directory.Exists(directory),
            "An isolated state directory is required.");
        var ct = TestContext.Current.CancellationToken;
        var path = Path.Combine(directory!, "xray-round-trip.db");
        var store = new SqliteStateStore(path);
        var stage = "input";
        try
        {
            var raw = await File.ReadAllTextAsync(file!, ct).ConfigureAwait(false);
            var exported = raw.Trim();
            var ticket = XrayHelloVerifier.ReadTicket(exported);
            Assert.NotNull(ticket);
            var unsigned = XrayHelloVerifier.UnsignedLink(exported);

            stage = "storage";
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var existing = await store.GetConfigTextAsync(Config, ct).ConfigureAwait(false);
            var previousId = await store.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
            if (existing is null)
            {
                await store.SaveConfigAsync(Config, unsigned, ct).ConfigureAwait(false);
            }
            else
            {
                Assert.False(string.IsNullOrEmpty(previousId));
            }

            stage = "import";
            var imported = await XrayOrigin.ImportAsync(store, Config, exported, ct).ConfigureAwait(false);
            Assert.True(imported);
            var current = existing ?? unsigned;
            var prior = await ServerOfferStore.KeptAsync(store, Config, current, ct).ConfigureAwait(false);
            var offers = new ServerOffers(store);
            stage = "signed hello";
            var offer = await offers.AskAsync(Config, current, ct).ConfigureAwait(false);
            var kept = await ServerOfferStore.KeptAsync(store, Config, current, ct).ConfigureAwait(false);
            if (expected != "revoked")
            {
                Assert.True(kept is { Heard: true, Misses: 0 } && (prior is null || kept.Asked > prior.Asked));
            }
            var id = await store.GetSettingAsync(XrayOrigin.InstallationKey, ct).ConfigureAwait(false);
            Assert.True(id is { Length: 48 } && (previousId is null || previousId == id));
            var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
            if (expected == "revoked")
            {
                stage = "signed revocation";
                var remaining = await store.GetConfigTextAsync(Config, ct).ConfigureAwait(false);
                var target = await XrayOrigin.TargetAsync(store, Config, current, ct).ConfigureAwait(false);
                var accepted = await XrayOrigin.ImportAsync(store, Config, exported, ct).ConfigureAwait(false);
                Assert.True(!offer.Ours && members.Count == 0 && subscriptions.Count == 0
                    && target is null && remaining == current && !accepted);
                return;
            }

            if (expected == "unpublished")
            {
                stage = "signed unpublished";
                var retained = await XrayOrigin.ReadAsync(store, Config, ct).ConfigureAwait(false);
                var standalone = await store.GetConfigTextAsync(Config, ct).ConfigureAwait(false);
                Assert.True(!offer.Ours && members.Count == 0 && subscriptions.Count == 0
                    && retained is not null && standalone == current);
                return;
            }

            stage = "signed offered";
            var source = offer.Subscription();
            Assert.True(offer.Ours && source is not null && subscriptions.Count == 1 && members.Count == 1);
            Assert.True(subscriptions[0].FromHello && subscriptions[0].Url == source!.Url
                && members[0].ConfigName == Config && members[0].MemberId == ticket.Member
                && members[0].SourceId == ticket.Subscription && members[0].Issuer == ticket.Issuer.ToString("D"));

            stage = "subscription";
            var handler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false };
            using var client = new HttpClient(handler);
            using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance);
            var library = new Library(store);
            var service = new SubscriptionService(http, store, library);
            var result = await service.CheckForConfigAsync(Config, ct, autoApply: true).ConfigureAwait(false);
            Assert.True(result.Ack.Ok && result.Added == 0 && result.Gone == 0);
            var loaded = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            Assert.True(loaded.Count == 1 && loaded[0].Variants.Length > 0);
            var hash = ConfigurationRevision.Of(loaded[0].Variants);
            Assert.True(hash == source!.ConfigurationRevision);

            stage = "reimport";
            var repeated = await XrayOrigin.ImportAsync(store, Config, exported, ct).ConfigureAwait(false);
            var names = await store.ListConfigNamesAsync(ct).ConfigureAwait(false);
            var active = await store.GetConfigTextAsync(Config, ct).ConfigureAwait(false);
            var saved = await XrayOrigin.ExportAsync(store, Config, ct).ConfigureAwait(false);
            Assert.True(repeated && names.Count == 1 && names[0] == Config && saved == exported
                && active is not null && active == XrayHelloVerifier.UnsignedLink(active));

            stage = "reopen";
            var reopened = new SqliteStateStore(path);
            await reopened.InitializeAsync(ct).ConfigureAwait(false);
            var persisted = await reopened.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
            var installation = await XrayOrigin.HwidAsync(reopened, ct).ConfigureAwait(false);
            var origin = await XrayOrigin.ReadAsync(reopened, Config, ct).ConfigureAwait(false);
            Assert.True(installation == id && origin?.Profile == ticket.Profile && persisted.Count == 1
                && persisted[0].Variants == loaded[0].Variants);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            var type = ex.GetType().Name;
            var reason = $"Panel verification failed at {stage} ({type}).";
            Assert.Fail(reason);
        }
        finally
        {
            store.ClearPool();
        }
    }

    private sealed class Library : ISubscriptionLibrary
    {
        private readonly SqliteStateStore _store;

        /// <summary>
        /// ctor
        /// </summary>
        public Library(SqliteStateStore store)
        {
            _store = store;
        }

        public async Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct) =>
            await _store.ListConfigNamesAsync(ct).ConfigureAwait(false);

        public Task<string?> TextAsync(string name, CancellationToken ct) => _store.GetConfigTextAsync(name, ct);

        public Task EditAsync(string name, string confText, CancellationToken ct) => _store.SaveConfigAsync(name, confText, ct);

        public Task AddAsync(string name, string confText, CancellationToken ct) => throw new InvalidOperationException();

        public Task DropAsync(string name, CancellationToken ct) => throw new InvalidOperationException();

        public Task RemoveAsync(string name, CancellationToken ct) => throw new InvalidOperationException();
    }
}
