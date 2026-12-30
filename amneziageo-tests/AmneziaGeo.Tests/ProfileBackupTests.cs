using System.IO.Compression;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ProfileBackupTests : IDisposable
{
    private readonly DirectoryInfo _root = Directory.CreateTempSubdirectory("ag-archive-");
    private readonly SqliteStateStore _source;
    private readonly SqliteStateStore _destination;
    private readonly BackupService _export;
    private readonly BackupService _import;
    private readonly string _archive;
    private readonly string _target;
    private readonly string _database;
    private readonly CancellationToken _ct = TestContext.Current.CancellationToken;

    /// <summary>
    /// ctor
    /// </summary>
    public ProfileBackupTests()
    {
        var path = Path.Combine(_root.FullName, "state.db");
        _archive = Path.Combine(_root.FullName, "test.zip");
        _target = Path.Combine(_root.FullName, "target");
        Directory.CreateDirectory(_target);
        _database = Path.Combine(_target, "state.db");
        _source = new SqliteStateStore(path);
        _destination = new SqliteStateStore(_database);
        var logger = NullLogger<BackupService>.Instance;
        _export = new BackupService(_source, logger, _root.FullName, () => false);
        _import = new BackupService(_destination, logger, _target, () => false);
    }

    [Theory]
    [InlineData("state.db")]
    [InlineData("state.db.secrets")]
    [InlineData("state.db-wal")]
    [InlineData("state.db-shm")]
    [InlineData("STATE.DB-JOURNAL")]
    public async Task ArchiveCannotReplaceLiveStorage(string file)
    {
        var path = Path.Combine(_root.FullName, file);
        var code = await _export.BackupAsync(path).ConfigureAwait(false);
        Assert.Equal(1, code);
        var created = File.Exists(path);
        Assert.False(created);
    }

    [Fact]
    public async Task RoundTripKeepsLocalInstallationAndRetainsPreviousPair()
    {
        await PackAsync().ConfigureAwait(false);
        var before = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        using (var zip = ZipFile.OpenRead(_archive))
        {
            var key = zip.GetEntry("state.db.secrets");
            Assert.NotNull(key);
            Assert.Equal(32, key.Length);
            var entry = zip.GetEntry("manifest.json");
            Assert.NotNull(entry);
            using var stream = entry.Open();
            var info = await JsonSerializer.DeserializeAsync<BackupManifest>(stream, cancellationToken: _ct).ConfigureAwait(false);
            Assert.NotNull(info);
            Assert.Equal(2, info.FormatVersion);
        }

        var restored = await _import.RestoreAsync(_archive, true).ConfigureAwait(false);
        Assert.Equal(0, restored);
        var after = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        Assert.Equal(before, after);
        var entries = await _destination.ListSubscriptionsAsync(_ct).ConfigureAwait(false);
        var saved = Assert.Single(entries);
        Assert.Equal("https://example.test/transfer", saved.Url);
        var oldKeys = Directory.GetFiles(_target, "state.db.pre-restore-*.secrets");
        var oldKey = Assert.Single(oldKeys);
        var oldDatabase = Path.ChangeExtension(oldKey, null);
        await SqliteStateStore.ValidateBackupAsync(oldDatabase, _ct).ConfigureAwait(false);
        AssertClean();
    }

    [Theory]
    [InlineData("state.db")]
    [InlineData("state.db.secrets")]
    [InlineData("wrong-key")]
    [InlineData("duplicate")]
    public async Task IncompleteArchiveLeavesTheLiveProfileUntouched(string problem)
    {
        await PackAsync().ConfigureAwait(false);
        using (var zip = ZipFile.Open(_archive, ZipArchiveMode.Update))
        {
            if (problem == "duplicate")
            {
                zip.CreateEntry("state.db");
            }
            else if (problem == "wrong-key")
            {
                var entry = zip.GetEntry("state.db.secrets");
                Assert.NotNull(entry);
                using var stream = entry.Open();
                var bytes = new byte[32];
                await stream.WriteAsync(bytes, _ct).ConfigureAwait(false);
            }
            else
            {
                var entry = zip.GetEntry(problem);
                Assert.NotNull(entry);
                entry.Delete();
            }
        }

        var restored = await _import.RestoreAsync(_archive, true).ConfigureAwait(false);
        Assert.Equal(1, restored);
        await AssertOriginalAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task EarlierPlainArchiveRestoresLegacyConfigsAndKeepsLocalId()
    {
        await _source.InitializeAsync(_ct).ConfigureAwait(false);
        await _destination.InitializeAsync(_ct).ConfigureAwait(false);
        var before = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        var db = Path.Combine(_root.FullName, "legacy.db");
        await _source.BackupToAsync(db, _ct).ConfigureAwait(false);
        using (var zip = ZipFile.Open(_archive, ZipArchiveMode.Create))
        {
            zip.CreateEntryFromFile(db, "state.db");
            var date = DateTimeOffset.UtcNow;
            var manifest = new BackupManifest("amneziageo-backup", 1, date, "1.0", true, []);
            var entry = zip.CreateEntry("manifest.json");
            using (var stream = entry.Open())
            {
                await JsonSerializer.SerializeAsync(stream, manifest, cancellationToken: _ct).ConfigureAwait(false);
            }

            var config = zip.CreateEntry("Configurations/legacy.conf");
            using var output = config.Open();
            using var writer = new StreamWriter(output);
            await writer.WriteAsync("legacy").ConfigureAwait(false);
        }

        var restored = await _import.RestoreAsync(_archive, true).ConfigureAwait(false);
        Assert.Equal(0, restored);
        var after = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        Assert.Equal(before, after);
        var path = Path.Combine(_target, "config", "legacy.conf");
        var content = await File.ReadAllTextAsync(path, _ct).ConfigureAwait(false);
        Assert.Equal("legacy", content);
        AssertClean();
    }

    [Theory]
    [InlineData(SchemaProbe.VersionOne)]
    [InlineData(SchemaProbe.LegacyPort)]
    [InlineData(SchemaProbe.LegacyTransport)]
    [InlineData(SchemaProbe.Unmarked + """
        ALTER TABLE subscription_configs DROP COLUMN profile;
        ALTER TABLE subscriptions DROP COLUMN personal_state;
        ALTER TABLE configs DROP COLUMN sort_order;
        """)]
    public async Task EarlierSchemaIsUpgradedBeforeReturningTheRestoredProfile(string layout)
    {
        await PackAsync().ConfigureAwait(false);
        var id = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        var sql = $"""
            {layout}
            UPDATE subscriptions SET upload = 113, download = 691 WHERE name = 'source';
            INSERT INTO config_transport (name, services_port, updated_at) VALUES ('home', 9443, '2026-01-01');
            INSERT INTO configs (name, text, created_at, updated_at)
            VALUES ('home', 'profile text', '2026-01-01', '2026-01-01');
            INSERT INTO subscription_configs (subscription, remark, config_name, updated_at)
            VALUES ('source', 'nl', 'home', '2026-01-01');
            """;
        ChangeArchive(sql);
        var original = await File.ReadAllBytesAsync(_archive, _ct).ConfigureAwait(false);

        var restored = await _import.RestoreAsync(_archive, true).ConfigureAwait(false);

        Assert.Equal(0, restored);
        var file = await File.ReadAllBytesAsync(_archive, _ct).ConfigureAwait(false);
        Assert.Equal(original, file);
        var version = SchemaProbe.Scalar(_database, "SELECT version FROM state_schema WHERE id = 1;");
        Assert.Equal(2L, version);
        var after = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        Assert.Equal(id, after);
        var entries = await _destination.ListSubscriptionsAsync(_ct).ConfigureAwait(false);
        var saved = Assert.Single(entries);
        Assert.Equal("https://example.test/transfer", saved.Url);
        Assert.Equal(113, saved.Upload);
        Assert.Equal(691, saved.Download);
        var members = await _destination.ListSubscriptionMembersAsync("source", _ct).ConfigureAwait(false);
        var member = Assert.Single(members);
        Assert.Equal("home", member.ConfigName);
        var text = await _destination.GetConfigTextAsync(member.ConfigName, _ct).ConfigureAwait(false);
        Assert.Equal("profile text", text);
        var transport = await _destination.GetConfigTransportAsync("home", _ct).ConfigureAwait(false);
        Assert.NotNull(transport);
        Assert.Equal(9443, transport.ServicesPort);
        AssertClean();
    }

    [Theory]
    [InlineData("PRAGMA user_version = 2;")]
    [InlineData("UPDATE state_schema SET version = 3;")]
    [InlineData("UPDATE state_schema SET version = 1;")]
    [InlineData("DROP INDEX routing_list_rules_role;")]
    [InlineData("DROP INDEX subscription_configs_member; CREATE INDEX subscription_configs_member ON subscription_configs (config_name, present);")]
    [InlineData("DROP INDEX configs_catalog; ALTER TABLE configs DROP COLUMN sort_order;")]
    [InlineData(SchemaProbe.Unmarked + " DROP TABLE configs;")]
    [InlineData(SchemaProbe.UnknownTransport)]
    [InlineData(SchemaProbe.Unmarked + " ALTER TABLE config_transport ADD COLUMN api_port TEXT;")]
    [InlineData(SchemaProbe.Unmarked + " CREATE TABLE unrelated(id INTEGER PRIMARY KEY);")]
    [InlineData("PRAGMA foreign_keys = OFF; INSERT INTO routing_settings(list_id, updated_at) VALUES (19, '2026-01-01');")]
    public async Task IncompatibleDatabaseNeverReplacesTheLiveProfile(string sql)
    {
        await PackAsync().ConfigureAwait(false);
        var id = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        var keyFile = _database + ".secrets";
        var key = await File.ReadAllBytesAsync(keyFile, _ct).ConfigureAwait(false);
        ChangeArchive(sql);

        var result = await _import.RestoreAsync(_archive, true).ConfigureAwait(false);

        Assert.Equal(1, result);
        var after = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        Assert.Equal(id, after);
        var storedKey = await File.ReadAllBytesAsync(keyFile, _ct).ConfigureAwait(false);
        Assert.Equal(key, storedKey);
        await AssertOriginalAsync().ConfigureAwait(false);
    }

    private void ChangeArchive(string sql)
    {
        using var zip = ZipFile.Open(_archive, ZipArchiveMode.Update);
        var entry = zip.GetEntry("state.db");
        Assert.NotNull(entry);
        var database = Path.Combine(_root.FullName, "fixture.db");
        entry.ExtractToFile(database);
        entry.Delete();
        SchemaProbe.Execute(database, sql);
        zip.CreateEntryFromFile(database, "state.db");
    }

    [Fact]
    public async Task FailedInstallReturnsEveryPreviousFile()
    {
        await PackAsync().ConfigureAwait(false);
        var collision = Path.Combine(_target, "config");
        await File.WriteAllTextAsync(collision, "occupied", _ct).ConfigureAwait(false);
        var restored = await _import.RestoreAsync(_archive, true).ConfigureAwait(false);
        Assert.Equal(1, restored);
        var stillHere = await File.ReadAllTextAsync(collision, _ct).ConfigureAwait(false);
        Assert.Equal("occupied", stillHere);
        await AssertOriginalAsync().ConfigureAwait(false);
    }

    [Fact]
    public async Task LegacySeedMovesOnlyTheUserDatabaseWithItsKey()
    {
        await _source.InitializeAsync(_ct).ConfigureAwait(false);
        var id = await XrayOrigin.HwidAsync(_source, _ct).ConfigureAwait(false);
        _source.ClearPool();
        var machine = Path.Combine(_root.FullName, "machine.db.secrets");
        await File.WriteAllTextAsync(machine, "machine", _ct).ConfigureAwait(false);
        DataMigration.Seed(_root.FullName, _target, NullLogger.Instance);
        var after = await XrayOrigin.HwidAsync(_destination, _ct).ConfigureAwait(false);
        Assert.Equal(id, after);
        var retired = Path.Combine(_root.FullName, "state.db.legacy");
        await SqliteStateStore.ValidateBackupAsync(retired, _ct).ConfigureAwait(false);
        var content = await File.ReadAllTextAsync(machine, _ct).ConfigureAwait(false);
        Assert.Equal("machine", content);
        var extra = Directory.GetFiles(_target, "machine*");
        Assert.Empty(extra);
        AssertClean();
    }

    private async Task PackAsync()
    {
        await _source.InitializeAsync(_ct).ConfigureAwait(false);
        await _destination.InitializeAsync(_ct).ConfigureAwait(false);
        var saved = new Subscription("source", "https://example.test/transfer");
        await _source.SaveSubscriptionAsync(saved, _ct).ConfigureAwait(false);
        var existing = new Subscription("existing", "https://example.test/existing");
        await _destination.SaveSubscriptionAsync(existing, _ct).ConfigureAwait(false);
        var result = await _export.BackupAsync(_archive).ConfigureAwait(false);
        Assert.Equal(0, result);
    }

    private async Task AssertOriginalAsync()
    {
        var entries = await _destination.ListSubscriptionsAsync(_ct).ConfigureAwait(false);
        var entry = Assert.Single(entries);
        Assert.Equal("https://example.test/existing", entry.Url);
        var retired = Directory.GetFiles(_target, "state.db.pre-restore-*");
        Assert.Empty(retired);
        AssertClean();
    }

    private void AssertClean()
    {
        var remains = Directory.GetDirectories(_target, ".restore-*");
        Assert.Empty(remains);
    }

    public void Dispose()
    {
        _source.ClearPool();
        _destination.ClearPool();
        _root.Delete(true);
    }
}
