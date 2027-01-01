using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class SubscriptionRefreshTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task MixedRoutingStoreReconnectsOnlyProfilesUsingServerRoutes(bool localLists)
    {
        var ct = TestContext.Current.CancellationToken;
        using var panel = new RoutedCatalogHandler();
        using var http = SubscriptionHttp.For(panel);
        var service = new SubscriptionService(http, _store, _library) { XrayImportEnabled = true };
        var first = await service.AddAsync([NativeUrl, "native"], ct).ConfigureAwait(false);
        Assert.True(first.Ack.Ok, first.Ack.Message);
        var profiles = await _store.ListSubscriptionMembersAsync("native", ct).ConfigureAwait(false);
        var awg = Assert.Single(profiles, item => item.MemberId == "71");
        var transport = new ConfigTransport(awg.ConfigName, false, UseRouting: localLists);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);

        panel.Dns = "9.9.9.9";
        var update = await service.RefreshAsync(["native"], ct).ConfigureAwait(false);
        Assert.True(update.Ack.Ok, update.Ack.Message);
        Assert.Contains(awg.ConfigName, update.Rewritten);
        if (localLists)
        {
            Assert.DoesNotContain(awg.ConfigName, update.Reconnect);
        }
        else
        {
            Assert.Contains(awg.ConfigName, update.Reconnect);
        }

        Assert.Equal(2, panel.Files);
    }

    [Fact]
    public async Task MixedRoutingStoreCommitsCatalogAndAssignmentsTogether()
    {
        var ct = TestContext.Current.CancellationToken;
        const string query = "SELECT value FROM settings WHERE key = 'subscription-routing:west';";
        var source = new Subscription("west", NativeUrl)
        {
            RoutingCatalogRevision = "catalog-1",
            RoutingCatalogPayload = """{"presets":[{"id":"work-rules"}]}""",
        };
        var first = new SubscriptionProfile("71", 0)
        {
            FileRevision = "wire",
            RouteRevision = "routes",
            RoutePayload = "network",
            PresetIds = """["work-rules"]""",
            OnlyPresets = true,
        };
        var second = first with { Id = North, Position = 1 };
        var home = new SubscriptionMember(source.Name, first.Id, "home") { Profile = first };
        var office = new SubscriptionMember(source.Name, second.Id, "office") { Profile = second };
        var members = new[] { home, office };
        var saved = await _store.ReplaceSubscriptionAsync(null, source, [], members, ct).ConfigureAwait(false);
        Assert.True(saved);

        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var current = Assert.Single(subscriptions);
        Assert.Equal(source, current);
        Assert.Null(current.Personal);
        var stored = await _store.ListSubscriptionMembersAsync(source.Name, ct).ConfigureAwait(false);
        Assert.Equal(members, stored);
        var visible = await _store.GetSettingsAsync(ct).ConfigureAwait(false);
        Assert.DoesNotContain("subscription-routing:west", visible.Keys);
        var raw = SchemaProbe.Scalar(_dbPath, query);
        var protectedValue = Assert.IsType<string>(raw);
        Assert.DoesNotContain("work-rules", protectedValue, StringComparison.Ordinal);

        var checkedSource = source with { CheckedAt = DateTimeOffset.UtcNow };
        var checkedOnly = await _store.ReplaceSubscriptionAsync(source, checkedSource, stored, stored, ct).ConfigureAwait(false);
        Assert.True(checkedOnly);
        var same = SchemaProbe.Scalar(_dbPath, query);
        Assert.Equal(raw, same);

        var newer = checkedSource with { RoutingCatalogRevision = "catalog-2", RoutingCatalogPayload = "{}" };
        await _store.SaveSubscriptionAsync(newer, ct).ConfigureAwait(false);
        var stale = await _store.ReplaceSubscriptionAsync(checkedSource, source, stored, [], ct).ConfigureAwait(false);
        Assert.False(stale);
        var unchanged = await _store.ListSubscriptionMembersAsync(source.Name, ct).ConfigureAwait(false);
        Assert.Equal(members, unchanged);
        var active = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var actual = Assert.Single(active);
        Assert.Equal(newer, actual);

        var removed = await _store.ReplaceSubscriptionAsync(actual, null, unchanged, [], ct).ConfigureAwait(false);
        Assert.True(removed);
        var deleted = SchemaProbe.Scalar(_dbPath, query);
        Assert.Null(deleted);
    }

    [Fact]
    public async Task MixedRoutingStoreRemovesOnlyTheDeletedSubscriptionCatalog()
    {
        var ct = TestContext.Current.CancellationToken;
        var source = new Subscription("west", NativeUrl)
        {
            RoutingCatalogRevision = "catalog-1",
            RoutingCatalogPayload = "{}",
        };
        var other = source with { Name = "east" };
        await _store.SaveSubscriptionAsync(source, ct).ConfigureAwait(false);
        await _store.SaveSubscriptionAsync(other, ct).ConfigureAwait(false);
        await _store.RemoveSubscriptionAsync(source.Name, ct).ConfigureAwait(false);
        const string query = "SELECT key FROM settings WHERE key LIKE 'subscription-routing:%' ORDER BY key;";
        var key = SchemaProbe.Scalar(_dbPath, query);
        Assert.Equal("subscription-routing:east", key);
        var removed = SchemaProbe.Scalar(_dbPath, "SELECT value FROM settings WHERE key = 'subscription-routing:west';");
        Assert.Null(removed);
        var subscriptions = await _store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var current = Assert.Single(subscriptions);
        Assert.Equal(other, current);
    }
}
#pragma warning restore xUnit1030
