using System.Net;
using System.Net.Http;
using System.Text;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Обновление подписки целиком: чтение по HTTP, сведение с библиотекой и запись в базу.
/// </summary>
public sealed partial class SubscriptionRefreshTests : IAsyncLifetime
{
    private const string ClientKeySeed = "AmneziaGeo refresh client key ";

    // Ключ у подписки свой на каждый узел: по нему узел и опознаётся между чтениями.
    private static string ClientKey(string node)
    {
        var text = (node + " " + ClientKeySeed).PadRight(32)[..32];
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }
    private const string ServerKey = "QW1uZXppYUdlbyByZWZyZXNoIHNlcnZlciBrZXkhISE=";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ageo-refresh-{Guid.NewGuid():N}.db");
    private readonly Feed _feed = new();
    private SqliteStateStore _store = null!;
    private MemoryLibrary _library = null!;
    private SubscriptionRefresher _refresher = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync();
        _library = new MemoryLibrary();
        _refresher = new SubscriptionRefresher(SubscriptionHttp.For(_feed), _store, _library);
    }

    /// <inheritdoc />
    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        TryDelete(_dbPath);
        TryDelete(_dbPath + "-wal");
        TryDelete(_dbPath + "-shm");
        TryDelete(_dbPath + ".secrets");
        return ValueTask.CompletedTask;
    }

    private static string Config(string remark, string endpoint = "example.net:51821", string address = "10.0.1.2/32")
    {
        return string.Join(
            '\n',
            [
                "[Interface]",
                $"PrivateKey = {ClientKey(remark)}",
                $"Address = {address}",
                "Jc = 6",
                "Jmin = 52",
                "Jmax = 241",
                "S1 = 63",
                "S2 = 149",
                "H1 = 194488238-453280017",
                "H2 = 945380663-959625713",
                "H3 = 1220926369-1460941108",
                "H4 = 2008138652-2111657743",
                string.Empty,
                $"# {remark}",
                "[Peer]",
                $"PublicKey = {ServerKey}",
                "AllowedIPs = 0.0.0.0/0, ::/0",
                $"Endpoint = {endpoint}",
                "PersistentKeepalive = 25",
            ]);
    }

    private static string Link(string config)
    {
        var raw = Convert.ToBase64String(Encoding.UTF8.GetBytes(config));
        return "vpn://" + raw.TrimEnd('=').Replace('+', '-').Replace('/', '_');
    }

    private static string Body(params string[] configs)
    {
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('\n', configs.Select(Link))));
    }

    private static Subscription Fresh()
    {
        return new Subscription("myvpn", "https://example.net:9080/sub/path/id");
    }

    [Fact]
    public async Task FirstRead_BringsInTheConfigsAndWhatThePanelReports()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"), Config("AmneziaWG 2 -laptop"));

        var result = await _refresher.RefreshAsync(Fresh(), default);

        Assert.True(result.Ok);
        Assert.Equal(2, result.Added);
        Assert.Equal(["AmneziaWG-3.1-phone", "AmneziaWG-2-laptop"], _library.Names);

        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal(12, stored.IntervalHours);
        Assert.Equal("Мой профиль", stored.Title);
        Assert.Equal(3612439, stored.Upload);
        Assert.Equal(94739918, stored.Download);
        Assert.NotNull(stored.CheckedAt);
        Assert.Equal(string.Empty, stored.LastError);
        Assert.Equal(2, (await _store.ListSubscriptionMembersAsync("myvpn")).Count);
    }

    [Fact]
    public async Task SecondReadOfTheSameFeed_RewritesNothing()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        await _refresher.RefreshAsync(Fresh(), default);

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.Equal(0, result.Added);
        Assert.Equal(0, result.Updated);
        Assert.Single(_library.Names);
    }

    [Fact]
    public async Task SameConfigWrittenAnotherWay_IsNotRewritten()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        await _refresher.RefreshAsync(Fresh(), default);
        var imported = _library.Text("AmneziaWG-3.1-phone").Replace(" = ", "=").Replace("Endpoint", "endpoint").Replace("\n", "\r\n") + "\r\n\r\n";
        await _library.EditAsync("AmneziaWG-3.1-phone", imported, default);

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.Equal(0, result.Updated);
        Assert.Empty(result.Rewritten);
        Assert.Equal(imported, _library.Text("AmneziaWG-3.1-phone"));
    }

    [Fact]
    public async Task ChangedNode_IsRewrittenUnderItsOwnName()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        await _refresher.RefreshAsync(Fresh(), default);
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone", "example.net:51999"));

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.Equal(1, result.Updated);
        Assert.Equal(["AmneziaWG-3.1-phone"], result.Rewritten);
        Assert.Single(_library.Names);
        Assert.Contains("51999", _library.Text("AmneziaWG-3.1-phone"));
    }

    [Fact]
    public async Task NodeGoneFromTheFeed_TakesItsConfigWithIt()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"), Config("AmneziaWG 2 -laptop"));
        await _refresher.RefreshAsync(Fresh(), default);
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.Equal(1, result.Gone);
        Assert.Equal(["AmneziaWG-2-laptop"], result.Dropped);
        Assert.Equal(["AmneziaWG-3.1-phone"], _library.Names);
        Assert.Equal(["AmneziaWG-2-laptop"], _library.Dropped);
        var members = await _store.ListSubscriptionMembersAsync("myvpn");
        Assert.Equal(2, members.Count);
        Assert.Equal("AmneziaWG-2-laptop", Assert.Single(members, member => !member.Present).ConfigName);
    }

    [Fact]
    public async Task NodeGoneAndBack_KeepsTheSettingsSetOnIt()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"), Config("AmneziaWG 2 -laptop"));
        await _refresher.RefreshAsync(Fresh(), default);
        await _store.SetConfigTransportAsync(new ConfigTransport("AmneziaWG-2-laptop", true));
        await _store.SetConfigDnsAsync(new ConfigDns("AmneziaWG-2-laptop", "1.1.1.1"));
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        await _refresher.RefreshAsync(await Stored(), default);
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"), Config("AmneziaWG 2 -laptop"));

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.Equal(1, result.Added);
        Assert.Contains("AmneziaWG-2-laptop", _library.Names);
        Assert.Empty(_library.Removed);
        Assert.True((await _store.GetConfigTransportAsync("AmneziaWG-2-laptop"))?.UseWebSocket);
        Assert.Equal("1.1.1.1", (await _store.GetConfigDnsAsync("AmneziaWG-2-laptop"))?.Servers);
        Assert.All(await _store.ListSubscriptionMembersAsync("myvpn"), member => Assert.True(member.Present));
    }

    [Fact]
    public async Task MixedFeed_ImportsVlessAndAmneziaAndSkipsUnsupportedProtocols()
    {
        _feed.Body = Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join(
            '\n',
            [
                Link(Config("AmneziaWG 3.1 -phone")),
                "vless://11111111-2222-3333-4444-555555555555@example.net:2096?type=xhttp#vless",
                "unknown://unsupported@example.net:443#unknown",
            ])));

        var result = await _refresher.RefreshAsync(Fresh(), default);

        Assert.Equal(2, result.Added);
    }

    [Fact]
    public async Task PanelThatRefuses_LeavesTheReasonOnTheSubscription()
    {
        _feed.Status = HttpStatusCode.Forbidden;

        var result = await _refresher.RefreshAsync(Fresh(), default);

        Assert.False(result.Ok);
        Assert.Empty(_library.Names);
        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.NotEqual(string.Empty, stored.LastError);
        Assert.NotNull(stored.CheckedAt);
    }

    [Fact]
    public async Task PanelIsAskedForTheListRatherThanThePage()
    {
        // На Accept: text/html панель отдаёт свою HTML-страницу вместо ссылок.
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));

        await _refresher.RefreshAsync(Fresh(), default);

        Assert.NotNull(_feed.Accept);
        Assert.DoesNotContain("text/html", _feed.Accept!, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public async Task ReadWithARevision_TakesItAsTheOneTheServerHolds()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        _feed.Tag = "r2";

        await _refresher.RefreshAsync(Fresh() with { Revision = "r1", Offered = "r2" }, default);

        var stored = await Stored();
        Assert.Equal("r2", stored.Revision);
        Assert.Equal("r2", stored.Offered);
        Assert.False(stored.Stale);
    }

    [Fact]
    public async Task ReadWithoutARevision_LeavesNothingToCompare()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));

        await _refresher.RefreshAsync(Fresh() with { Revision = "r1", Offered = "r2" }, default);

        var stored = await Stored();
        Assert.Equal(string.Empty, stored.Revision);
        Assert.False(stored.Stale);
    }

    [Fact]
    public async Task SilentPanel_FailsOnceTheWaitRunsOut()
    {
        _feed.Silent = true;
        var refresher = new SubscriptionRefresher(SubscriptionHttp.For(_feed), _store, _library, TimeSpan.FromMilliseconds(200));

        var result = await refresher.RefreshAsync(Fresh(), default);

        Assert.False(result.Ok);
        Assert.Empty(_library.Names);
        Assert.Equal(result.Error, (await Stored()).LastError);
    }

    [Fact]
    public async Task PanelWhoseCertificateNothingProves_LeavesThatReason()
    {
        using var panel = new TlsPanel();
        using var http = new GeoHttp(new HttpClient(), NullLogger<GeoHttp>.Instance, roots: []);
        var refresher = new SubscriptionRefresher(http, _store, _library);

        var result = await refresher.RefreshAsync(Fresh() with { Url = panel.Url("/sub/abc") }, default);

        var endpoint = $"localhost:{panel.Port}";
        AssertTrustFailure(result.Error, endpoint);
        Assert.Equal(result.Error, (await Stored()).LastError);
        Assert.Empty(_library.Names);
    }

    [Fact]
    public async Task BodyWithoutNodesOnALaterRead_LeavesTheConfigsAndSetsTheReason()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"), Config("AmneziaWG 2 -laptop"));
        await _refresher.RefreshAsync(Fresh(), default);
        _feed.Body = "<html>the middleman answers instead of the panel</html>";

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.False(result.Ok);
        Assert.Equal(0, result.Gone);
        Assert.Equal(["AmneziaWG-3.1-phone", "AmneziaWG-2-laptop"], _library.Names);
        Assert.Empty(_library.Dropped);
        Assert.Equal(result.Error, (await Stored()).LastError);
        Assert.All(await _store.ListSubscriptionMembersAsync("myvpn"), member => Assert.True(member.Present));
    }

    [Fact]
    public async Task GoodReadAfterAnEmptyOne_RefreshesAndClearsTheReason()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        await _refresher.RefreshAsync(Fresh(), default);
        _feed.Body = string.Empty;
        await _refresher.RefreshAsync(await Stored(), default);
        Assert.NotEqual(string.Empty, (await Stored()).LastError);
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone", "example.net:51999"));

        var result = await _refresher.RefreshAsync(await Stored(), default);

        Assert.True(result.Ok);
        Assert.Equal(1, result.Updated);
        Assert.Equal(string.Empty, (await Stored()).LastError);
        Assert.Contains("51999", _library.Text("AmneziaWG-3.1-phone"));
    }

    private async Task<Subscription> Stored()
    {
        return (await _store.ListSubscriptionsAsync())[0];
    }

    private static void TryDelete(string path)
    {
        try
        {
            File.Delete(path);
        }
        catch (IOException)
        {
        }
    }

    // Панель x-ui: тело в base64 и заголовки о профиле.
    [Fact]
    public async Task ASubscriptionItsServerKeepsOff_IsNotRead()
    {
        _feed.Body = Body(Config("AmneziaWG 3.1 -phone"));
        var subscription = new Subscription("shop", "https://example.net/sub/a", Fault: "certificate-missing");
        await _store.SaveSubscriptionAsync(subscription);

        var result = await _refresher.RefreshAsync(subscription, CancellationToken.None);

        Assert.Contains("certificate-missing", result.Error, StringComparison.Ordinal);
        Assert.Null(_feed.Accept);
        Assert.Empty(await _store.ListSubscriptionMembersAsync("shop"));
        Assert.Equal("certificate-missing", Assert.Single(await _store.ListSubscriptionsAsync()).Fault);
    }

    private sealed class Feed : HttpMessageHandler
    {
        public string Body { get; set; } = string.Empty;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public string? Accept { get; private set; }

        public string? Tag { get; set; }

        public bool Silent { get; set; }
        public int Requests { get; private set; }

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            Requests++;
            if (Silent)
            {
                await Task.Delay(Timeout.InfiniteTimeSpan, ct);
            }

            Accept = request.Headers.TryGetValues("Accept", out var values) ? string.Join(',', values) : null;

            var response = new HttpResponseMessage(Status)
            {
                Content = new StringContent(Body, Encoding.UTF8, "text/plain"),
            };
            response.Headers.TryAddWithoutValidation("Profile-Update-Interval", "12");
            response.Headers.TryAddWithoutValidation("Subscription-Userinfo", "upload=3612439; download=94739918; total=0; expire=0");
            response.Headers.TryAddWithoutValidation("Profile-Title", "base64:" + Convert.ToBase64String(Encoding.UTF8.GetBytes("Мой профиль")));
            if (Tag is not null)
            {
                response.Headers.TryAddWithoutValidation("ETag", "\"" + Tag + "\"");
            }

            return response;
        }
    }

    // Библиотека в памяти вместо конфигураций агента.
    private sealed class MemoryLibrary : ISubscriptionLibrary
    {
        private readonly Dictionary<string, string> _configs = [];

        public IReadOnlyList<string> Names => [.. _configs.Keys];

        public List<string> Dropped { get; } = [];

        public List<string> Removed { get; } = [];

        public string? FailNextEdit { get; set; }

        public string Text(string name) => _configs[name];

        public Task<IReadOnlyCollection<string>> NamesAsync(CancellationToken ct)
        {
            return Task.FromResult<IReadOnlyCollection<string>>(_configs.Keys.ToList());
        }

        public Task<string?> TextAsync(string name, CancellationToken ct)
        {
            return Task.FromResult(_configs.TryGetValue(name, out var text) ? text : null);
        }

        public Task AddAsync(string name, string confText, CancellationToken ct)
        {
            _configs[name] = confText;
            return Task.CompletedTask;
        }

        public Task EditAsync(string name, string confText, CancellationToken ct)
        {
            if (name == FailNextEdit)
            {
                FailNextEdit = null;
                throw new IOException("configuration-update-write-failed");
            }

            _configs[name] = confText;
            return Task.CompletedTask;
        }

        public Task DropAsync(string name, CancellationToken ct)
        {
            _configs.Remove(name);
            Dropped.Add(name);
            return Task.CompletedTask;
        }

        public Task RemoveAsync(string name, CancellationToken ct)
        {
            _configs.Remove(name);
            Removed.Add(name);
            return Task.CompletedTask;
        }
    }
}
