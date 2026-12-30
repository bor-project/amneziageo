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

    [Theory]
    [InlineData(SchemaProbe.LegacyPort, 0, 0)]
    [InlineData(SchemaProbe.LegacyPort, 8754, 0)]
    [InlineData(SchemaProbe.LegacyTransport, 8754, 9443)]
    [InlineData(SchemaProbe.LegacyPort + " ALTER TABLE config_transport DROP COLUMN services_port;", 8754, 0)]
    public async Task HistoricalApiPortDoesNotReplaceCurrentTransportSettings(
        string layout,
        int apiPort,
        int servicesPort)
    {
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var transport = new ConfigTransport("office", false, HoldTraffic: false) { ServicesPort = servicesPort };
        await _store.SaveConfigAsync("office", "protected", _ct).ConfigureAwait(false);
        await _store.SetConfigTransportAsync(transport, _ct).ConfigureAwait(false);
        var subscription = new Subscription("source", "https://example.test/office");
        var server = Guid.NewGuid();
        var personal = new PersonalProfileState(server, "Xray", 1, "v1", 1);
        var profile = new SubscriptionProfile("west", 0) { Personal = personal };
        var member = new SubscriptionMember("source", "west", "office") { Profile = profile };
        await _store.SaveSubscriptionAsync(subscription, _ct).ConfigureAwait(false);
        await _store.SaveSubscriptionMemberAsync(member, _ct).ConfigureAwait(false);
        var rule = new GeoRule(GeoRuleKind.Domain, "example.org", RouteRole.Direct);
        var list = new RoutingList(0, "office", [rule], [], [], [], [], [], [], [], []);
        await _store.SaveRoutingListAsync(list, _ct).ConfigureAwait(false);
        var expected = await _store.ListRoutingListSummariesAsync(_ct).ConfigureAwait(false);
        _store.ClearPool();
        var sql = $"{layout} UPDATE config_transport SET api_port = {apiPort};";
        SchemaProbe.Execute(_path, sql);

        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        await _store.InitializeAsync(_ct).ConfigureAwait(false);

        var text = await _store.GetConfigTextAsync("office", _ct).ConfigureAwait(false);
        var restored = await _store.GetConfigTransportAsync("office", _ct).ConfigureAwait(false);
        var attached = await _store.RouteMemberAsync("office", _ct).ConfigureAwait(false);
        var saved = await _store.ListSubscriptionsAsync(_ct).ConfigureAwait(false);
        var source = Assert.Single(saved);
        var summaries = await _store.ListRoutingListSummariesAsync(_ct).ConfigureAwait(false);
        Assert.Equal("protected", text);
        Assert.Equal(transport, restored);
        Assert.Equal(member, attached);
        Assert.Equal(subscription.Url, source.Url);
        Assert.Equal(expected, summaries);
        var snapshots = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak");
        var snapshot = Assert.Single(snapshots);
        var original = SchemaProbe.Scalar(snapshot, "SELECT api_port FROM config_transport WHERE name = 'office';");
        var previousPort = (long)apiPort;
        Assert.Equal(previousPort, original);
        var indexes = SchemaProbe.Scalar(_path, """
            SELECT COUNT(*) FROM sqlite_schema WHERE type = 'index'
                AND name IN ('routing_list_rules_role', 'configs_catalog', 'subscription_configs_member');
            """);
        Assert.Equal(3L, indexes);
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

    private async Task InitializeTogetherAsync(string path, bool expectRefusal = false)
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
            if (expectRefusal)
            {
                await Assert.ThrowsAsync<InvalidDataException>(() => store.InitializeAsync(_ct)).ConfigureAwait(false);
                return;
            }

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
    [InlineData(SchemaProbe.UnknownTransport)]
    [InlineData(SchemaProbe.Unmarked + " ALTER TABLE config_transport ADD COLUMN api_port TEXT;")]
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

        await InitializeTogetherAsync(_path, expectRefusal: true).ConfigureAwait(false);
        var unpaired = Directory.GetFiles(_root.FullName, "*.bak");
        Assert.Single(unpaired);
        var created = File.Exists(key);
        Assert.False(created);

        var wrong = new byte[32];
        await File.WriteAllBytesAsync(key, wrong, _ct).ConfigureAwait(false);
        await InitializeTogetherAsync(_path, expectRefusal: true).ConfigureAwait(false);
        var rejected = Directory.GetFiles(_root.FullName, "*.bak");
        Assert.Equal(2, rejected.Length);
        var keys = Directory.GetFiles(_root.FullName, "*.bak.secrets");
        var rejectedKey = Assert.Single(keys);
        var storedKey = await File.ReadAllBytesAsync(rejectedKey, _ct).ConfigureAwait(false);
        Assert.Equal(wrong, storedKey);
        var after = await File.ReadAllBytesAsync(_path, _ct).ConfigureAwait(false);
        Assert.Equal(before, after);
        AssertNoQuarantine();

        File.Move(saved, key, true);
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var restored = await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        Assert.Equal(original, restored);
        var snapshots = Directory.GetFiles(_root.FullName, "*.bak");
        Assert.Equal(3, snapshots.Length);
        var originalKeys = Directory.GetFiles(_root.FullName, "*.bak.secrets");
        Assert.Equal(2, originalKeys.Length);
    }

    [Fact]
    public async Task ChangedWalDataGetsItsOwnSnapshotOnRepeatedMigrationFailure()
    {
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        await _store.SaveConfigAsync("office", "protected", _ct).ConfigureAwait(false);
        await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        _store.ClearPool();
        SchemaProbe.Execute(_path, SchemaProbe.UnknownTransport);
        using var writer = SchemaProbe.ConnectTo(_path, SqliteOpenMode.ReadWrite);
        writer.Open();
        using var command = writer.CreateCommand();
        command.CommandText = "PRAGMA journal_mode = WAL; PRAGMA wal_autocheckpoint = 0;";
        command.ExecuteNonQuery();

        await InitializeTogetherAsync(_path, expectRefusal: true).ConfigureAwait(false);
        var originals = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak");
        var first = Assert.Single(originals);
        var saved = await File.ReadAllBytesAsync(first, _ct).ConfigureAwait(false);
        command.CommandText = "INSERT INTO settings (key, value, updated_at) VALUES ('retry', 'changed', '2026-01-01');";
        command.ExecuteNonQuery();
        await InitializeTogetherAsync(_path, expectRefusal: true).ConfigureAwait(false);

        var snapshots = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak");
        Assert.Equal(2, snapshots.Length);
        var keys = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak.secrets");
        Assert.Equal(2, keys.Length);
        var original = await File.ReadAllBytesAsync(first, _ct).ConfigureAwait(false);
        Assert.Equal(saved, original);
        var second = snapshots.Single(path => path != first);
        var value = SchemaProbe.Scalar(second, "SELECT value FROM settings WHERE key = 'retry';");
        Assert.Equal("changed", value);
        await SqliteStateStore.ValidateBackupAsync(second, _ct).ConfigureAwait(false);
        var temporary = Directory.GetFiles(_root.FullName, "*.tmp");
        Assert.Empty(temporary);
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

        await Assert.ThrowsAsync<InvalidDataException>(() => _store.InitializeAsync(_ct)).ConfigureAwait(false);
        var previous = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak");
        Assert.Single(previous);
        SchemaProbe.Execute(_path, "UPDATE routing_lists SET uid = 'second' WHERE id = 2;");
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var savedState = await File.ReadAllBytesAsync(snapshot, _ct).ConfigureAwait(false);
        Assert.Equal(originalState, savedState);
        var current = Directory.GetFiles(_root.FullName, "*.pre-state-schema.bak");
        Assert.Equal(2, current.Length);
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
