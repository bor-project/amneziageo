using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class RoutingListSummaryTests : IDisposable
{
    private readonly DirectoryInfo _directory = Directory.CreateTempSubdirectory("list-summary-");
    private readonly SqliteStateStore _store;
    private readonly string _path;

    /// <summary>
    /// ctor
    /// </summary>
    public RoutingListSummaryTests()
    {
        _path = Path.Combine(_directory.FullName, "state.db");
        _store = new SqliteStateStore(_path);
    }

    [Fact]
    public Task CataloguesTrackEditsFromAnotherWriter() => CheckChangesAsync();

    private async Task CheckChangesAsync()
    {
        await _store.InitializeAsync().ConfigureAwait(false);
        var writer = new SqliteStateStore(_path);
        await writer.InitializeAsync().ConfigureAwait(false);
        var domain = new GeoDomain(GeoDomainKind.Domain, "example.org");
        var proxy = new GeoRule(GeoRuleKind.Domain, "example.org");
        var direct = new GeoRule(GeoRuleKind.Cidr, "192.0.2.0/24", RouteRole.Direct);
        var block = new GeoRule(GeoRuleKind.Domain, "example.net", RouteRole.Block);
        var list = new RoutingList(0, "same", [proxy, direct, block],
            ["192.0.2.1"], [domain], [], ["192.0.2.2"], [domain, domain], [], ["192.0.2.3", "192.0.2.4"], [domain, domain]);
        var first = await writer.SaveRoutingListAsync(list).ConfigureAwait(false);
        var empty = new RoutingList(0, "same", [], [], [], [], [], [], [], [], []);
        var second = await writer.SaveRoutingListAsync(empty).ConfigureAwait(false);
        var settings = new RoutingSettings(first, "", true, UseGlobalProxy: true);
        var origin = new RoutingListOrigin(first, "remote", "office", DateTimeOffset.UtcNow, ReadOnly: true);
        await writer.SetRoutingSettingsAsync(settings).ConfigureAwait(false);
        await writer.SetRoutingListOriginAsync(origin).ConfigureAwait(false);
        await writer.SetRoutingListOrderAsync([second, first]).ConfigureAwait(false);

        var rows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
        var expected = new RoutingListSummary(first, "same", 3, 4, 5, 1, 1, 1, true, true, "office", false, true);
        Assert.Equal(2, rows.Count);
        Assert.Equal(second, rows[0].Id);
        Assert.Equal(0, rows[0].DomainCount);
        Assert.Equal(expected, rows[1]);

        var renamed = list with { Id = first, Name = "renamed" };
        await writer.SaveRoutingListAsync(renamed).ConfigureAwait(false);
        rows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
        var updated = expected with { Name = "renamed" };
        Assert.Equal(updated, rows[1]);

        var rebuilt = empty with { Id = first, BlockDomains = [domain] };
        await writer.SaveRoutingListAsync(rebuilt).ConfigureAwait(false);
        await writer.RemoveRoutingListAsync(second).ConfigureAwait(false);
        rows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
        var only = Assert.Single(rows);
        Assert.Equal(first, only.Id);
        Assert.Equal(0, only.RuleCount);
        Assert.Equal(0, only.RouteCount);
        Assert.Equal(1, only.DomainCount);
    }

    [Fact]
    public Task ExistingListsAreIndexedOnceAndStayConsistentOnRollback() => CheckMigrationAsync();

    private async Task CheckMigrationAsync()
    {
        await _store.InitializeAsync().ConfigureAwait(false);
        var list = new RoutingList(0, "legacy", [], ["192.0.2.1"], [], [], [], [], [], [], []);
        var id = await _store.SaveRoutingListAsync(list).ConfigureAwait(false);
        var options = new SqliteConnectionStringBuilder { DataSource = _path, Pooling = false };
        var connectionString = options.ToString();
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync().ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = """
            DROP TRIGGER routing_list_totals_insert;
            DROP TRIGGER routing_list_totals_delete;
            DROP TRIGGER routing_list_totals_update;
            DROP TABLE routing_list_totals;
            DROP INDEX routing_lists_catalog;
            UPDATE routing_lists SET direct_routes_json = '["192.0.2.2"]', domains_json = '';
            """;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        await _store.InitializeAsync().ConfigureAwait(false);
        await _store.InitializeAsync().ConfigureAwait(false);
        var rows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
        var original = Assert.Single(rows);
        Assert.Equal(id, original.Id);
        Assert.Equal(2, original.RouteCount);
        Assert.Equal(0, original.DomainCount);

        command.CommandText = """
            BEGIN;
            UPDATE routing_lists SET routes_json = '[]', block_domains_json = '[{},{}]';
            ROLLBACK;
            """;
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        rows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
        Assert.Equal(original, rows[0]);

        command.CommandText = "UPDATE routing_lists SET routes_json = '[]', block_domains_json = '[{},{}]';";
        await command.ExecuteNonQueryAsync().ConfigureAwait(false);
        rows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
        var changed = original with { RouteCount = 1, DomainCount = 2 };
        Assert.Equal(changed, rows[0]);

        await _store.RemoveRoutingListAsync(id).ConfigureAwait(false);
        command.CommandText = "SELECT COUNT(*) FROM routing_list_totals;";
        var count = await command.ExecuteScalarAsync().ConfigureAwait(false);
        Assert.Equal(0L, count);
    }

    [Fact]
    public Task IndependentUsersWithMatchingIdsKeepTheirOwnTotals() => CheckUsersAsync();

    private async Task CheckUsersAsync()
    {
        var path = Path.Combine(_directory.FullName, "second.db");
        var second = new SqliteStateStore(path);
        try
        {
            await _store.InitializeAsync().ConfigureAwait(false);
            await second.InitializeAsync().ConfigureAwait(false);
            var list = new RoutingList(0, "same", [], ["192.0.2.1"], [], [], [], [], [], [], []);
            var empty = list with { Routes = [] };
            var firstId = await _store.SaveRoutingListAsync(list).ConfigureAwait(false);
            var secondId = await second.SaveRoutingListAsync(empty).ConfigureAwait(false);
            Assert.Equal(firstId, secondId);
            var firstRows = await _store.ListRoutingListSummariesAsync().ConfigureAwait(false);
            var secondRows = await second.ListRoutingListSummariesAsync().ConfigureAwait(false);
            Assert.Equal(1, firstRows[0].RouteCount);
            Assert.Equal(0, secondRows[0].RouteCount);
        }
        finally
        {
            second.ClearPool();
        }
    }

    public void Dispose()
    {
        _store.ClearPool();
        _directory.Delete(true);
    }
}
