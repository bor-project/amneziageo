using System.Globalization;

using AmneziaGeo.Decl;

using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal.Legacy;

/// <summary>
/// Переносит данные формата user_version 1 в исходную версию схемы.
/// </summary>
internal static class LegacyStateMigration
{
    internal static string? Prepare(
        SqliteCommand command,
        IReadOnlyDictionary<string, string> source,
        IReadOnlyDictionary<string, string> tables,
        string? backupSource,
        CancellationToken ct)
    {
        var restoring = backupSource is null;
        ValidateSource(command, source, tables, restoring);
        ct.ThrowIfCancellationRequested();
        if (backupSource is null)
        {
            return null;
        }

        var suffix = BackupSuffix(command, source);
        return StateSnapshot.Save(backupSource, suffix, ct);
    }

    internal static void Apply(
        SqliteCommand command,
        IReadOnlyDictionary<string, string> source,
        IReadOnlyDictionary<string, string> tables,
        Ipv6Mode? ipv6Mode,
        CancellationToken ct)
    {
        command.CommandText = """
            DROP TRIGGER IF EXISTS routing_list_totals_insert;
            DROP TRIGGER IF EXISTS routing_list_totals_update;
            DROP TRIGGER IF EXISTS routing_list_totals_delete;
            DROP INDEX IF EXISTS routing_lists_catalog;
            DROP INDEX IF EXISTS routing_lists_uid;
            """;
        command.ExecuteNonQuery();
        foreach (var (name, sql) in tables)
        {
            ct.ThrowIfCancellationRequested();
            if (!source.TryGetValue(name, out var previous))
            {
                command.CommandText = sql;
                command.ExecuteNonQuery();
            }
            else if (previous != sql.ReplaceLineEndings("\n"))
            {
                Rebuild(command, name, sql);
            }
        }

        if (source.ContainsKey("profiles"))
        {
            MoveProfiles(command);
        }

        SetDefaults(command, ipv6Mode);
    }

    private static void ValidateSource(
        SqliteCommand command,
        IReadOnlyDictionary<string, string> source,
        IReadOnlyDictionary<string, string> tables,
        bool restoring)
    {
        foreach (var (name, sql) in source)
        {
            var valid = name switch
            {
                "routing_list_totals_insert" or "routing_list_totals_update" or "routing_list_totals_delete"
                    => sql.StartsWith("CREATE TRIGGER ", StringComparison.OrdinalIgnoreCase),
                "routing_lists_catalog" => sql.StartsWith("CREATE INDEX ", StringComparison.OrdinalIgnoreCase),
                "routing_lists_uid" => sql.StartsWith("CREATE UNIQUE INDEX ", StringComparison.OrdinalIgnoreCase),
                _ => (tables.ContainsKey(name) || name is "profiles" or "profile_state")
                    && sql.StartsWith("CREATE TABLE ", StringComparison.OrdinalIgnoreCase),
            };
            if (!valid)
            {
                throw new InvalidDataException("Unknown object in legacy state database.");
            }
        }

        if (source.ContainsKey("profile_state") && !source.ContainsKey("profiles"))
        {
            throw new InvalidDataException("Incomplete legacy profiles.");
        }

        if (source.ContainsKey("configs") && source.ContainsKey("settings"))
        {
            var settings = Columns(command, "settings");
            var configs = Columns(command, "configs");
            if (settings.ContainsKey("key") && settings.ContainsKey("value")
                && configs.ContainsKey("name") && (configs.ContainsKey("text") || configs.ContainsKey("config_text")))
            {
                return;
            }
        }

        if (!restoring && IsEarlyState(command, source))
        {
            return;
        }

        throw new InvalidDataException("Unrecognized legacy state database.");
    }

    private static bool IsEarlyState(SqliteCommand command, IReadOnlyDictionary<string, string> source)
    {
        if (source.Count == 1 && source.ContainsKey("config_transport"))
        {
            var transport = Columns(command, "config_transport");
            return transport.ContainsKey("use_ws") && transport.ContainsKey("ws_port");
        }

        if (source.Count == 1 && source.ContainsKey("config_dns"))
        {
            var dns = Columns(command, "config_dns");
            return dns.ContainsKey("servers");
        }

        if (source.ContainsKey("routing_lists") && source.Keys.All(name => name is
            "routing_lists" or "routing_list_origins" or "routing_settings" or "routing_list_rules"))
        {
            var lists = Columns(command, "routing_lists");
            return lists.ContainsKey("routes_json") && lists.ContainsKey("domains_json");
        }

        return false;
    }

    private static string BackupSuffix(SqliteCommand command, IReadOnlyDictionary<string, string> source)
    {
        if (source.ContainsKey("profiles"))
        {
            return ".pre-profiles.bak";
        }

        command.CommandText = """
            SELECT 1 FROM pragma_index_list('routing_lists') l
            JOIN pragma_index_info(l.name) i WHERE l."unique" = 1 AND i.name = 'name';
            """;
        return command.ExecuteScalar() is not null ? ".pre-list-ids.bak" : ".pre-state-schema.bak";
    }

    private static Dictionary<string, bool> Columns(SqliteCommand command, string name)
    {
        var fields = new Dictionary<string, bool>(StringComparer.Ordinal);
        command.CommandText = """
            SELECT name, pk OR ("notnull" AND dflt_value IS NULL), hidden
            FROM pragma_table_xinfo($name) ORDER BY cid;
            """;
        command.Parameters.AddWithValue("$name", name);
        using (var reader = command.ExecuteReader())
        {
            while (reader.Read())
            {
                if (reader.GetInt32(2) != 0)
                {
                    throw new InvalidDataException("Unexpected hidden column in state database.");
                }

                var field = reader.GetString(0);
                var required = reader.GetBoolean(1);
                fields.Add(field, required);
            }
        }

        command.Parameters.Clear();
        return fields;
    }

    private static void Rebuild(SqliteCommand command, string table, string definition)
    {
        var source = Columns(command, table);
        command.CommandText = $"ALTER TABLE {table} RENAME TO previous_state_table; {definition};";
        command.ExecuteNonQuery();
        var target = Columns(command, table);
        var insert = new List<string>();
        var select = new List<string>();
        var previousConfig = table == "configs" && source.ContainsKey("config_text") && !source.ContainsKey("text");
        foreach (var (field, required) in target)
        {
            if (source.Remove(field))
            {
                insert.Add(field);
                select.Add(field);
            }
            else if (previousConfig && field == "text")
            {
                insert.Add(field);
                select.Add("config_text");
                source.Remove("config_text");
            }
            else if (previousConfig && field == "created_at")
            {
                insert.Add(field);
                select.Add("updated_at");
            }
            else if (required)
            {
                throw new InvalidDataException($"Missing column in legacy {table}.");
            }
        }

        if (previousConfig && source.Remove("id"))
        {
            insert.Add("rowid");
            select.Add("id");
        }
        else if (table == "config_transport")
        {
            if (source.ContainsKey("api_port"))
            {
                command.CommandText = """
                    SELECT 1 FROM pragma_table_info('previous_state_table')
                    WHERE name = 'api_port' AND upper(type) = 'INTEGER'
                        AND "notnull" = 1 AND dflt_value = '0' AND pk = 0;
                    """;
                if (command.ExecuteScalar() is not null)
                {
                    source.Remove("api_port");
                }
            }

            source.Remove("leak_guard");
        }

        if (source.Count != 0 || insert.Count == 0)
        {
            throw new InvalidDataException($"Unknown columns in legacy {table}.");
        }

        var fields = string.Join(", ", insert);
        var values = string.Join(", ", select);
        command.CommandText = $"INSERT INTO {table} ({fields}) SELECT {values} FROM previous_state_table;";
        command.ExecuteNonQuery();
        if (definition.Contains("AUTOINCREMENT", StringComparison.Ordinal))
        {
            command.CommandText = $"""
                INSERT INTO sqlite_sequence (name, seq)
                    SELECT '{table}', 0 WHERE NOT EXISTS (SELECT 1 FROM sqlite_sequence WHERE name = '{table}');
                UPDATE sqlite_sequence SET seq = MAX(seq,
                    COALESCE((SELECT seq FROM sqlite_sequence WHERE name = 'previous_state_table'), 0))
                WHERE name = '{table}';
                """;
            command.ExecuteNonQuery();
        }

        command.CommandText = "DROP TABLE previous_state_table;";
        command.ExecuteNonQuery();
    }

    private static void MoveProfiles(SqliteCommand command)
    {
        command.CommandText = $"""
            SELECT config, CASE WHEN use_routing <> 0 THEN coalesce(routing_list_id, '') ELSE '' END
            FROM profiles
            ORDER BY (name = (SELECT value FROM settings WHERE key = '{StateKeys.SelectedTarget}')) DESC, updated_at DESC
            LIMIT 1;
            """;
        var selected = default(string);
        var list = string.Empty;
        using (var reader = command.ExecuteReader())
        {
            if (reader.Read())
            {
                selected = reader.GetString(0);
                list = reader.GetString(1);
            }
        }

        if (selected is not null)
        {
            command.CommandText = $"""
                INSERT INTO settings (key, value, updated_at)
                VALUES ('{StateKeys.SelectedTarget}', $target, $now), ('{StateKeys.SelectedRoutingList}', $list, $now)
                ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                """;
            var timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
            command.Parameters.AddWithValue("$target", selected);
            command.Parameters.AddWithValue("$list", list);
            command.Parameters.AddWithValue("$now", timestamp);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }

        command.CommandText = "DROP TABLE profiles; DROP TABLE IF EXISTS profile_state;";
        command.ExecuteNonQuery();
    }

    private static void SetDefaults(SqliteCommand command, Ipv6Mode? ipv6Mode)
    {
        command.CommandText = $"""
            UPDATE config_transport SET mtu = 0 WHERE mtu = 1280
                AND NOT EXISTS (SELECT 1 FROM settings WHERE key = 'schema-legacy-mtu-cleared');
            UPDATE config_transport SET ws_port = 0 WHERE ws_port = 443 AND use_ws = 0 AND ws_host = ''
                AND NOT EXISTS (SELECT 1 FROM settings WHERE key = 'schema-legacy-ws-port-cleared');
            UPDATE config_transport SET mtu_mode = 2 WHERE mtu > 0 AND mtu_mode = 0
                AND NOT EXISTS (SELECT 1 FROM settings WHERE key = 'schema-legacy-mtu-mode-set');
            UPDATE routing_lists SET uid = COALESCE(
                (SELECT o.preset_id FROM routing_list_origins o WHERE o.list_id = routing_lists.id), '')
                WHERE uid = '';
            UPDATE routing_lists SET uid = lower(hex(randomblob(16))) WHERE uid = '';
            INSERT OR IGNORE INTO settings (key, value, updated_at)
                SELECT '{StateKeys.ConfigRoutingDefault}',
                    COALESCE((SELECT value FROM settings WHERE key = '{StateKeys.SelectedRoutingList}'), ''), $now;
            INSERT OR IGNORE INTO settings (key, value, updated_at)
                SELECT '{StateKeys.ConfigRoutingPrefix}' || name,
                    (SELECT value FROM settings WHERE key = '{StateKeys.ConfigRoutingDefault}'), $now FROM configs;
            """;
        var timestamp = DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
        command.Parameters.AddWithValue("$now", timestamp);
        command.ExecuteNonQuery();
        command.Parameters.Clear();
        if (ipv6Mode is not null)
        {
            command.CommandText = "UPDATE config_transport SET ipv6_mode = $mode WHERE ipv6_mode IS NULL;";
            var mode = (int)ipv6Mode.Value;
            command.Parameters.AddWithValue("$mode", mode);
            command.ExecuteNonQuery();
            command.Parameters.Clear();
        }
    }
}
