using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Операции подписок, общие для всех агентов: заведение, список, обновление, снятие и расписание.
/// </summary>
public sealed class SubscriptionServiceTests : IAsyncLifetime
{
    private const string ClientKeySeed = "AmneziaGeo service client key ";

    // Ключ у подписки свой на каждый узел: по нему узел и опознаётся между чтениями.
    private static string ClientKey(string node)
    {
        var text = (node + " " + ClientKeySeed).PadRight(32)[..32];
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(text));
    }
    private const string ServerKey = "QW1uZXppYUdlbyBzZXJ2aWNlIHNlcnZlciBrZXkhIQ==";
    private const string Url = "https://example.net:9080/sub/path/id";

    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ageo-subsvc-{Guid.NewGuid():N}.db");
    private readonly Feed _feed = new();
    private SqliteStateStore _store = null!;
    private MemoryLibrary _library = null!;
    private SubscriptionService _service = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync();
        _library = new MemoryLibrary();
        _service = new SubscriptionService(
            SubscriptionHttp.For(_feed),
            _store,
            _library);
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

    [Fact]
    public async Task Add_BringsInTheConfigsAndNamesTheSubscriptionAfterTheHost()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));

        var outcome = await _service.AddAsync([Url], default);

        Assert.True(outcome.Ack.Ok);
        Assert.Equal(2, outcome.Added);
        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal("example.net", stored.Name);
        Assert.Equal(2, _library.Names.Count);
    }

    [Fact]
    public async Task Add_TakesTheNameItIsGiven()
    {
        _feed.Body = Body(Config("phone"));

        await _service.AddAsync([Url, "мой сервер"], default);

        Assert.Equal("мой сервер", (await _store.ListSubscriptionsAsync())[0].Name);
    }

    [Fact]
    public async Task Add_GivesTheConfigNameToTheOnlyConfigItBringsIn()
    {
        _feed.Body = Body(Config("phone"));

        var outcome = await _service.AddAsync([Url, "мой сервер", "мой сервер"], default);

        Assert.True(outcome.Ack.Ok);
        Assert.Equal(["мой сервер"], _library.Names);
        Assert.Equal("мой сервер", (await _store.ListSubscriptionsAsync())[0].Name);
    }

    [Fact]
    public async Task Add_LeavesTheServerNamesWhenItBringsInSeveral()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));

        await _service.AddAsync([Url, "мой сервер", "мой сервер"], default);

        Assert.Equal(["phone", "laptop"], _library.Names);
    }

    [Fact]
    public async Task Refresh_KeepsTheConfigNameGivenOnAdding()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url, "мой сервер", "мой сервер"], default);
        _feed.Body = Body(Config("phone", "example.net:51999"));

        var outcome = await _service.RefreshAsync([], default);

        Assert.Equal(["мой сервер"], outcome.Rewritten);
        Assert.Equal(["мой сервер"], _library.Names);
    }

    [Fact]
    public async Task Add_RefusesAnythingThatIsNotAnHttpAddress()
    {
        var outcome = await _service.AddAsync(["vpn://not-an-address"], default);

        Assert.False(outcome.Ack.Ok);
        Assert.Empty(await _store.ListSubscriptionsAsync());
    }

    [Fact]
    public async Task Add_RefusesATakenName()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);

        var outcome = await _service.AddAsync([Url], default);

        Assert.False(outcome.Ack.Ok);
        Assert.Single(await _store.ListSubscriptionsAsync());
    }

    [Fact]
    public async Task SameAddressUnderAnotherNameKeepsOneSubscription()
    {
        var ct = TestContext.Current.CancellationToken;
        _feed.Body = Body(Config("phone"), Config("laptop"));
        Assert.True((await _service.AddAsync([Url, "primary"], ct).ConfigureAwait(false)).Ack.Ok);
        var duplicate = await _service.AddAsync([Url.Replace("example.net", "EXAMPLE.net", StringComparison.Ordinal), "other"], ct)
            .ConfigureAwait(false);
        Assert.False(duplicate.Ack.Ok);
        Assert.Equal("primary", Assert.Single(await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false)).Name);
        Assert.Equal(2, _library.Names.Count);
    }

    [Fact]
    public async Task Add_LeavesNothingBehindWhenTheAddressCannotBeRead()
    {
        _feed.Status = HttpStatusCode.Forbidden;

        var outcome = await _service.AddAsync([Url], default);

        Assert.False(outcome.Ack.Ok);
        Assert.Empty(await _store.ListSubscriptionsAsync());
        Assert.Empty(_library.Names);
    }

    [Fact]
    public async Task Add_RefusesAnAnswerThatIsNotFromAnAmneziaGeoPanel()
    {
        _feed.Marked = false;
        _feed.Body = Body(Config("phone"));

        var outcome = await _service.AddAsync([Url], default);

        Assert.False(outcome.Ack.Ok);
        Assert.True(outcome.Foreign);
        Assert.True(IpcMessage.TryParse(outcome.Ack.Message, out var key, out var args));
        Assert.Equal("Agent_SubscriptionForeign", key);
        Assert.Equal(["example.net"], args);
        Assert.Empty(await _store.ListSubscriptionsAsync());
        Assert.Empty(await _store.ListSubscriptionMembersAsync(null, default));
        Assert.Empty(_library.Names);
    }

    [Fact]
    public async Task Add_LeavesTheNameFreeAfterARefusedAnswer()
    {
        _feed.Marked = false;
        await _service.AddAsync([Url], default);
        _feed.Marked = true;
        _feed.Body = Body(Config("phone"));

        var outcome = await _service.AddAsync([Url], default);

        Assert.True(outcome.Ack.Ok);
        Assert.Equal("example.net", Assert.Single(await _store.ListSubscriptionsAsync()).Name);
    }

    [Fact]
    public async Task Refresh_KeepsReadingASubscriptionAddedBeforeTheMark()
    {
        await _store.SaveSubscriptionAsync(new Subscription("example.net", Url));
        _feed.Marked = false;
        _feed.Body = Body(Config("phone"));

        var outcome = await _service.RefreshAsync([], default);

        Assert.True(outcome.Ack.Ok);
        Assert.Equal(["phone"], _library.Names);
    }

    [Fact]
    public async Task List_ReportsWhatTheSubscriptionCarries()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));
        await _service.AddAsync([Url], default);
        _feed.Body = Body(Config("phone"));
        await _service.RefreshAsync([], default);

        var ack = await _service.ListAsync(default);

        Assert.True(ack.Ok);
        var entry = Assert.Single(JsonSerializer.Deserialize<List<SubscriptionEntry>>(ack.Message, IpcJson.Options)!);
        Assert.Equal("example.net", entry.Name);
        Assert.Equal(1, entry.Configs);
        Assert.Equal(1, entry.Gone);
        Assert.Equal(12, entry.IntervalHours);
        Assert.NotEqual(0, entry.CheckedAt);
    }

    [Fact]
    public async Task List_NamesTheRevisionTheServerOffers()
    {
        await _store.SaveSubscriptionAsync(new Subscription("vpn.example", "https://vpn.example:51820/sub/x", Revision: "r1", Offered: "r2"));

        var ack = await _service.ListAsync(default);

        var entry = Assert.Single(JsonSerializer.Deserialize<List<SubscriptionEntry>>(ack.Message, IpcJson.Options)!);
        Assert.True(entry.Stale);
        Assert.Equal("r2", entry.Offered);
    }

    [Fact]
    public async Task Refresh_ByNameOfNothing_Refuses()
    {
        var outcome = await _service.RefreshAsync(["absent"], default);

        Assert.False(outcome.Ack.Ok);
    }

    [Fact]
    public async Task Refresh_NamesTheConfigsItRewrote()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);
        _feed.Body = Body(Config("phone", "example.net:51999"));

        var outcome = await _service.RefreshAsync([], default);

        Assert.True(outcome.Ack.Ok);
        Assert.Equal(1, outcome.Updated);
        Assert.Equal(["phone"], outcome.Rewritten);
    }

    [Fact]
    public async Task HelloTargets_AreTheConfigsOfTheNamedSubscriptionElseEvery()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);
        (string Config, string? Text)[] every = [("phone", "one"), ("desk", "two")];

        var named = await _service.HelloTargetsAsync(["example.net"], every, default);
        var all = await _service.HelloTargetsAsync([], every, default);

        Assert.Equal([("phone", "one")], named);
        Assert.Equal(every, all);
    }

    [Fact]
    public async Task Remove_KeepsTheConfigsUnlessAskedOtherwise()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);

        var ack = await _service.RemoveAsync(["example.net"], [], default);

        Assert.True(ack.Ok);
        Assert.Empty(await _store.ListSubscriptionsAsync());
        Assert.Single(_library.Names);
    }

    [Fact]
    public async Task Remove_TakesTheSettingsOfANodeTheFeedAlreadyDropped()
    {
        _feed.Body = Body(Config("phone"), Config("laptop"));
        await _service.AddAsync([Url], default);
        _feed.Body = Body(Config("phone"));
        await _service.RefreshAsync([], default);

        var ack = await _service.RemoveAsync(["example.net"], [], default);

        Assert.True(ack.Ok);
        Assert.Equal(["laptop"], _library.Removed);
        Assert.Equal(["phone"], _library.Names);
    }

    [Fact]
    public async Task Remove_WithConfigs_TakesThemToo()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);

        var ack = await _service.RemoveAsync(["example.net", "configs"], [], default);

        Assert.True(ack.Ok);
        Assert.Empty(_library.Names);
    }

    [Fact]
    public async Task Remove_WithConfigs_RefusesWhileOneOfThemIsRunning()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);

        var ack = await _service.RemoveAsync(["example.net", "configs"], ["phone"], default);

        Assert.False(ack.Ok);
        Assert.Single(_library.Names);
        Assert.Single(await _store.ListSubscriptionsAsync());
    }

    [Fact]
    public async Task ConfigUrl_AnswersForAConfigOfTheSubscriptionAndIsEmptyForAnyOther()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);

        Assert.Equal(Url, (await _service.ConfigUrlAsync(["phone"], default)).Message);
        Assert.Equal(string.Empty, (await _service.ConfigUrlAsync(["elsewhere"], default)).Message);
    }

    [Fact]
    public async Task Due_HoldsUntilTheServersOwnIntervalRunsOut()
    {
        _feed.Body = Body(Config("phone"));
        await _service.AddAsync([Url], default);
        var now = DateTimeOffset.UtcNow;

        Assert.Empty(await _service.DueAsync(1, now.AddHours(11), default));
        Assert.Single(await _service.DueAsync(1, now.AddHours(13), default));
    }

    [Fact]
    public void Due_TakesTheSettingWhereTheServerNamedNoInterval()
    {
        var now = DateTimeOffset.UtcNow;
        var subscription = new Subscription("s", Url, CheckedAt: now.AddHours(-5));

        Assert.False(SubscriptionService.Due(subscription, 12, now));
        Assert.True(SubscriptionService.Due(subscription, 4, now));
    }

    [Fact]
    public void Due_IsTrueForASubscriptionNeverRead()
    {
        Assert.True(SubscriptionService.Due(new Subscription("s", Url), 12, DateTimeOffset.UtcNow));
    }

    private static string Config(string remark, string endpoint = "example.net:51821")
    {
        return string.Join(
            '\n',
            [
                "[Interface]",
                $"PrivateKey = {ClientKey(remark)}",
                "Address = 10.0.1.2/32",
                "Jc = 6",
                "Jmin = 52",
                "Jmax = 241",
                string.Empty,
                $"# {remark}",
                "[Peer]",
                $"PublicKey = {ServerKey}",
                "AllowedIPs = 0.0.0.0/0, ::/0",
                $"Endpoint = {endpoint}",
                "PersistentKeepalive = 25",
            ]);
    }

    private static string Body(params string[] configs)
    {
        var links = configs.Select(config =>
            "vpn://" + Convert.ToBase64String(Encoding.UTF8.GetBytes(config)).TrimEnd('=').Replace('+', '-').Replace('/', '_'));
        return Convert.ToBase64String(Encoding.UTF8.GetBytes(string.Join('\n', links)));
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

    // Панель AmneziaGeo: тело в base64, заголовки о профиле и отметка панели.
    private sealed class Feed : HttpMessageHandler
    {
        public string Body { get; set; } = string.Empty;

        public HttpStatusCode Status { get; set; } = HttpStatusCode.OK;

        public bool Marked { get; set; } = true;

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken ct)
        {
            var response = new HttpResponseMessage(Status)
            {
                Content = new StringContent(Body, Encoding.UTF8, "text/plain"),
            };
            response.Headers.TryAddWithoutValidation("Profile-Update-Interval", "12");
            response.Headers.TryAddWithoutValidation("Subscription-Userinfo", "upload=1; download=2; total=0; expire=0");
            if (Marked)
            {
                response.Headers.TryAddWithoutValidation("X-AmneziaGeo-Subscription", "1");
            }

            return Task.FromResult(response);
        }
    }

    // Библиотека в памяти вместо конфигураций агента.
    private sealed class MemoryLibrary : ISubscriptionLibrary
    {
        private readonly Dictionary<string, string> _configs = [];

        public IReadOnlyList<string> Names => [.. _configs.Keys];

        public List<string> Dropped { get; } = [];

        public List<string> Removed { get; } = [];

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
