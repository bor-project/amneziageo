using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Tests;

internal static class SchemaProbe
{
    private const string RemoveReadIndexes = """
        DROP INDEX routing_list_rules_role;
        DROP INDEX configs_catalog;
        DROP INDEX subscription_configs_member;
        """;

    internal const string VersionOne = RemoveReadIndexes + " UPDATE state_schema SET version = 1;";
    internal const string Unmarked = RemoveReadIndexes + " DROP TABLE state_schema;";

    internal const string LegacyPort = Unmarked + """
        ALTER TABLE config_transport ADD COLUMN api_port INTEGER NOT NULL DEFAULT 0;
        """;

    internal const string LegacyTransport = LegacyPort + """
        ALTER TABLE config_transport ADD COLUMN leak_guard INTEGER NOT NULL DEFAULT 1;
        """;

    internal const string UnknownTransport = LegacyPort + """
        ALTER TABLE config_transport ADD COLUMN future_option INTEGER NOT NULL DEFAULT 0;
        """;

    internal static void Execute(string path, string sql)
    {
        using var connection = ConnectTo(path, SqliteOpenMode.ReadWriteCreate);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        command.ExecuteNonQuery();
    }

    internal static object? Scalar(string path, string sql)
    {
        using var connection = ConnectTo(path, SqliteOpenMode.ReadOnly);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = sql;
        return command.ExecuteScalar();
    }

    internal static string[] Structure(string path)
    {
        using var connection = ConnectTo(path, SqliteOpenMode.ReadOnly);
        connection.Open();
        using var command = connection.CreateCommand();
        command.CommandText = """
            WITH tables AS (
                SELECT name FROM sqlite_schema WHERE type = 'table' AND name NOT GLOB 'sqlite_*'
            )
            SELECT json_array('column', t.name, a.name, a.type, a."notnull", a.dflt_value, a.pk, a.hidden)
            FROM tables t, pragma_table_xinfo(t.name) a
            UNION ALL
            SELECT json_array('index', t.name, i.name, i."unique", i.origin, i.partial,
                              x.seqno, x.name, x."desc", x.coll, x.key)
            FROM tables t, pragma_index_list(t.name) i, pragma_index_xinfo(i.name) x
            UNION ALL
            SELECT json_array('link', t.name, f."table", f.seq, f."from", f."to", f.on_update, f.on_delete)
            FROM tables t, pragma_foreign_key_list(t.name) f
            UNION ALL
            SELECT json_array(type, name, tbl_name) FROM sqlite_schema WHERE type IN ('trigger', 'view')
            UNION ALL
            SELECT json_array('setting', key, value) FROM settings
            ORDER BY 1;
            """;
        using var reader = command.ExecuteReader();
        var rows = new List<string>();
        while (reader.Read())
        {
            var row = reader.GetString(0);
            rows.Add(row);
        }

        return rows.ToArray();
    }

    internal static SqliteConnection ConnectTo(string path, SqliteOpenMode mode)
    {
        var options = new SqliteConnectionStringBuilder { DataSource = path, Mode = mode, Pooling = false };
        var connectionString = options.ToString();
        return new SqliteConnection(connectionString);
    }
}
