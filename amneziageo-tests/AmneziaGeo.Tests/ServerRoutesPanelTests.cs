using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Проверяет выдачу маршрутов панелью на выделенном хранилище клиента.
/// </summary>
public sealed class ServerRoutesPanelTests
{
    private const string Config = "round-trip";

    [Fact]
    public Task PublishedRoutesSurviveRefreshAndReopen() => VerifyAsync();

    private static async Task VerifyAsync()
    {
        var file = Environment.GetEnvironmentVariable("AG_ROUTES_PANEL_FILE");
        if (string.IsNullOrEmpty(file))
        {
            Assert.Skip("An isolated live panel fixture is required.");
        }

        var state = Environment.GetEnvironmentVariable("AG_ROUTES_PANEL_STATE");
        var source = Environment.GetEnvironmentVariable("AG_ROUTES_PANEL_SOURCE");
        var address = Environment.GetEnvironmentVariable("AG_ROUTES_PANEL_EXPECT");
        var same = Environment.GetEnvironmentVariable("AG_ROUTES_PANEL_SAME_CONFIG") == "1";
        var valid = !string.IsNullOrEmpty(state) && Path.IsPathFullyQualified(state) && Directory.Exists(state);
        Assert.True(valid, "An isolated state directory is required.");
        var path = Path.Combine(state!, "server-routes.db");
        var store = new SqliteStateStore(path);
        var ct = TestContext.Current.CancellationToken;
        var stage = "input";
        try
        {
            var raw = await File.ReadAllTextAsync(file, ct).ConfigureAwait(false);
            var input = raw.Trim();
            await store.InitializeAsync(ct).ConfigureAwait(false);
            var existing = await store.ListConfigNamesAsync(ct).ConfigureAwait(false);
            var previous = new Dictionary<string, string?>();
            foreach (var name in existing)
            {
                previous[name] = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
            }

            if (PersonalInvitation.LooksLike(input))
            {
                stage = "subscription";
                var transport = new Counter();
                using var client = new HttpClient(transport);
                using var http = new GeoHttp(client, NullLogger<GeoHttp>.Instance) { SubscriptionTransport = client };
                var library = new Library(store);
                var service = new SubscriptionService(http, store, library) { XrayImportEnabled = true };
                var args = new[] { input, Config };
                var result = previous.Count == 0
                    ? await service.AddAsync(args, ct).ConfigureAwait(false)
                    : await service.RefreshAsync([], ct).ConfigureAwait(false);
                Assert.True(result.Ack.Ok);
                stage = "subscription refresh";
                var downloads = transport.Downloads;
                var refreshed = await service.RefreshAsync([], ct).ConfigureAwait(false);
                Assert.True(refreshed.Ack.Ok && refreshed is { Added: 0, Updated: 0, Gone: 0 });
                Assert.Equal(downloads, transport.Downloads);
                if (same)
                {
                    Assert.Equal(0, downloads);
                }
            }
            else
            {
                stage = "import";
                var xray = XrayHelloVerifier.ReadTicket(input) is not null;
                var text = xray ? XrayHelloVerifier.UnsignedLink(input) : VpnLinkCodec.TryDecode(input)?.ConfText;
                Assert.NotNull(text);
                if (previous.Count == 0)
                {
                    await store.SaveConfigAsync(Config, text, ct).ConfigureAwait(false);
                }
                else
                {
                    Assert.True(previous[Config] == text);
                }

                if (xray)
                {
                    var imported = await XrayOrigin.ImportAsync(store, Config, input, ct).ConfigureAwait(false);
                    Assert.True(imported);
                }

                var offers = new ServerOffers(store);
                stage = "hello";
                var offer = await offers.AskAsync(Config, text, ct).ConfigureAwait(false);
                Assert.True(offer.Routes is { State: "ready" });
                stage = "conditional hello";
                var next = await offers.AskAsync(Config, text, ct).ConfigureAwait(false);
                var kept = await ServerOfferStore.KeptAsync(store, Config, text, ct).ConfigureAwait(false);
                Assert.True(kept is { Heard: true, Misses: 0 } && next.Routes?.Revision == offer.Routes.Revision);
            }

            stage = "reopen";
            var reopened = new SqliteStateStore(path);
            await reopened.InitializeAsync(ct).ConfigureAwait(false);
            var names = await reopened.ListConfigNamesAsync(ct).ConfigureAwait(false);
            Assert.NotEmpty(names);
            if (same)
            {
                Assert.Equal(previous.Count, names.Count);
            }

            foreach (var name in names)
            {
                var text = await reopened.GetConfigTextAsync(name, ct).ConfigureAwait(false);
                Assert.NotNull(text);
                if (same)
                {
                    Assert.True(previous[name] == text);
                }

                var offer = await ServerOfferStore.ReadAsync(reopened, name, text, ct).ConfigureAwait(false);
                var routes = offer.Routes;
                Assert.True(routes is { State: "ready" });
                var plan = ServerRoutePlan.Select(routes, false, null);
                Assert.NotNull(plan);
                Assert.True(source is null || source == routes.Source);
                Assert.True(address is null || plan.Addresses.Contains(address));
            }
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

    private sealed class Counter : DelegatingHandler
    {
        public int Downloads { get; private set; }

        /// <summary>
        /// ctor
        /// </summary>
        public Counter()
        {
            InnerHandler = new HttpClientHandler { AllowAutoRedirect = false, UseCookies = false, UseProxy = false };
        }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var segment = request.RequestUri?.Segments.LastOrDefault();
            if (segment is { Length: 64 } && segment.All(Uri.IsHexDigit))
            {
                Downloads++;
            }

            return base.SendAsync(request, ct);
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

        public Task AddAsync(string name, string confText, CancellationToken ct) => _store.SaveConfigAsync(name, confText, ct);

        public Task DropAsync(string name, CancellationToken ct) => _store.RemoveConfigAsync(name, ct);

        public Task RemoveAsync(string name, CancellationToken ct) => _store.RemoveConfigAsync(name, ct);
    }
}
