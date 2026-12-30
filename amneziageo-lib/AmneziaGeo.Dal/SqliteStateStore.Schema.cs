using AmneziaGeo.Dal.Legacy;
using AmneziaGeo.Decl;

using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore
{
    /// <inheritdoc/>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        for (var attempt = 0; ; attempt++)
        {
            try
            {
                await OpenStateAsync(ct).ConfigureAwait(false);
                return;
            }
            catch (SqliteException ex) when (attempt < 2 && ex.SqliteErrorCode is 11 or 26)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                var suspension = await SuspendAsync(ct).ConfigureAwait(false);
                await using (suspension.ConfigureAwait(false))
                {
                    if (attempt == 0)
                    {
                        CorruptQuarantine.MoveAsideSidecars(_databasePath);
                    }
                    else
                    {
                        CorruptQuarantine.MoveAside(_databasePath);
                    }
                }
            }
        }
    }

    private async Task OpenStateAsync(CancellationToken ct)
    {
        await _gate.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            await PrepareSchemaAsync(_databasePath, LegacyIpv6Mode, false, ct).ConfigureAwait(false);
        }
        finally
        {
            _gate.Leave();
        }
    }

    internal static Task UpgradeBackupAsync(string path, CancellationToken ct)
    {
        return PrepareSchemaAsync(path, null, true, ct);
    }

    private static async Task PrepareSchemaAsync(
        string path,
        Ipv6Mode? ipv6Mode,
        bool restoring,
        CancellationToken ct)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = restoring ? SqliteOpenMode.ReadWrite : SqliteOpenMode.ReadWriteCreate,
            Pooling = false,
            ForeignKeys = false,
        };
        var connectionString = options.ToString();
        using var connection = new SqliteConnection(connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        using var command = connection.CreateCommand();
        command.CommandText = "PRAGMA trusted_schema = OFF; PRAGMA legacy_alter_table = ON;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        var current = IsCurrent(connection);
        if (!current)
        {
            try
            {
                await InitializeSchemaAsync(connection, path, ipv6Mode, restoring, ct).ConfigureAwait(false);
            }
            catch (SqliteException ex)
            {
                System.Diagnostics.Debug.WriteLine(ex);
                throw new InvalidDataException("Unable to upgrade the state database.", ex);
            }
        }

        command.CommandText = restoring ? "PRAGMA journal_mode = DELETE;" : "PRAGMA journal_mode = WAL;";
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
    }

    private static bool IsCurrent(SqliteConnection connection)
    {
        using var transaction = connection.BeginTransaction(deferred: true);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var objects = ReadDefinitions(command);
        var current = ReadSchemaState(command, objects) == SchemaState.Current;
        transaction.Commit();
        return current;
    }

    private enum SchemaState
    {
        Unmarked,
        PreviousTotals,
        VersionOne,
        Current,
    }

    private static SchemaState ReadSchemaState(
        SqliteCommand command,
        IReadOnlyDictionary<string, string> objects)
    {
        command.CommandText = "PRAGMA application_id;";
        if (command.ExecuteScalar() is not 0L)
        {
            throw new InvalidDataException("Unknown database application.");
        }

        command.CommandText = "PRAGMA user_version;";
        var format = command.ExecuteScalar();
        if (format is not (0L or 1L))
        {
            throw new InvalidDataException("Unsupported state database format.");
        }

        if (!objects.TryGetValue("state_schema", out var marker))
        {
            return SchemaState.Unmarked;
        }

        if (format is not 1L || marker != StateDatabaseSchema.Marker.ReplaceLineEndings("\n"))
        {
            throw new InvalidDataException("Invalid state database marker.");
        }

        command.CommandText = "SELECT version FROM state_schema WHERE id = 1 AND NOT EXISTS (SELECT 1 FROM state_schema WHERE id <> 1);";
        if (command.ExecuteScalar() is not long version || version is not (1 or StateDatabaseSchema.Version))
        {
            throw new InvalidDataException("Unsupported state database version.");
        }

        var tables = StateDatabaseSchema.Tables;
        var baseline = StateDatabaseSchema.VersionOneObjects;
        var indexes = StateDatabaseSchema.ReadIndexes;
        var expected = tables.Count + baseline.Count + 1;
        if (version == StateDatabaseSchema.Version)
        {
            expected += indexes.Count;
        }

        if (objects.Count != expected || !ContainsDefinitions(objects, tables))
        {
            throw new InvalidDataException("Incomplete or unknown state database schema.");
        }

        if (version == StateDatabaseSchema.Version)
        {
            if (ContainsDefinitions(objects, baseline) && ContainsDefinitions(objects, indexes))
            {
                return SchemaState.Current;
            }
        }
        else
        {
            if (ContainsDefinitions(objects, baseline))
            {
                return SchemaState.VersionOne;
            }

            var previous = LegacyRoutingTotals.BeforeExclusions(baseline);
            if (ContainsDefinitions(objects, previous))
            {
                return SchemaState.PreviousTotals;
            }
        }

        throw new InvalidDataException("Unknown state database index or trigger.");
    }

    private static bool ContainsDefinitions(
        IReadOnlyDictionary<string, string> objects,
        IReadOnlyDictionary<string, string> expected)
    {
        foreach (var (name, sql) in expected)
        {
            if (!objects.TryGetValue(name, out var actual) || actual != sql.ReplaceLineEndings("\n"))
            {
                return false;
            }
        }

        return true;
    }

    private static Dictionary<string, string> ReadDefinitions(SqliteCommand command)
    {
        command.CommandText = "SELECT name, sql FROM sqlite_schema WHERE name NOT GLOB 'sqlite_*';";
        var definitions = new Dictionary<string, string>(StringComparer.Ordinal);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                var name = reader.GetString(0);
                var sql = reader.GetString(1).ReplaceLineEndings("\n");
                if (!definitions.TryAdd(name, sql))
                {
                    throw new InvalidDataException("Duplicate state object name.");
                }
            }
        }

        if (definitions.Remove("local_prefs", out var prefs))
        {
            command.CommandText = """
                SELECT group_concat(name, ',') FROM
                    (SELECT name FROM pragma_table_info('local_prefs') ORDER BY cid);
                """;
            if (!prefs.StartsWith("CREATE TABLE ", StringComparison.OrdinalIgnoreCase)
                || command.ExecuteScalar() is not "scope,key,value")
            {
                throw new InvalidDataException("Invalid local preferences table.");
            }
        }

        return definitions;
    }

    private static async Task InitializeSchemaAsync(
        SqliteConnection connection,
        string path,
        Ipv6Mode? ipv6Mode,
        bool restoring,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        using var transaction = connection.BeginTransaction(deferred: false);
        using var command = connection.CreateCommand();
        command.Transaction = transaction;
        var objects = ReadDefinitions(command);
        var state = ReadSchemaState(command, objects);
        if (state == SchemaState.Current)
        {
            transaction.Commit();
            return;
        }

        if (state == SchemaState.Unmarked)
        {
            await CreateBaselineAsync(command, objects, path, ipv6Mode, restoring, ct).ConfigureAwait(false);
        }
        else
        {
            if (!restoring)
            {
                var snapshot = StateSnapshot.Save(path, ".pre-state-v2.bak", ct);
                await ValidateBackupAsync(snapshot, ct).ConfigureAwait(false);
            }

            if (state == SchemaState.PreviousTotals)
            {
                UpgradeTotals(command);
            }
        }

        foreach (var sql in StateDatabaseSchema.ReadIndexes.Values)
        {
            ct.ThrowIfCancellationRequested();
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        command.CommandText = "PRAGMA foreign_key_check;";
        if (command.ExecuteScalar() is not null)
        {
            throw new InvalidDataException("Invalid state database references.");
        }

        command.CommandText = state == SchemaState.Unmarked
            ? $"""
                {StateDatabaseSchema.Marker};
                INSERT INTO state_schema (id, version) VALUES (1, {StateDatabaseSchema.Version});
                PRAGMA user_version = 1;
                """
            : $"UPDATE state_schema SET version = {StateDatabaseSchema.Version} WHERE id = 1;";
        command.ExecuteNonQuery();
        CommitSchema(command, transaction, ct);
    }

    private static void UpgradeTotals(SqliteCommand command)
    {
        var insert = StateDatabaseSchema.VersionOneObjects["routing_list_totals_insert"];
        var update = StateDatabaseSchema.VersionOneObjects["routing_list_totals_update"];
        command.CommandText = $"""
            DROP TRIGGER routing_list_totals_insert;
            DROP TRIGGER routing_list_totals_update;
            {insert};
            {update};
            {StateDatabaseSchema.Totals};
            """;
        command.ExecuteNonQuery();
    }

    private static async Task CreateBaselineAsync(
        SqliteCommand command,
        IReadOnlyDictionary<string, string> objects,
        string path,
        Ipv6Mode? ipv6Mode,
        bool restoring,
        CancellationToken ct)
    {
        command.CommandText = "PRAGMA user_version;";
        var format = command.ExecuteScalar();
        if (objects.Count == 0 && format is 0L && !restoring)
        {
            var file = new FileInfo(path);
            command.CommandText = "SELECT 1 FROM sqlite_schema WHERE name = 'local_prefs';";
            if (file.Length != 0 && command.ExecuteScalar() is null)
            {
                throw new InvalidDataException("Unrecognized empty state database.");
            }

            foreach (var sql in StateDatabaseSchema.Tables.Values)
            {
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
        }
        else if (format is 1L)
        {
            var backupSource = restoring ? null : path;
            var snapshot = LegacyStateMigration.Prepare(command, objects, StateDatabaseSchema.Tables, backupSource, ct);
            if (snapshot is not null && objects.ContainsKey("settings"))
            {
                await ValidateBackupAsync(snapshot, ct).ConfigureAwait(false);
            }

            LegacyStateMigration.Apply(command, objects, StateDatabaseSchema.Tables, ipv6Mode, ct);
            command.CommandText = StateDatabaseSchema.Totals;
            command.ExecuteNonQuery();
        }
        else
        {
            throw new InvalidDataException("Unrecognized state database.");
        }

        foreach (var sql in StateDatabaseSchema.VersionOneObjects.Values)
        {
            command.CommandText = sql;
            command.ExecuteNonQuery();
        }

        command.CommandText = $"""
            INSERT OR IGNORE INTO settings (key, value, updated_at) VALUES
                ('schema-legacy-mtu-cleared', '1', $now),
                ('schema-legacy-ws-port-cleared', '1', $now),
                ('schema-legacy-mtu-mode-set', '1', $now),
                ('{StateKeys.ConfigRoutingDefault}', '', $now);
            """;
        var timestamp = Timestamp();
        command.Parameters.AddWithValue("$now", timestamp);
        command.ExecuteNonQuery();
        command.Parameters.Clear();
    }

    private static void CommitSchema(
        SqliteCommand command,
        SqliteTransaction transaction,
        CancellationToken ct)
    {
        var result = ReadDefinitions(command);
        if (ReadSchemaState(command, result) != SchemaState.Current)
        {
            throw new InvalidDataException("Missing state database marker.");
        }

        ct.ThrowIfCancellationRequested();
        transaction.Commit();
    }
}
