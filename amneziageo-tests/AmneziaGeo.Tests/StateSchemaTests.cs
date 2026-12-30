using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class StateSchemaTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ag-state-schema-");
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;
    private readonly string _path;
    private readonly SqliteStateStore _store;

    /// <summary>
    /// ctor
    /// </summary>
    public StateSchemaTests()
    {
        _path = Path.Combine(_root.FullName, "state.db");
        _store = new SqliteStateStore(_path);
    }

    [Fact]
    public async Task EarlierAndNewDatabasesConvergeWithoutFurtherWrites()
    {
        var freshPath = Path.Combine(_root.FullName, "fresh.db");
        var fresh = new SqliteStateStore(freshPath);
        try
        {
            await fresh.InitializeAsync(_ct).ConfigureAwait(false);
            SchemaProbe.Execute(_path, """
                PRAGMA user_version = 1;
                CREATE TABLE config_dns (
                    id INTEGER PRIMARY KEY AUTOINCREMENT,
                    name TEXT NOT NULL UNIQUE,
                    servers TEXT NOT NULL DEFAULT '',
                    updated_at TEXT NOT NULL
                );
                INSERT INTO config_dns(name, servers, updated_at) VALUES ('home', '192.0.2.1', '2026-01-01');
                """);

            await _store.InitializeAsync(_ct).ConfigureAwait(false);

            var expected = SchemaProbe.Structure(freshPath);
            var upgraded = SchemaProbe.Structure(_path);
            Assert.Equal(expected, upgraded);
            var links = SchemaProbe.Scalar(_path, "PRAGMA foreign_key_check;");
            Assert.Null(links);
            var integrity = SchemaProbe.Scalar(_path, "PRAGMA integrity_check;");
            Assert.Equal("ok", integrity);
            var settings = await _store.GetConfigDnsAsync("home", _ct).ConfigureAwait(false);
            var dns = new ConfigDns("home", "192.0.2.1");
            Assert.Equal(dns, settings);
            using var observer = SchemaProbe.ConnectTo(_path, SqliteOpenMode.ReadOnly);
            observer.Open();
            using var command = observer.CreateCommand();
            command.CommandText = "PRAGMA data_version;";
            var before = command.ExecuteScalar();
            await _store.InitializeAsync(_ct).ConfigureAwait(false);
            var after = command.ExecuteScalar();
            Assert.Equal(before, after);
            var backups = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak");
            Assert.Single(backups);
        }
        finally
        {
            fresh.ClearPool();
        }
    }

    [Fact]
    public async Task ConcurrentCreationPreservesInstallerPreferences()
    {
        var preferences = new LocalKeyValueStore(_path);
        var values = new Dictionary<string, string> { ["lang"] = "ru" };
        preferences.Save("ui", values);
        await InitializeTogetherAsync(_path).ConfigureAwait(false);
        var locale = preferences.Read("ui", "lang");
        Assert.Equal("ru", locale);
        var version = SchemaProbe.Scalar(_path, "PRAGMA user_version;");
        Assert.Equal(1L, version);
        var stamp = SchemaProbe.Scalar(_path, "SELECT version FROM state_schema WHERE id = 1;");
        Assert.Equal(2L, stamp);
        var backups = Directory.GetFiles(_root.FullName, "*.bak");
        Assert.Empty(backups);
    }

    private async Task InitializeTogetherAsync(string path)
    {
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 4).Select(_ => OpenAsync()).ToArray();
        start.SetResult();
        var complete = Task.WhenAll(tasks);
        await complete.ConfigureAwait(false);

        async Task OpenAsync()
        {
            await start.Task.ConfigureAwait(false);
            var store = new SqliteStateStore(path);
            await store.InitializeAsync(_ct).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData("state.db")]
    [InlineData("machine.db")]
    public async Task VersionOneUpgradesOnceAndKeepsTheOriginalPair(string filename)
    {
        var path = Path.Combine(_root.FullName, filename);
        var store = new SqliteStateStore(path);
        try
        {
            await store.InitializeAsync(_ct).ConfigureAwait(false);
            var installation = await XrayOrigin.HwidAsync(store, _ct).ConfigureAwait(false);
            await store.SaveConfigAsync("alpha", "first", _ct).ConfigureAwait(false);
            await store.SaveConfigAsync("beta", "second", _ct).ConfigureAwait(false);
            var order = new[] { "beta", "alpha" };
            await store.SetConfigOrderAsync(order, _ct).ConfigureAwait(false);
            var server = Guid.NewGuid();
            var pending = new PersonalProfileState(server, "Xray", 1, "v1", 1) { InstallingHash = "pending" };
            var active = new PersonalProfileState(server, "Xray", 2, "v2", 2);
            var oldProfile = new SubscriptionProfile("previous", 0) { Personal = pending };
            var current = new SubscriptionProfile("active", 1) { Personal = active };
            var former = new SubscriptionMember("old", "office", "alpha", false) { Profile = oldProfile };
            var member = new SubscriptionMember("new", "office", "alpha") { Profile = current };
            var other = member with { Subscription = "alternate" };
            await store.SaveSubscriptionMemberAsync(former, _ct).ConfigureAwait(false);
            await store.SaveSubscriptionMemberAsync(member, _ct).ConfigureAwait(false);
            await store.SaveSubscriptionMemberAsync(other, _ct).ConfigureAwait(false);
            var rule = new GeoRule(GeoRuleKind.Domain, "example.org", RouteRole.Direct);
            var list = new RoutingList(0, "office", [rule], [], [], [], [], [], [], [], []);
            await store.SaveRoutingListAsync(list, _ct).ConfigureAwait(false);
            var expected = await store.ListRoutingListSummariesAsync(_ct).ConfigureAwait(false);
            var fresh = SchemaProbe.Structure(path);
            store.ClearPool();
            SchemaProbe.Execute(path, SchemaProbe.VersionOne);
            var previous = SchemaProbe.Structure(path);
            var before = await store.RouteMemberAsync("alpha", _ct).ConfigureAwait(false);
            Assert.Equal(member, before);

            await InitializeTogetherAsync(path).ConfigureAwait(false);
            await store.InitializeAsync(_ct).ConfigureAwait(false);

            var header = SchemaProbe.Scalar(path, "PRAGMA user_version;");
            var revision = SchemaProbe.Scalar(path, "SELECT version FROM state_schema;");
            Assert.Equal(1L, header);
            Assert.Equal(2L, revision);
            var upgraded = SchemaProbe.Structure(path);
            Assert.Equal(fresh, upgraded);
            var names = await store.ListConfigNamesAsync(_ct).ConfigureAwait(false);
            Assert.Equal(order, names);
            var selected = await store.RouteMemberAsync("alpha", _ct).ConfigureAwait(false);
            Assert.Equal(member, selected);
            var summaries = await store.ListRoutingListSummariesAsync(_ct).ConfigureAwait(false);
            Assert.Equal(expected, summaries);
            var id = await XrayOrigin.HwidAsync(store, _ct).ConfigureAwait(false);
            Assert.Equal(installation, id);
            var snapshots = Directory.GetFiles(_root.FullName, "*.pre-state-v2.bak");
            var snapshot = Assert.Single(snapshots);
            await SqliteStateStore.ValidateBackupAsync(snapshot, _ct).ConfigureAwait(false);
            var saved = SchemaProbe.Structure(snapshot);
            Assert.Equal(previous, saved);
            var savedVersion = SchemaProbe.Scalar(snapshot, "SELECT version FROM state_schema;");
            Assert.Equal(1L, savedVersion);
            await store.RemoveSubscriptionMemberAsync("new", "office", _ct).ConfigureAwait(false);
            var alternate = await store.RouteMemberAsync("alpha", _ct).ConfigureAwait(false);
            Assert.Equal(other, alternate);
            await store.RemoveSubscriptionMemberAsync("alternate", "office", _ct).ConfigureAwait(false);
            var remaining = await store.RouteMemberAsync("alpha", _ct).ConfigureAwait(false);
            Assert.Equal(former, remaining);
        }
        finally
        {
            store.ClearPool();
        }
    }

    [Theory]
    [InlineData("PRAGMA user_version = 2;")]
    [InlineData("DROP TABLE state_schema;")]
    [InlineData("PRAGMA ignore_check_constraints = ON; INSERT INTO state_schema VALUES (2, 1);")]
    [InlineData(SchemaProbe.VersionOne + " CREATE INDEX other ON configs(name);")]
    [InlineData(SchemaProbe.VersionOne + " DROP INDEX routing_lists_catalog; CREATE INDEX routing_lists_catalog ON routing_lists(name);")]
    [InlineData("UPDATE state_schema SET version = 3;")]
    [InlineData("UPDATE state_schema SET version = 1;")]
    [InlineData("DROP INDEX routing_list_rules_role;")]
    [InlineData("DROP INDEX subscription_configs_member; CREATE INDEX subscription_configs_member ON subscription_configs (config_name, present);")]
    [InlineData("DELETE FROM state_schema;")]
    [InlineData("DROP INDEX configs_catalog; ALTER TABLE configs DROP COLUMN sort_order;")]
    [InlineData(SchemaProbe.Unmarked + " PRAGMA user_version = 0;")]
    [InlineData(SchemaProbe.Unmarked + " DROP TABLE settings;")]
    [InlineData(SchemaProbe.Unmarked + " DROP TABLE configs;")]
    public async Task UnknownOrIncompleteSchemaDoesNotResetExistingData(string sql)
    {
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        await _store.SaveConfigAsync("home", "original", _ct).ConfigureAwait(false);
        _store.ClearPool();
        SchemaProbe.Execute(_path, sql);
        var before = await File.ReadAllBytesAsync(_path, _ct).ConfigureAwait(false);
        var keyPath = _path + ".secrets";
        var keyBefore = await File.ReadAllBytesAsync(keyPath, _ct).ConfigureAwait(false);

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.InitializeAsync(_ct)).ConfigureAwait(false);

        var after = await File.ReadAllBytesAsync(_path, _ct).ConfigureAwait(false);
        var keyAfter = await File.ReadAllBytesAsync(keyPath, _ct).ConfigureAwait(false);
        Assert.Equal(before, after);
        Assert.Equal(keyBefore, keyAfter);
        AssertNoQuarantine();
    }

    [Theory]
    [InlineData(0)]
    [InlineData(1)]
    public async Task ForeignDatabaseIsLeftUntouched(int version)
    {
        var sql = $"""
            PRAGMA user_version = {version};
            CREATE TABLE unrelated (id INTEGER PRIMARY KEY);
            INSERT INTO unrelated VALUES (42);
            """;
        SchemaProbe.Execute(_path, sql);
        await Assert.ThrowsAsync<InvalidDataException>(() => _store.InitializeAsync(_ct)).ConfigureAwait(false);
        var value = SchemaProbe.Scalar(_path, "SELECT id FROM unrelated;");
        Assert.Equal(42L, value);
        var count = SchemaProbe.Scalar(_path, "SELECT count(*) FROM sqlite_schema WHERE type = 'table';");
        Assert.Equal(1L, count);
        AssertNoQuarantine();
    }

    [Theory]
    [InlineData(SchemaProbe.Unmarked)]
    [InlineData(SchemaProbe.VersionOne)]
    public async Task UpgradeRequiresTheOriginalStorageKey(string layout)
    {
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var original = await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        _store.ClearPool();
        SchemaProbe.Execute(_path, layout);
        var key = _path + ".secrets";
        var saved = key + ".saved";
        File.Move(key, saved);
        var before = await File.ReadAllBytesAsync(_path, _ct).ConfigureAwait(false);

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.InitializeAsync(_ct)).ConfigureAwait(false);

        var after = await File.ReadAllBytesAsync(_path, _ct).ConfigureAwait(false);
        Assert.Equal(before, after);
        var created = File.Exists(key);
        Assert.False(created);
        AssertNoQuarantine();
        File.Move(saved, key);
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var restored = await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        Assert.Equal(original, restored);
    }

    [Fact]
    public async Task FailedUniqueIndexCreationRollsBackAndCanBeRetried()
    {
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var original = await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        _store.ClearPool();
        var broken = $"""
            {SchemaProbe.Unmarked}
            ALTER TABLE config_transport DROP COLUMN services_port;
            DROP INDEX routing_lists_uid;
            INSERT INTO routing_lists (id, name, routes_json, domains_json, updated_at, uid)
            VALUES (1, 'one', '[]', '[]', '2026-01-01', 'duplicate'), (2, 'two', '[]', '[]', '2026-01-01', 'duplicate');
            """;
        SchemaProbe.Execute(_path, broken);

        var failure = await Assert.ThrowsAsync<InvalidDataException>(() => _store.InitializeAsync(_ct)).ConfigureAwait(false);
        var sqlite = Assert.IsType<SqliteException>(failure.InnerException);
        Assert.Equal(19, sqlite.SqliteErrorCode);

        var version = SchemaProbe.Scalar(_path, "SELECT 1 FROM sqlite_schema WHERE name = 'state_schema';");
        Assert.Null(version);
        var column = SchemaProbe.Scalar(_path, "SELECT 1 FROM pragma_table_info('config_transport') WHERE name = 'services_port';");
        Assert.Null(column);
        var count = SchemaProbe.Scalar(_path, "SELECT count(*) FROM routing_lists WHERE uid = 'duplicate';");
        Assert.Equal(2L, count);
        AssertNoQuarantine();
        var snapshot = _path + ".pre-state-schema.bak";
        await SqliteStateStore.ValidateBackupAsync(snapshot, _ct).ConfigureAwait(false);
        var originalState = await File.ReadAllBytesAsync(snapshot, _ct).ConfigureAwait(false);

        SchemaProbe.Execute(_path, "UPDATE routing_lists SET uid = 'second' WHERE id = 2;");
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var savedState = await File.ReadAllBytesAsync(snapshot, _ct).ConfigureAwait(false);
        Assert.Equal(originalState, savedState);
        var rows = await _store.ListRoutingListSummariesAsync(_ct).ConfigureAwait(false);
        Assert.Equal(2, rows.Count);
        var after = await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        Assert.Equal(original, after);
    }

    private void AssertNoQuarantine()
    {
        var files = Directory.GetFiles(_root.FullName, "*.corrupt-*");
        Assert.Empty(files);
    }

    public void Dispose()
    {
        _store.ClearPool();
        _root.Delete(true);
    }
}
