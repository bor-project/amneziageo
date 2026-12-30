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
        var start = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var tasks = Enumerable.Range(0, 4).Select(_ => OpenAsync()).ToArray();
        start.SetResult();
        await Task.WhenAll(tasks).ConfigureAwait(false);
        var locale = preferences.Read("ui", "lang");
        Assert.Equal("ru", locale);
        var version = SchemaProbe.Scalar(_path, "PRAGMA user_version;");
        Assert.Equal(1L, version);
        var stamp = SchemaProbe.Scalar(_path, "SELECT version FROM state_schema WHERE id = 1;");
        Assert.Equal(1L, stamp);
        var backups = Directory.GetFiles(_root.FullName, "*.bak");
        Assert.Empty(backups);

        async Task OpenAsync()
        {
            await start.Task.ConfigureAwait(false);
            var store = new SqliteStateStore(_path);
            await store.InitializeAsync(_ct).ConfigureAwait(false);
        }
    }

    [Theory]
    [InlineData("PRAGMA user_version = 2;")]
    [InlineData("UPDATE state_schema SET version = 2;")]
    [InlineData("DELETE FROM state_schema;")]
    [InlineData("ALTER TABLE configs DROP COLUMN sort_order;")]
    [InlineData("DROP TABLE state_schema; PRAGMA user_version = 0;")]
    [InlineData("DROP TABLE state_schema; DROP TABLE settings;")]
    [InlineData("DROP TABLE state_schema; DROP TABLE configs;")]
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

    [Fact]
    public async Task LegacyUpgradeRequiresTheOriginalStorageKey()
    {
        await _store.InitializeAsync(_ct).ConfigureAwait(false);
        var original = await XrayOrigin.HwidAsync(_store, _ct).ConfigureAwait(false);
        _store.ClearPool();
        SchemaProbe.Execute(_path, "DROP TABLE state_schema;");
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
        SchemaProbe.Execute(_path, """
            DROP TABLE state_schema;
            ALTER TABLE config_transport DROP COLUMN services_port;
            DROP INDEX routing_lists_uid;
            INSERT INTO routing_lists (id, name, routes_json, domains_json, updated_at, uid)
            VALUES (1, 'one', '[]', '[]', '2026-01-01', 'duplicate'), (2, 'two', '[]', '[]', '2026-01-01', 'duplicate');
            """);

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
