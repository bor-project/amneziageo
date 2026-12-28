using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Подписка и принадлежность конфигураций к ней на настоящей базе.
/// </summary>
public sealed class SubscriptionStoreTests : IAsyncLifetime
{
    private readonly string _dbPath = Path.Combine(Path.GetTempPath(), $"ageo-sub-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;

    /// <inheritdoc />
    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_dbPath);
        await _store.InitializeAsync();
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
    public async Task Subscription_ComesBackWholeWithWhatThePanelReported()
    {
        var expires = DateTimeOffset.FromUnixTimeSeconds(1790000000);
        var checkedAt = DateTimeOffset.FromUnixTimeSeconds(1787830609);

        await _store.SaveSubscriptionAsync(new Subscription(
            "myvpn",
            "https://example.net:9080/sub/x/y",
            "Мой профиль",
            12,
            1024,
            2048,
            10737418240,
            expires,
            checkedAt,
            "нет связи"));

        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal("myvpn", stored.Name);
        Assert.Equal("https://example.net:9080/sub/x/y", stored.Url);
        Assert.Equal("Мой профиль", stored.Title);
        Assert.Equal(12, stored.IntervalHours);
        Assert.Equal(1024, stored.Upload);
        Assert.Equal(2048, stored.Download);
        Assert.Equal(10737418240, stored.Total);
        Assert.Equal(expires, stored.Expires);
        Assert.Equal(checkedAt, stored.CheckedAt);
        Assert.Equal("нет связи", stored.LastError);
    }

    [Fact]
    public async Task Subscription_WithoutMoments_ComesBackWithoutThem()
    {
        await _store.SaveSubscriptionAsync(new Subscription("myvpn", "https://host/sub/x"));

        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Null(stored.Expires);
        Assert.Null(stored.CheckedAt);
    }

    [Fact]
    public async Task Subscription_KeepsTheMarksOfItsServer()
    {
        await _store.SaveSubscriptionAsync(
            new Subscription("vpn.example", "https://vpn.example:51820/sub/x", Revision: "r1", Offered: "r2", Pin: "ab12", FromHello: true));

        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal("r1", stored.Revision);
        Assert.Equal("r2", stored.Offered);
        Assert.Equal("ab12", stored.Pin);
        Assert.True(stored.FromHello);
        Assert.True(stored.Stale);
    }

    [Fact]
    public async Task Subscription_SavedTwice_IsOneRow()
    {
        await _store.SaveSubscriptionAsync(new Subscription("myvpn", "https://host/sub/x"));
        await _store.SaveSubscriptionAsync(new Subscription("myvpn", "https://host/sub/y", IntervalHours: 6));

        var stored = Assert.Single(await _store.ListSubscriptionsAsync());
        Assert.Equal("https://host/sub/y", stored.Url);
        Assert.Equal(6, stored.IntervalHours);
    }

    [Fact]
    public async Task WithdrawalRemovesOnlyTheCredentialAndKeepsLocalRouting()
    {
        var token = CancellationToken.None;
        await _store.SaveConfigAsync("home", "previous", token).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, "home", 17L, token).ConfigureAwait(false);
        await _store.WithdrawConfigAsync("home", token).ConfigureAwait(false);
        await _store.WithdrawConfigAsync("home", token).ConfigureAwait(false);

        var removed = await _store.GetConfigTextAsync("home", token).ConfigureAwait(false);
        Assert.Null(removed);

        await _store.SaveConfigAsync("home", "replacement", token).ConfigureAwait(false);
        var list = await ConfigRouting.SelectedListAsync(_store, "home", token).ConfigureAwait(false);
        Assert.Equal(17L, list);
    }

    [Fact]
    public async Task ManualPriorityBelongsToTheSourceAndMemberAcrossLocalRenames()
    {
        var token = CancellationToken.None;
        var server = Guid.NewGuid();
        var personal = new PersonalProfileState(server, "xray", 1, "v1", 1);
        var profile = new SubscriptionProfile("member", 1)
        {
            Issuer = "panel",
            SourceId = "source",
            Personal = personal,
        };
        var first = new SubscriptionMember("personal", "edge", "home") { Profile = profile };
        await _store.SaveSubscriptionMemberAsync(first, token).ConfigureAwait(false);
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        fleet.Place("home", 0);
        await PersonalPriorities.RememberAsync(_store, fleet, ["home"], token).ConfigureAwait(false);
        await _store.RenameSubscriptionMemberAsync("home", "renamed", token).ConfigureAwait(false);
        var secondProfile = profile with { SourceId = "other" };
        var second = new SubscriptionMember("another", "edge", "home") { Profile = secondProfile };
        await _store.SaveSubscriptionMemberAsync(second, token).ConfigureAwait(false);

        var slots = await PersonalPriorities.ResolveAsync(_store, [("renamed", 1), ("home", 2)], token)
            .ConfigureAwait(false);

        Assert.Equal(2, slots.Count);
        Assert.Equal(0, slots[0].LocalSlot);
        Assert.Null(slots[1].LocalSlot);
    }

    [Fact]
    public async Task Members_AreListedByTheirSubscription()
    {
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "AmneziaWG 3.1 -phone", "phone"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "AmneziaWG 2 -laptop", "laptop"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("other", "node", "other-node"));

        Assert.Equal(2, (await _store.ListSubscriptionMembersAsync("myvpn")).Count);
        Assert.Equal(3, (await _store.ListSubscriptionMembersAsync()).Count);
    }

    [Fact]
    public async Task Member_SavedTwice_KeepsTheLastNameAndFlag()
    {
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "node", "phone"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "node", "phone-2", Present: false));

        var member = Assert.Single(await _store.ListSubscriptionMembersAsync("myvpn"));
        Assert.Equal("phone-2", member.ConfigName);
        Assert.False(member.Present);
    }

    [Fact]
    public async Task RemovingASubscription_TakesItsMembersAndLeavesTheRest()
    {
        await _store.SaveSubscriptionAsync(new Subscription("myvpn", "https://host/sub/x"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "node", "phone"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("other", "node", "other-node"));

        await _store.RemoveSubscriptionAsync("myvpn");

        Assert.Empty(await _store.ListSubscriptionsAsync());
        var member = Assert.Single(await _store.ListSubscriptionMembersAsync());
        Assert.Equal("other", member.Subscription);
    }

    [Fact]
    public async Task RemovingAMember_LeavesTheOthers()
    {
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "node", "phone"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "second", "laptop"));

        await _store.RemoveSubscriptionMemberAsync("myvpn", "node");

        var member = Assert.Single(await _store.ListSubscriptionMembersAsync("myvpn"));
        Assert.Equal("second", member.Remark);
    }

    [Fact]
    public async Task RenamedConfig_IsFollowedByEveryMembership()
    {
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("myvpn", "node", "phone"));
        await _store.SaveSubscriptionMemberAsync(new SubscriptionMember("other", "node", "phone"));

        await _store.RenameSubscriptionMemberAsync("phone", "phone-renamed");

        var members = await _store.ListSubscriptionMembersAsync();
        Assert.All(members, member => Assert.Equal("phone-renamed", member.ConfigName));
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
}
