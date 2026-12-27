using System.Globalization;
using System.Text.Json;

using AmneziaGeo.Decl;

using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

/// <summary>
/// SQLite-backed state store.
/// </summary>
public sealed partial class SqliteStateStore(string databasePath, bool legacyIpv6Auto = false) : IStateStore
{
    private readonly string _connectionString = new SqliteConnectionStringBuilder
    {
        DataSource = databasePath,
    }.ToString();

    private readonly ConnectionGate _gate = new();

    public event Action? SubscriptionsChanged;

    private Ipv6Mode? LegacyIpv6Mode => legacyIpv6Auto ? Ipv6Mode.Auto : null;

    private const int SchemaVersion = 1;

    // Marks the one-time rewrite of the former MTU default to "unset".
    private const string LegacyMtuCleared = "schema-legacy-mtu-cleared";

    // Marks the one-time rewrite of the former websocket port default to the port of the Endpoint.
    private const string LegacyWebSocketPortCleared = "schema-legacy-ws-port-cleared";

    // Marks the one-time turn of the sizes stored before the modes into custom ones.
    private const string LegacyMtuModeSet = "schema-legacy-mtu-mode-set";

    /// <inheritdoc/>
    /// <remarks>
    /// Corruption self-heal, escalating: first quarantine only the -wal/-shm sidecars (a stale pair from a
    /// killed process fails recovery of an intact file - its data survives), then quarantine the database
    /// itself and recreate the default empty schema - the agent starts with defaults rather than not at all.
    /// </remarks>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        try
        {
            await InitializeCoreAsync(ct).ConfigureAwait(false);
        }
        catch (SqliteException)
        {
            await QuarantineAsync(CorruptQuarantine.MoveAsideSidecars, ct).ConfigureAwait(false);
            try
            {
                await InitializeCoreAsync(ct).ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                await QuarantineAsync(CorruptQuarantine.MoveAside, ct).ConfigureAwait(false);
                await InitializeCoreAsync(ct).ConfigureAwait(false);
            }
        }
    }

    // Moves the database or its sidecars aside with the store suspended.
    private async Task QuarantineAsync(Action<string> moveAside, CancellationToken ct)
    {
        var suspension = await SuspendAsync(ct).ConfigureAwait(false);
        await using (suspension.ConfigureAwait(false))
        {
            moveAside(databasePath);
        }
    }

    private async Task InitializeCoreAsync(CancellationToken ct)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            // WAL is persisted in the DB header (set once): the 1-5s domain poll reader and on-demand hydration
            // no longer block on the writer's lock, and BackupToAsync's wal_checkpoint(TRUNCATE) becomes
            // meaningful. Safe multi-process on the local ProgramData disk shared by the agent and each tunnel.
            var walCommand = connection.CreateCommand();
            await using (walCommand.ConfigureAwait(false))
            {
                walCommand.CommandText = "PRAGMA journal_mode=WAL;";
                await walCommand.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var schemaVersion = await ReadUserVersionAsync(connection, ct).ConfigureAwait(false);
            if (schemaVersion != SchemaVersion)
            {
                // Prior or unversioned schema: reset to the clean normalized schema (#163, no legacy migration).
                await DropAllTablesAsync(connection, ct).ConfigureAwait(false);
            }

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    CREATE TABLE IF NOT EXISTS geo_files (
                        id             INTEGER PRIMARY KEY AUTOINCREMENT,
                        name           TEXT NOT NULL UNIQUE,
                        source_url     TEXT NOT NULL,
                        updated_at     TEXT NOT NULL,
                        sha256         TEXT NOT NULL,
                        category_count INTEGER NOT NULL,
                        etag           TEXT NOT NULL DEFAULT '',
                        last_modified  TEXT NOT NULL DEFAULT '',
                        update_available INTEGER NOT NULL DEFAULT 0
                    );

                    CREATE TABLE IF NOT EXISTS tunnel_geo (
                        id                INTEGER PRIMARY KEY AUTOINCREMENT,
                        name              TEXT NOT NULL UNIQUE,
                        geo_split         INTEGER NOT NULL,
                        rules_json        TEXT NOT NULL,
                        routes_json       TEXT NOT NULL,
                        domains_json      TEXT NOT NULL,
                        projected         INTEGER NOT NULL DEFAULT 0,
                        proj_split        INTEGER NOT NULL DEFAULT 0,
                        proj_routes_json  TEXT NOT NULL DEFAULT '[]',
                        proj_domains_json TEXT NOT NULL DEFAULT '[]',
                        proj_apps_json    TEXT NOT NULL DEFAULT '[]',
                        proj_direct_routes_json  TEXT NOT NULL DEFAULT '[]',
                        proj_direct_domains_json TEXT NOT NULL DEFAULT '[]',
                        proj_block_routes_json   TEXT NOT NULL DEFAULT '[]',
                        proj_block_domains_json  TEXT NOT NULL DEFAULT '[]',
                        proj_routing_list_id INTEGER,
                        updated_at        TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS config_transport (
                        id         INTEGER PRIMARY KEY AUTOINCREMENT,
                        name       TEXT NOT NULL UNIQUE,
                        use_ws     INTEGER NOT NULL DEFAULT 0,
                        ws_host    TEXT NOT NULL DEFAULT '',
                        ws_port    INTEGER NOT NULL DEFAULT 0,
                        mtu        INTEGER NOT NULL DEFAULT 0,
                        use_ipv6   INTEGER NOT NULL DEFAULT 0,
                        use_router INTEGER NOT NULL DEFAULT 1,
                        allow_inbound INTEGER NOT NULL DEFAULT 0,
                        inbound_network INTEGER NOT NULL DEFAULT 0,
                        use_routing INTEGER NOT NULL DEFAULT 1,
                        allow_signal INTEGER NOT NULL DEFAULT 1,
                        hold_traffic INTEGER NOT NULL DEFAULT 1,
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS transport_proxy_state (
                        id       INTEGER PRIMARY KEY CHECK(id = 1),
                        revision INTEGER NOT NULL,
                        payload  TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS config_dns (
                        id         INTEGER PRIMARY KEY AUTOINCREMENT,
                        name       TEXT NOT NULL UNIQUE,
                        servers    TEXT NOT NULL DEFAULT '',
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS config_exclusions (
                        id               INTEGER PRIMARY KEY AUTOINCREMENT,
                        name             TEXT NOT NULL UNIQUE,
                        exclusions       TEXT NOT NULL DEFAULT '',
                        auto_exclude_lan INTEGER NOT NULL DEFAULT 1,
                        updated_at       TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS configs (
                        name       TEXT PRIMARY KEY,
                        text       TEXT NOT NULL,
                        created_at TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS subscriptions (
                        name           TEXT PRIMARY KEY,
                        url            TEXT NOT NULL,
                        title          TEXT NOT NULL DEFAULT '',
                        interval_hours INTEGER NOT NULL DEFAULT 0,
                        upload         INTEGER NOT NULL DEFAULT 0,
                        download       INTEGER NOT NULL DEFAULT 0,
                        total          INTEGER NOT NULL DEFAULT 0,
                        expires_at     TEXT NOT NULL DEFAULT '',
                        checked_at     TEXT NOT NULL DEFAULT '',
                        last_error     TEXT NOT NULL DEFAULT '',
                        created_at     TEXT NOT NULL,
                        updated_at     TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS subscription_configs (
                        subscription TEXT NOT NULL,
                        remark       TEXT NOT NULL,
                        config_name  TEXT NOT NULL,
                        present      INTEGER NOT NULL DEFAULT 1,
                        updated_at   TEXT NOT NULL,
                        PRIMARY KEY (subscription, remark)
                    );

                    CREATE TABLE IF NOT EXISTS domain_ips (
                        id         INTEGER PRIMARY KEY AUTOINCREMENT,
                        tunnel     TEXT NOT NULL,
                        domain     TEXT NOT NULL,
                        ip         TEXT NOT NULL,
                        updated_at TEXT NOT NULL,
                        UNIQUE (tunnel, domain, ip)
                    );

                    CREATE TABLE IF NOT EXISTS route_memory (
                        tunnel     TEXT NOT NULL,
                        address    TEXT NOT NULL,
                        verdict    TEXT NOT NULL,
                        by_name    INTEGER NOT NULL,
                        by_app     INTEGER NOT NULL,
                        seen_at    TEXT NOT NULL,
                        PRIMARY KEY (tunnel, address)
                    );

                    CREATE TABLE IF NOT EXISTS geo_sources (
                        id         INTEGER PRIMARY KEY AUTOINCREMENT,
                        name       TEXT NOT NULL UNIQUE,
                        kind       TEXT NOT NULL,
                        url        TEXT NOT NULL,
                        position   INTEGER NOT NULL,
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS settings (
                        id         INTEGER PRIMARY KEY AUTOINCREMENT,
                        key        TEXT NOT NULL UNIQUE,
                        value      TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS tunnel_state (
                        name       TEXT PRIMARY KEY,
                        status     TEXT NOT NULL,
                        updated_at TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS routing_lists (
                        id                  INTEGER PRIMARY KEY AUTOINCREMENT,
                        name                TEXT NOT NULL,
                        routes_json         TEXT NOT NULL,
                        domains_json        TEXT NOT NULL,
                        direct_routes_json  TEXT NOT NULL DEFAULT '[]',
                        direct_domains_json TEXT NOT NULL DEFAULT '[]',
                        block_routes_json   TEXT NOT NULL DEFAULT '[]',
                        block_domains_json  TEXT NOT NULL DEFAULT '[]',
                        exclude_routes_json  TEXT NOT NULL DEFAULT '[]',
                        exclude_domains_json TEXT NOT NULL DEFAULT '[]',
                        updated_at          TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS routing_list_rules (
                        id         INTEGER PRIMARY KEY AUTOINCREMENT,
                        list_id    INTEGER NOT NULL REFERENCES routing_lists(id) ON DELETE CASCADE,
                        kind       TEXT NOT NULL,
                        value      TEXT NOT NULL,
                        role       TEXT NOT NULL DEFAULT 'Proxy',
                        position   INTEGER NOT NULL,
                        updated_at TEXT NOT NULL,
                        UNIQUE (list_id, position)
                    );

                    CREATE TABLE IF NOT EXISTS routing_settings (
                        list_id          INTEGER PRIMARY KEY REFERENCES routing_lists(id) ON DELETE CASCADE,
                        exclusions       TEXT NOT NULL DEFAULT '',
                        all_udp          INTEGER NOT NULL DEFAULT 0,
                        mode             TEXT NOT NULL DEFAULT 'split',
                        use_ipv6         INTEGER NOT NULL DEFAULT 0,
                        use_global_proxy INTEGER NOT NULL DEFAULT 0,
                        updated_at       TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS routing_list_origins (
                        list_id    INTEGER PRIMARY KEY,
                        preset_id  TEXT NOT NULL UNIQUE,
                        source     TEXT NOT NULL DEFAULT '',
                        updated    TEXT NOT NULL DEFAULT '',
                        pending    TEXT NOT NULL DEFAULT '',
                        updated_at TEXT NOT NULL
                    );
                    """;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            // Every table and column already in the file: a migration that is in place is skipped, so a
            // start on a current schema raises nothing inside SQLite.
            var schema = await ReadSchemaAsync(connection, ct).ConfigureAwait(false);

            // Projection columns hold the live routing; user columns hold config intent.
            await AddColumnAsync(connection, schema, "tunnel_geo", "projected", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_split", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_routes_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_domains_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            // Materialized app matchers for the projection (config path derives apps from rules).
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_apps_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);

            // The share of the list this tunnel carries: a machine keeping several up gives each its own.
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_direct_routes_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_direct_domains_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_block_routes_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_block_domains_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);

            // Routing list a live projection came from (null for full-tunnel / no-list).
            await AddColumnAsync(connection, schema, "tunnel_geo", "proj_routing_list_id", "INTEGER", ct).ConfigureAwait(false);

            // HTTP validators for conditional update-checks.
            await AddColumnAsync(connection, schema, "geo_files", "etag", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "geo_files", "last_modified", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            // Verdict of the last update check, kept off the agent's heap.
            await AddColumnAsync(connection, schema, "geo_files", "update_available", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // WebSocket transport host.
            await AddColumnAsync(connection, schema, "config_transport", "ws_host", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            // Stores the requested MTU.
            await AddColumnAsync(connection, schema, "config_transport", "mtu", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await RewriteOnceAsync(connection, LegacyMtuCleared, "UPDATE config_transport SET mtu = 0 WHERE mtu = 1280;", ct).ConfigureAwait(false);

            // A websocket port nobody chose follows the port of the Endpoint: the transport stands off at its defaults.
            await RewriteOnceAsync(
                connection,
                LegacyWebSocketPortCleared,
                "UPDATE config_transport SET ws_port = 0 WHERE ws_port = 443 AND use_ws = 0 AND ws_host = '';",
                ct).ConfigureAwait(false);

            // Per-config IPv6 opt-in; off keeps the tunnel v4-only. Moved off the routing list (was per-list #149).
            await AddColumnAsync(connection, schema, "config_transport", "use_ipv6", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "config_transport", "ipv6_mode", "INTEGER", ct).ConfigureAwait(false);

            await AddColumnAsync(connection, schema, "config_transport", "client_choices", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "config_transport", "xray_tun", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            if (LegacyIpv6Mode is { } legacyMode)
            {
                var ipv6Command = connection.CreateCommand();
                await using (ipv6Command.ConfigureAwait(false))
                {
                    ipv6Command.CommandText = "UPDATE config_transport SET ipv6_mode = $mode WHERE ipv6_mode IS NULL;";
                    ipv6Command.Parameters.AddWithValue("$mode", (int)legacyMode);
                    await ipv6Command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }

            // How the MTU is picked: 0 auto, 1 from the config text, 2 the stored size. A row that already carries
            // a size kept it as a choice of its own, so it becomes custom; an empty one follows the path.
            await AddColumnAsync(connection, schema, "config_transport", "mtu_mode", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await RewriteOnceAsync(connection, LegacyMtuModeSet, "UPDATE config_transport SET mtu_mode = 2 WHERE mtu > 0 AND mtu_mode = 0;", ct).ConfigureAwait(false);

            // Per-config router: every connection gets its own verdict. Off leaves the route table alone
            // with the rules, and no byte crosses userspace twice.
            await AddColumnAsync(connection, schema, "config_transport", "use_router", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

            // Inbound access from the tunnel, off by default: the server alone, or the whole tunnel network.
            await AddColumnAsync(connection, schema, "config_transport", "allow_inbound", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "config_transport", "inbound_network", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // Routing per config, on by default.
            await AddColumnAsync(connection, schema, "config_transport", "use_routing", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

            // The signal of the server to disconnect per config, taken by default.
            await AddColumnAsync(connection, schema, "config_transport", "allow_signal", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

            // The hold of the traffic per config, on by default; the leak_guard of earlier versions is not read.
            await AddColumnAsync(connection, schema, "config_transport", "hold_traffic", "INTEGER NOT NULL DEFAULT 1", ct).ConfigureAwait(false);

            await AddColumnAsync(connection, schema, "config_transport", "services_port", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // What the names that go through the VPN are asked of per config, what the server picked by default.
            await AddColumnAsync(connection, schema, "config_dns", "vpn_mode", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "config_dns", "vpn_servers", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            // Generation counter, bumped when the materialized set changes.
            await AddColumnAsync(connection, schema, "routing_lists", "generation", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // Routing list a cached resolution belongs to (0 = none/unknown); lets a list's cache be cleaned on removal.
            await AddColumnAsync(connection, schema, "domain_ips", "list_id", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // Per-list IPv6 opt-in (#149); off keeps the tunnel v4-only.
            await AddColumnAsync(connection, schema, "routing_settings", "use_ipv6", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // Global-proxy opt-in: full tunnel minus the Direct bucket; off tunnels only the Proxy bucket.
            await AddColumnAsync(connection, schema, "routing_settings", "use_global_proxy", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // Per-rule role (Proxy/Direct/Block); existing rows default to Proxy.
            await AddColumnAsync(connection, schema, "routing_list_rules", "role", "TEXT NOT NULL DEFAULT 'Proxy'", ct).ConfigureAwait(false);

            // Materialized Direct/Block buckets alongside the Proxy routes_json/domains_json.
            await AddColumnAsync(connection, schema, "routing_lists", "direct_routes_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "routing_lists", "direct_domains_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "routing_lists", "block_routes_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "routing_lists", "block_domains_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);

            // Materialized Exclude bucket (always off-tunnel, either mode).
            await AddColumnAsync(connection, schema, "routing_lists", "exclude_routes_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "routing_lists", "exclude_domains_json", "TEXT NOT NULL DEFAULT '[]'", ct).ConfigureAwait(false);

            // The place a config holds in the list; existing rows share 0 and stay ordered by name.
            await AddColumnAsync(connection, schema, "configs", "sort_order", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // The place a routing list holds in the catalogue; existing rows share 0 and stay ordered by name.
            await AddColumnAsync(connection, schema, "routing_lists", "sort_order", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // A routing list is told apart by its lasting id, not by its name: a list from a server carries the id
            // the server gave it, a local one an id of its own.
            await AddColumnAsync(connection, schema, "routing_lists", "uid", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await FreeRoutingListNamesAsync(connection, ct).ConfigureAwait(false);
            await EnsureRoutingListTotalsAsync(connection, ct).ConfigureAwait(false);
            await ExecuteAsync(
                connection,
                """
                UPDATE routing_lists SET uid = COALESCE((SELECT o.preset_id FROM routing_list_origins o WHERE o.list_id = routing_lists.id), '') WHERE uid = '';
                UPDATE routing_lists SET uid = lower(hex(randomblob(16))) WHERE uid = '';
                CREATE UNIQUE INDEX IF NOT EXISTS routing_lists_uid ON routing_lists (uid);
                """,
                ct).ConfigureAwait(false);

            // What the last reading of a subscription brought and what the server of a config names for it.
            await AddColumnAsync(connection, schema, "subscriptions", "revision", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "subscriptions", "offered", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "subscriptions", "pin", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "subscriptions", "from_hello", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);

            // Why the server of a config keeps the subscription off.
            await AddColumnAsync(connection, schema, "subscriptions", "fault", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "subscriptions", "linked_applied_at", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "subscriptions", "fault_detail", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            // Whether the server keeps a list read-only, and the configuration whose server last handed the list out.
            await AddColumnAsync(connection, schema, "routing_list_origins", "read_only", "INTEGER NOT NULL DEFAULT 0", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "routing_list_origins", "config", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            await AddColumnAsync(connection, schema, "geo_sources", "default_key", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "geo_sources", "pin", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);
            await AddColumnAsync(connection, schema, "geo_sources", "expected_sha256", "TEXT NOT NULL DEFAULT ''", ct).ConfigureAwait(false);

            await DropProfilesAsync(connection, ct).ConfigureAwait(false);

            await MigrateRoutingSelectionsAsync(connection, ct).ConfigureAwait(false);

            await SetUserVersionAsync(connection, ct).ConfigureAwait(false);
        }
    }

    // Keep catalogue reads off the materialized JSON pages.
    private static Task EnsureRoutingListTotalsAsync(SqliteConnection connection, CancellationToken ct)
    {
        const string totals = """
            INSERT OR REPLACE INTO routing_list_totals (list_id, route_count, domain_count)
            SELECT id,
                   CASE WHEN json_valid(routes_json) THEN json_array_length(routes_json) ELSE 0 END
                 + CASE WHEN json_valid(direct_routes_json) THEN json_array_length(direct_routes_json) ELSE 0 END
                 + CASE WHEN json_valid(block_routes_json) THEN json_array_length(block_routes_json) ELSE 0 END,
                   CASE WHEN json_valid(domains_json) THEN json_array_length(domains_json) ELSE 0 END
                 + CASE WHEN json_valid(direct_domains_json) THEN json_array_length(direct_domains_json) ELSE 0 END
                 + CASE WHEN json_valid(block_domains_json) THEN json_array_length(block_domains_json) ELSE 0 END
            FROM routing_lists
            """;
        const string schema = $"""
            CREATE INDEX IF NOT EXISTS routing_lists_catalog ON routing_lists (sort_order, name, id);
            CREATE TABLE IF NOT EXISTS routing_list_totals (
                list_id      INTEGER PRIMARY KEY,
                route_count  INTEGER NOT NULL,
                domain_count INTEGER NOT NULL
            );
            CREATE TRIGGER IF NOT EXISTS routing_list_totals_insert AFTER INSERT ON routing_lists
            BEGIN
                {totals} WHERE id = NEW.id;
            END;
            CREATE TRIGGER IF NOT EXISTS routing_list_totals_update
            AFTER UPDATE OF routes_json, domains_json, direct_routes_json, direct_domains_json,
                            block_routes_json, block_domains_json ON routing_lists
            BEGIN
                {totals} WHERE id = NEW.id;
            END;
            CREATE TRIGGER IF NOT EXISTS routing_list_totals_delete AFTER DELETE ON routing_lists
            BEGIN
                DELETE FROM routing_list_totals WHERE list_id = OLD.id;
            END;
            {totals} WHERE NOT EXISTS (SELECT 1 FROM routing_list_totals t WHERE t.list_id = routing_lists.id);
            """;
        return ExecuteAsync(connection, schema, ct);
    }

    private static async Task MigrateRoutingSelectionsAsync(SqliteConnection connection, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText =
                """
                INSERT OR IGNORE INTO settings (key, value, updated_at)
                SELECT $default, COALESCE((SELECT value FROM settings WHERE key = $legacy), ''), $updated;
                INSERT OR IGNORE INTO settings (key, value, updated_at)
                SELECT $prefix || name, (SELECT value FROM settings WHERE key = $default), $updated FROM configs;
                """;
            command.Parameters.AddWithValue("$default", StateKeys.ConfigRoutingDefault);
            command.Parameters.AddWithValue("$legacy", StateKeys.SelectedRoutingList);
            command.Parameters.AddWithValue("$prefix", StateKeys.ConfigRoutingPrefix);
            command.Parameters.AddWithValue("$updated", Timestamp());
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <remarks>
    /// One-time move off named profiles. The selected profile (else the most recently touched one) hands its
    /// config to the agent's selection and its routing list to the global one; the rest of the pairings are lost.
    /// Dropping the tables is the guard: the schema no longer creates them, so this runs once.
    /// </remarks>
    private async Task DropProfilesAsync(SqliteConnection connection, CancellationToken ct)
    {
        if (!await TableExistsAsync(connection, "profiles", ct).ConfigureAwait(false))
        {
            return;
        }

        await BackupBeforeAsync(connection, ".pre-profiles.bak", ct).ConfigureAwait(false);

        var carried = await ReadCarriedProfileAsync(connection, ct).ConfigureAwait(false);
        if (carried is { } source)
        {
            var write = connection.CreateCommand();
            await using (write.ConfigureAwait(false))
            {
                write.CommandText =
                    """
                    INSERT INTO settings (key, value, updated_at)
                    VALUES ($target, $config, $updated), ($listKey, $list, $updated)
                    ON CONFLICT(key) DO UPDATE SET
                        value      = excluded.value,
                        updated_at = excluded.updated_at;
                    """;
                write.Parameters.AddWithValue("$target", StateKeys.SelectedTarget);
                write.Parameters.AddWithValue("$config", source.Config);
                write.Parameters.AddWithValue("$listKey", StateKeys.SelectedRoutingList);
                write.Parameters.AddWithValue("$list", source.RoutingList);
                write.Parameters.AddWithValue("$updated", Timestamp());
                await write.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        var drop = connection.CreateCommand();
        await using (drop.ConfigureAwait(false))
        {
            drop.CommandText = "DROP TABLE profiles; DROP TABLE IF EXISTS profile_state;";
            await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    // An empty table leaves the settings alone: without profiles the selection already names a config.
    private static async Task<(string Config, string RoutingList)?> ReadCarriedProfileAsync(SqliteConnection connection, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText =
                """
                SELECT config, routing_list_id, use_routing
                FROM profiles
                ORDER BY (name = (SELECT value FROM settings WHERE key = $target)) DESC, updated_at DESC
                LIMIT 1;
                """;
            command.Parameters.AddWithValue("$target", StateKeys.SelectedTarget);

            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                var list = !reader.IsDBNull(1) && reader.GetInt32(2) != 0
                    ? reader.GetInt64(1).ToString(CultureInfo.InvariantCulture)
                    : string.Empty;
                return (reader.GetString(0), list);
            }
        }
    }

    private async Task BackupBeforeAsync(SqliteConnection connection, string suffix, CancellationToken ct)
    {
        var path = databasePath + suffix;
        try
        {
            File.Delete(path);

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = $"VACUUM INTO '{path.Replace("'", "''", StringComparison.Ordinal)}';";
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
        catch (SqliteException)
        {
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    /// <remarks>
    /// One-time move off a former default. The MTU column shipped with 1280, and the agent rewrote exactly that
    /// value to the current default at connect - which left no way to ask for 1280. Those rows become "unset" and
    /// keep the same effective MTU, while an explicit 1280 now reaches the tunnel. The marker is the guard.
    /// </remarks>
    private static async Task RewriteOnceAsync(SqliteConnection connection, string key, string statement, CancellationToken ct)
    {
        var marker = connection.CreateCommand();
        await using (marker.ConfigureAwait(false))
        {
            marker.CommandText = "SELECT 1 FROM settings WHERE key = $key;";
            marker.Parameters.AddWithValue("$key", key);
            if (await marker.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null)
            {
                return;
            }
        }

        var clear = connection.CreateCommand();
        await using (clear.ConfigureAwait(false))
        {
            clear.CommandText = statement;
            await clear.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var mark = connection.CreateCommand();
        await using (mark.ConfigureAwait(false))
        {
            mark.CommandText =
                """
                INSERT INTO settings (key, value, updated_at)
                VALUES ($key, '1', $updated)
                ON CONFLICT(key) DO UPDATE SET
                    value      = excluded.value,
                    updated_at = excluded.updated_at;
                """;
            mark.Parameters.AddWithValue("$key", key);
            mark.Parameters.AddWithValue("$updated", Timestamp());
            await mark.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    /// <remarks>
    /// One-time drop of the unique name of a routing list. SQLite drops no constraint, so the table is built anew
    /// without it, with the same rows, ids and id counter; the rows that point at a list keep pointing at it. The
    /// unique index on the name is the guard.
    /// </remarks>
    private async Task FreeRoutingListNamesAsync(SqliteConnection connection, CancellationToken ct)
    {
        if (!await HasUniqueNameAsync(connection, ct).ConfigureAwait(false))
        {
            return;
        }

        await BackupBeforeAsync(connection, ".pre-list-ids.bak", ct).ConfigureAwait(false);

        // Dropping the old table must not take the rules and settings of every list along by cascade.
        var keys = await ScalarAsync(connection, "PRAGMA foreign_keys;", ct).ConfigureAwait(false);
        await ExecuteAsync(connection, "PRAGMA foreign_keys = OFF;", ct).ConfigureAwait(false);
        try
        {
            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                const string columns = "id, name, routes_json, domains_json, direct_routes_json, direct_domains_json, block_routes_json, block_domains_json, exclude_routes_json, exclude_domains_json, updated_at, generation, sort_order, uid";
                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        $"""
                        CREATE TABLE routing_lists_free (
                            id                   INTEGER PRIMARY KEY AUTOINCREMENT,
                            name                 TEXT NOT NULL,
                            routes_json          TEXT NOT NULL,
                            domains_json         TEXT NOT NULL,
                            direct_routes_json   TEXT NOT NULL DEFAULT '[]',
                            direct_domains_json  TEXT NOT NULL DEFAULT '[]',
                            block_routes_json    TEXT NOT NULL DEFAULT '[]',
                            block_domains_json   TEXT NOT NULL DEFAULT '[]',
                            exclude_routes_json  TEXT NOT NULL DEFAULT '[]',
                            exclude_domains_json TEXT NOT NULL DEFAULT '[]',
                            updated_at           TEXT NOT NULL,
                            generation           INTEGER NOT NULL DEFAULT 0,
                            sort_order           INTEGER NOT NULL DEFAULT 0,
                            uid                  TEXT NOT NULL DEFAULT ''
                        );
                        INSERT INTO routing_lists_free ({columns}) SELECT {columns} FROM routing_lists;
                        CREATE TEMP TABLE routing_lists_counter AS SELECT seq FROM sqlite_sequence WHERE name = 'routing_lists';
                        DROP TABLE routing_lists;
                        ALTER TABLE routing_lists_free RENAME TO routing_lists;
                        DELETE FROM sqlite_sequence WHERE name = 'routing_lists';
                        INSERT INTO sqlite_sequence (name, seq)
                            SELECT 'routing_lists', MAX(COALESCE((SELECT seq FROM routing_lists_counter), 0), COALESCE((SELECT MAX(id) FROM routing_lists), 0));
                        DROP TABLE routing_lists_counter;
                        """;
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
        catch (SqliteException)
        {
            // A rebuild that fails rolls back: the table stays as it was, with its lists and the unique name.
        }
        finally
        {
            await ExecuteAsync(connection, $"PRAGMA foreign_keys = {(keys is long on && on != 0 ? "ON" : "OFF")};", ct).ConfigureAwait(false);
        }
    }

    // The name of a routing list carries a unique index: the table predates names that repeat.
    private static async Task<bool> HasUniqueNameAsync(SqliteConnection connection, CancellationToken ct)
    {
        return await ScalarAsync(
            connection,
            "SELECT 1 FROM pragma_index_list('routing_lists') l JOIN pragma_index_info(l.name) i WHERE l.\"unique\" = 1 AND i.name = 'name';",
            ct).ConfigureAwait(false) is not null;
    }

    private static async Task<object?> ScalarAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<bool> TableExistsAsync(SqliteConnection connection, string table, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "SELECT 1 FROM sqlite_master WHERE type = 'table' AND name = $name;";
            command.Parameters.AddWithValue("$name", table);
            return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
        }
    }

    // Table names, plus "table.column" for every column of each.
    private static async Task<HashSet<string>> ReadSchemaAsync(SqliteConnection connection, CancellationToken ct)
    {
        var schema = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText =
                """
                SELECT m.name, p.name
                FROM sqlite_master m
                JOIN pragma_table_info(m.name) p
                WHERE m.type = 'table';
                """;
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var table = reader.GetString(0);
                    schema.Add(table);
                    schema.Add($"{table}.{reader.GetString(1)}");
                }
            }
        }

        return schema;
    }

    private static async Task AddColumnAsync(
        SqliteConnection connection,
        HashSet<string> schema,
        string table,
        string column,
        string definition,
        CancellationToken ct)
    {
        if (!schema.Contains(table) || !schema.Add($"{table}.{column}"))
        {
            return;
        }

        await ExecuteAsync(connection, $"ALTER TABLE {table} ADD COLUMN {column} {definition};", ct).ConfigureAwait(false);
    }

    private static async Task ExecuteAsync(SqliteConnection connection, string sql, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = sql;
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task<long> ReadUserVersionAsync(SqliteConnection connection, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "PRAGMA user_version;";
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is long version ? version : 0;
        }
    }

    private static async Task SetUserVersionAsync(SqliteConnection connection, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = $"PRAGMA user_version = {SchemaVersion};";
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task DropAllTablesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var tables = new List<string>();
        var select = connection.CreateCommand();
        await using (select.ConfigureAwait(false))
        {
            // local_prefs is owned by the UI/installer (LocalKeyValueStore), not this versioned schema; keep it
            // across a schema reset so UI/installer preferences survive.
            select.CommandText = "SELECT name FROM sqlite_master WHERE type = 'table' AND name NOT LIKE 'sqlite_%' AND name <> 'local_prefs';";
            var reader = await select.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    tables.Add(reader.GetString(0));
                }
            }
        }

        foreach (var table in tables)
        {
            var drop = connection.CreateCommand();
            await using (drop.ConfigureAwait(false))
            {
                drop.CommandText = $"DROP TABLE IF EXISTS \"{table}\";";
                await drop.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task SaveTunnelGeoAsync(TunnelGeo geo, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO tunnel_geo (name, geo_split, rules_json, routes_json, domains_json, updated_at)
                    VALUES ($name, $split, $rules, $routes, $domains, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        geo_split    = excluded.geo_split,
                        rules_json   = excluded.rules_json,
                        routes_json  = excluded.routes_json,
                        domains_json = excluded.domains_json,
                        updated_at   = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", geo.Name);
                command.Parameters.AddWithValue("$split", geo.GeoSplit ? 1 : 0);
                command.Parameters.AddWithValue("$rules", JsonSerializer.Serialize(geo.Rules));
                command.Parameters.AddWithValue("$routes", JsonSerializer.Serialize(geo.Routes));
                command.Parameters.AddWithValue("$domains", JsonSerializer.Serialize(geo.Domains));
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<TunnelGeo?> GetTunnelGeoAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT geo_split, rules_json, routes_json, domains_json
                    FROM tunnel_geo
                    WHERE name = $name;
                    """;
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    var rules = JsonSerializer.Deserialize<List<GeoRule>>(reader.GetString(1)) ?? [];
                    var routes = JsonSerializer.Deserialize<List<string>>(reader.GetString(2)) ?? [];
                    var domains = JsonSerializer.Deserialize<List<GeoDomain>>(reader.GetString(3)) ?? [];
                    return new TunnelGeo(name, reader.GetInt32(0) != 0, rules, routes, domains, ExtractApps(rules, RouteRole.Proxy));
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task<TunnelGeo?> GetActiveTunnelGeoAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT projected, geo_split, rules_json, routes_json, domains_json,
                           proj_split, proj_routes_json, proj_domains_json, proj_apps_json,
                           proj_direct_routes_json, proj_direct_domains_json,
                           proj_block_routes_json, proj_block_domains_json
                    FROM tunnel_geo
                    WHERE name = $name;
                    """;
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    // A live projection wins; otherwise the config's own split. Projections carry no rules.
                    if (reader.GetInt32(0) != 0)
                    {
                        var projRoutes = JsonSerializer.Deserialize<List<string>>(reader.GetString(6)) ?? [];
                        var projDomains = JsonSerializer.Deserialize<List<GeoDomain>>(reader.GetString(7)) ?? [];
                        var projApps = JsonSerializer.Deserialize<List<string>>(reader.GetString(8)) ?? [];
                        var projDirectRoutes = JsonSerializer.Deserialize<List<string>>(reader.GetString(9)) ?? [];
                        var projDirectDomains = JsonSerializer.Deserialize<List<GeoDomain>>(reader.GetString(10)) ?? [];
                        var projBlockRoutes = JsonSerializer.Deserialize<List<string>>(reader.GetString(11)) ?? [];
                        var projBlockDomains = JsonSerializer.Deserialize<List<GeoDomain>>(reader.GetString(12)) ?? [];
                        return new TunnelGeo(name, reader.GetInt32(5) != 0, [], projRoutes, projDomains, projApps,
                            projDirectRoutes, projDirectDomains, projBlockRoutes, projBlockDomains);
                    }

                    var rules = JsonSerializer.Deserialize<List<GeoRule>>(reader.GetString(2)) ?? [];
                    var routes = JsonSerializer.Deserialize<List<string>>(reader.GetString(3)) ?? [];
                    var domains = JsonSerializer.Deserialize<List<GeoDomain>>(reader.GetString(4)) ?? [];
                    return new TunnelGeo(name, reader.GetInt32(1) != 0, rules, routes, domains, ExtractApps(rules, RouteRole.Proxy));
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task SaveTunnelProjectionAsync(string name, bool split, IReadOnlyList<string> routes, IReadOnlyList<GeoDomain> domains, IReadOnlyList<string> apps, IReadOnlyList<string> directRoutes, IReadOnlyList<GeoDomain> directDomains, IReadOnlyList<string> blockRoutes, IReadOnlyList<GeoDomain> blockDomains, long? routingListId, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Insert keeps user columns at defaults; conflict path preserves the config's own split.
                command.CommandText =
                    """
                    INSERT INTO tunnel_geo (name, geo_split, rules_json, routes_json, domains_json, projected, proj_split, proj_routes_json, proj_domains_json, proj_apps_json, proj_direct_routes_json, proj_direct_domains_json, proj_block_routes_json, proj_block_domains_json, proj_routing_list_id, updated_at)
                    VALUES ($name, 0, '[]', '[]', '[]', 1, $split, $routes, $domains, $apps, $directRoutes, $directDomains, $blockRoutes, $blockDomains, $list, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        projected                = 1,
                        proj_split               = excluded.proj_split,
                        proj_routes_json         = excluded.proj_routes_json,
                        proj_domains_json        = excluded.proj_domains_json,
                        proj_apps_json           = excluded.proj_apps_json,
                        proj_direct_routes_json  = excluded.proj_direct_routes_json,
                        proj_direct_domains_json = excluded.proj_direct_domains_json,
                        proj_block_routes_json   = excluded.proj_block_routes_json,
                        proj_block_domains_json  = excluded.proj_block_domains_json,
                        proj_routing_list_id     = excluded.proj_routing_list_id,
                        updated_at               = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", name);
                command.Parameters.AddWithValue("$split", split ? 1 : 0);
                command.Parameters.AddWithValue("$routes", JsonSerializer.Serialize(routes));
                command.Parameters.AddWithValue("$domains", JsonSerializer.Serialize(domains));
                command.Parameters.AddWithValue("$apps", JsonSerializer.Serialize(apps));
                command.Parameters.AddWithValue("$directRoutes", JsonSerializer.Serialize(directRoutes));
                command.Parameters.AddWithValue("$directDomains", JsonSerializer.Serialize(directDomains));
                command.Parameters.AddWithValue("$blockRoutes", JsonSerializer.Serialize(blockRoutes));
                command.Parameters.AddWithValue("$blockDomains", JsonSerializer.Serialize(blockDomains));
                command.Parameters.AddWithValue("$list", (object?)routingListId ?? DBNull.Value);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task ClearTunnelProjectionAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Drop the projection; config reverts to its own split. No-op when no row.
                command.CommandText =
                    """
                    UPDATE tunnel_geo
                    SET projected                = 0,
                        proj_split               = 0,
                        proj_routes_json         = '[]',
                        proj_domains_json        = '[]',
                        proj_apps_json           = '[]',
                        proj_direct_routes_json  = '[]',
                        proj_direct_domains_json = '[]',
                        proj_block_routes_json   = '[]',
                        proj_block_domains_json  = '[]',
                        proj_routing_list_id     = NULL,
                        updated_at               = $updated
                    WHERE name = $name;
                    """;
                command.Parameters.AddWithValue("$name", name);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<long?> GetActiveRoutingListIdAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Only a live projection names a routing list; null = full-tunnel / no-list.
                command.CommandText = "SELECT proj_routing_list_id FROM tunnel_geo WHERE name = $name AND projected = 1;";
                command.Parameters.AddWithValue("$name", name);

                var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListTunnelGeoNamesAsync(CancellationToken ct = default)
    {
        var names = new List<string>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT name FROM tunnel_geo ORDER BY name;";

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        names.Add(reader.GetString(0));
                    }
                }
            }
        }

        return names;
    }

    /// <inheritdoc/>
    public async Task RemoveTunnelGeoAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM tunnel_geo WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<ConfigTransport?> GetConfigTransportAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT use_ws, mtu, use_ipv6, mtu_mode, use_router, allow_inbound, inbound_network, use_routing, ws_host, ws_port, allow_signal, hold_traffic, services_port, ipv6_mode, client_choices, xray_tun FROM config_transport WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    var storedTun = reader.GetString(15);
                    var tun = storedTun.Length == 0 ? null : XrayTunOptions.Read(storedTun);
                    return new ConfigTransport(name, reader.GetInt32(0) != 0, reader.GetInt32(1), reader.GetInt32(2) != 0, MtuModes.From(reader.GetInt32(3)), reader.GetInt32(4) != 0, reader.GetInt32(5) != 0, reader.GetInt32(6) != 0, reader.GetInt32(7) != 0, reader.GetString(8), reader.GetInt32(9), reader.GetInt32(10) != 0, reader.GetInt32(11) != 0) { Choices = (ProfileChoice)reader.GetInt32(14), ServicesPort = reader.GetInt32(12), Ipv6Mode = reader.IsDBNull(13) ? LegacyIpv6Mode : Enum.IsDefined((Ipv6Mode)reader.GetInt32(13)) ? (Ipv6Mode)reader.GetInt32(13) : Ipv6Mode.Off, XrayTun = tun };
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task SetConfigTransportAsync(ConfigTransport transport, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO config_transport (name, use_ws, ws_host, ws_port, mtu, use_ipv6, mtu_mode, use_router, allow_inbound, inbound_network, use_routing, allow_signal, hold_traffic, services_port, ipv6_mode, client_choices, xray_tun, updated_at)
                    VALUES ($name, $use, $host, $port, $mtu, $v6, $mode, $router, $inbound, $network, $routing, $signal, $hold, $services, $ipv6mode, $choices, $xrayTun, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        use_ws     = excluded.use_ws,
                        ws_host    = excluded.ws_host,
                        ws_port    = excluded.ws_port,
                        mtu        = excluded.mtu,
                        use_ipv6   = excluded.use_ipv6,
                        mtu_mode   = excluded.mtu_mode,
                        use_router = excluded.use_router,
                        allow_inbound = excluded.allow_inbound,
                        inbound_network = excluded.inbound_network,
                        use_routing = excluded.use_routing,
                        allow_signal = excluded.allow_signal,
                        hold_traffic = excluded.hold_traffic,
                        services_port = excluded.services_port,
                        ipv6_mode = excluded.ipv6_mode,
                        client_choices = excluded.client_choices,
                        xray_tun = excluded.xray_tun,
                        updated_at = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", transport.Name);
                command.Parameters.AddWithValue("$use", transport.UseWebSocket ? 1 : 0);
                command.Parameters.AddWithValue("$host", transport.WebSocketHost);
                command.Parameters.AddWithValue("$port", transport.WebSocketPort);
                command.Parameters.AddWithValue("$mtu", Math.Max(transport.Mtu, 0));
                command.Parameters.AddWithValue("$v6", transport.UseIpv6 ? 1 : 0);
                command.Parameters.AddWithValue("$mode", (int)transport.MtuMode);
                command.Parameters.AddWithValue("$router", transport.UseRouter ? 1 : 0);
                command.Parameters.AddWithValue("$inbound", transport.AllowInbound ? 1 : 0);
                command.Parameters.AddWithValue("$network", transport.InboundNetwork ? 1 : 0);
                command.Parameters.AddWithValue("$routing", transport.UseRouting ? 1 : 0);
                command.Parameters.AddWithValue("$signal", transport.AllowSignal ? 1 : 0);
                command.Parameters.AddWithValue("$hold", transport.HoldTraffic ? 1 : 0);
                command.Parameters.AddWithValue("$services", transport.ServicesPort);
                var choices = (int)transport.Choices;
                command.Parameters.AddWithValue("$choices", choices);
                var xrayTun = transport.XrayTun?.Write() ?? string.Empty;
                command.Parameters.AddWithValue("$xrayTun", xrayTun);
                command.Parameters.AddWithValue("$ipv6mode", (transport.Ipv6Mode ?? LegacyIpv6Mode) is { } ipv6Mode ? (object)(int)ipv6Mode : DBNull.Value);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RemoveConfigTransportAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM config_transport WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<ConfigDns?> GetConfigDnsAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT servers, vpn_mode, vpn_servers FROM config_dns WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    return new ConfigDns(name, reader.GetString(0), (VpnDnsMode)reader.GetInt32(1), reader.GetString(2));
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task SetConfigDnsAsync(ConfigDns dns, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO config_dns (name, servers, vpn_mode, vpn_servers, updated_at)
                    VALUES ($name, $servers, $vpnMode, $vpnServers, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        servers     = excluded.servers,
                        vpn_mode    = excluded.vpn_mode,
                        vpn_servers = excluded.vpn_servers,
                        updated_at  = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", dns.Name);
                command.Parameters.AddWithValue("$servers", dns.Servers);
                command.Parameters.AddWithValue("$vpnMode", (int)dns.VpnMode);
                command.Parameters.AddWithValue("$vpnServers", dns.VpnServers);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RemoveConfigDnsAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM config_dns WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<ConfigExclusions?> GetConfigExclusionsAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT exclusions FROM config_exclusions WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    return new ConfigExclusions(name, reader.GetString(0));
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task SetConfigExclusionsAsync(ConfigExclusions exclusions, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO config_exclusions (name, exclusions, updated_at)
                    VALUES ($name, $exclusions, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        exclusions = excluded.exclusions,
                        updated_at = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", exclusions.Name);
                command.Parameters.AddWithValue("$exclusions", exclusions.Exclusions);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RemoveConfigExclusionsAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM config_exclusions WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task SaveGeoSourceAsync(GeoSource source, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO geo_sources (name, kind, url, position, updated_at, default_key, pin, expected_sha256)
                    VALUES ($name, $kind, $url, $position, $updated, $default, $pin, $expected)
                    ON CONFLICT(name) DO UPDATE SET
                        kind        = excluded.kind,
                        url         = excluded.url,
                        position    = excluded.position,
                        updated_at  = excluded.updated_at,
                        default_key = excluded.default_key,
                        pin         = excluded.pin,
                        expected_sha256 = excluded.expected_sha256;
                    """;
                command.Parameters.AddWithValue("$name", source.Name);
                command.Parameters.AddWithValue("$kind", source.Kind);
                command.Parameters.AddWithValue("$url", source.Url);
                command.Parameters.AddWithValue("$position", source.Position);
                command.Parameters.AddWithValue("$default", source.DefaultKey);
                command.Parameters.AddWithValue("$pin", source.Pin);
                command.Parameters.AddWithValue("$expected", source.ExpectedSha256);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<GeoSource>> ListGeoSourcesAsync(CancellationToken ct = default)
    {
        var sources = new List<GeoSource>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT name, kind, url, position, default_key, pin, expected_sha256 FROM geo_sources ORDER BY position, id;";

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        sources.Add(new GeoSource(reader.GetString(0), reader.GetString(1), reader.GetString(2), reader.GetInt32(3), reader.GetString(4), reader.GetString(5), reader.GetString(6)));
                    }
                }
            }
        }

        return sources;
    }

    /// <inheritdoc/>
    public async Task RemoveGeoSourceAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM geo_sources WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<Subscription>> ListSubscriptionsAsync(CancellationToken ct = default)
    {
        var subscriptions = new List<Subscription>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT name, url, title, interval_hours, upload, download, total, expires_at, checked_at, last_error,
                           revision, offered, pin, from_hello, fault, fault_detail, linked_applied_at
                    FROM subscriptions
                    ORDER BY name;
                    """;

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        subscriptions.Add(new Subscription(
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetInt32(3),
                            reader.GetInt64(4),
                            reader.GetInt64(5),
                            reader.GetInt64(6),
                            ReadMoment(reader.GetString(7)),
                            ReadMoment(reader.GetString(8)),
                            reader.GetString(9),
                            reader.GetString(10),
                            reader.GetString(11),
                            reader.GetString(12),
                            reader.GetInt64(13) != 0,
                            reader.GetString(14),
                            reader.GetString(15),
                            ReadMoment(reader.GetString(16))));
                    }
                }
            }
        }

        return subscriptions;
    }

    /// <inheritdoc/>
    public async Task SaveSubscriptionAsync(Subscription subscription, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO subscriptions (name, url, title, interval_hours, upload, download, total, expires_at, checked_at, last_error, revision, offered, pin, from_hello, fault, fault_detail, linked_applied_at, created_at, updated_at)
                    VALUES ($name, $url, $title, $interval, $upload, $download, $total, $expires, $checked, $error, $revision, $offered, $pin, $hello, $fault, $faultDetail, $applied, $updated, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        url            = excluded.url,
                        title          = excluded.title,
                        interval_hours = excluded.interval_hours,
                        upload         = excluded.upload,
                        download       = excluded.download,
                        total          = excluded.total,
                        expires_at     = excluded.expires_at,
                        checked_at     = excluded.checked_at,
                        last_error     = excluded.last_error,
                        revision       = excluded.revision,
                        offered        = excluded.offered,
                        pin            = excluded.pin,
                        from_hello     = excluded.from_hello,
                        fault          = excluded.fault,
                        fault_detail   = excluded.fault_detail,
                        linked_applied_at = excluded.linked_applied_at,
                        updated_at     = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", subscription.Name);
                command.Parameters.AddWithValue("$url", subscription.Url);
                command.Parameters.AddWithValue("$title", subscription.Title);
                command.Parameters.AddWithValue("$interval", subscription.IntervalHours);
                command.Parameters.AddWithValue("$upload", subscription.Upload);
                command.Parameters.AddWithValue("$download", subscription.Download);
                command.Parameters.AddWithValue("$total", subscription.Total);
                command.Parameters.AddWithValue("$expires", WriteMoment(subscription.Expires));
                var applied = WriteMoment(subscription.LinkedAppliedAt);
                command.Parameters.AddWithValue("$applied", applied);
                command.Parameters.AddWithValue("$checked", WriteMoment(subscription.CheckedAt));
                command.Parameters.AddWithValue("$error", subscription.LastError);
                command.Parameters.AddWithValue("$revision", subscription.Revision);
                command.Parameters.AddWithValue("$offered", subscription.Offered);
                command.Parameters.AddWithValue("$pin", subscription.Pin);
                command.Parameters.AddWithValue("$hello", subscription.FromHello ? 1 : 0);
                command.Parameters.AddWithValue("$fault", subscription.Fault);
                command.Parameters.AddWithValue("$faultDetail", subscription.FaultDetail);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
    }

    /// <inheritdoc/>
    public async Task RemoveSubscriptionAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Внешние ключи в базе выключены, поэтому принадлежность снимается своим запросом.
                command.CommandText =
                    """
                    DELETE FROM subscription_configs WHERE subscription = $name;
                    DELETE FROM subscriptions WHERE name = $name;
                    """;
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<SubscriptionMember>> ListSubscriptionMembersAsync(string? subscription = null, CancellationToken ct = default)
    {
        var members = new List<SubscriptionMember>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = subscription is null
                    ? "SELECT subscription, remark, config_name, present FROM subscription_configs ORDER BY subscription, remark;"
                    : "SELECT subscription, remark, config_name, present FROM subscription_configs WHERE subscription = $name ORDER BY remark;";
                if (subscription is not null)
                {
                    command.Parameters.AddWithValue("$name", subscription);
                }

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        members.Add(new SubscriptionMember(
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.GetString(2),
                            reader.GetInt32(3) != 0));
                    }
                }
            }
        }

        return members;
    }

    /// <inheritdoc/>
    public async Task SaveSubscriptionMemberAsync(SubscriptionMember member, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO subscription_configs (subscription, remark, config_name, present, updated_at)
                    VALUES ($subscription, $remark, $config, $present, $updated)
                    ON CONFLICT(subscription, remark) DO UPDATE SET
                        config_name = excluded.config_name,
                        present     = excluded.present,
                        updated_at  = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$subscription", member.Subscription);
                command.Parameters.AddWithValue("$remark", member.Remark);
                command.Parameters.AddWithValue("$config", member.ConfigName);
                command.Parameters.AddWithValue("$present", member.Present ? 1 : 0);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
    }

    /// <inheritdoc/>
    public async Task RemoveSubscriptionMemberAsync(string subscription, string remark, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM subscription_configs WHERE subscription = $subscription AND remark = $remark;";
                command.Parameters.AddWithValue("$subscription", subscription);
                command.Parameters.AddWithValue("$remark", remark);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
    }

    /// <inheritdoc/>
    public async Task RenameSubscriptionMemberAsync(string configName, string newConfigName, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "UPDATE subscription_configs SET config_name = $new, updated_at = $updated WHERE config_name = $old;";
                command.Parameters.AddWithValue("$new", newConfigName);
                command.Parameters.AddWithValue("$old", configName);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
    }

    /// <inheritdoc/>
    public Task SaveDomainResolutionAsync(
        string tunnel,
        DomainResolution resolution,
        long listId,
        CancellationToken ct = default)
    {
        var time = resolution.ResolvedAt ?? DateTimeOffset.UtcNow;
        var addresses = resolution.Ips.Select(ip => (ip, time)).ToArray();
        return SaveRoutingAnswersAsync(tunnel, resolution.Domain, addresses, listId, ct);
    }

    /// <inheritdoc />
    public async Task SaveRoutingAnswersAsync(
        string tunnel,
        string domain,
        IReadOnlyList<(string Ip, DateTimeOffset ResolvedAt)> addresses,
        long listId,
        CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var delete = connection.CreateCommand();
                await using (delete.ConfigureAwait(false))
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM domain_ips WHERE tunnel = $tunnel AND domain = $domain;";
                    delete.Parameters.AddWithValue("$tunnel", tunnel);
                    delete.Parameters.AddWithValue("$domain", domain);
                    await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                foreach (var (ip, resolvedAt) in addresses)
                {
                    var utc = resolvedAt.ToUniversalTime();
                    var timestamp = utc.ToString("O", CultureInfo.InvariantCulture);
                    var insert = connection.CreateCommand();
                    await using (insert.ConfigureAwait(false))
                    {
                        insert.Transaction = transaction;
                        insert.CommandText =
                            """
                            INSERT INTO domain_ips (tunnel, list_id, domain, ip, updated_at)
                            VALUES ($tunnel, $list, $domain, $ip, $updated);
                            """;
                        insert.Parameters.AddWithValue("$tunnel", tunnel);
                        insert.Parameters.AddWithValue("$list", listId);
                        insert.Parameters.AddWithValue("$domain", domain);
                        insert.Parameters.AddWithValue("$ip", ip);
                        insert.Parameters.AddWithValue("$updated", timestamp);
                        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task SaveRememberedRoutesAsync(string tunnel, IReadOnlyList<RememberedRoute> routes, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var delete = connection.CreateCommand();
                await using (delete.ConfigureAwait(false))
                {
                    delete.Transaction = transaction;
                    delete.CommandText = "DELETE FROM route_memory WHERE tunnel = $tunnel;";
                    delete.Parameters.AddWithValue("$tunnel", tunnel);
                    await delete.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var insert = connection.CreateCommand();
                await using (insert.ConfigureAwait(false))
                {
                    insert.Transaction = transaction;
                    insert.CommandText =
                        """
                        INSERT OR REPLACE INTO route_memory (tunnel, address, verdict, by_name, by_app, seen_at)
                        VALUES ($tunnel, $address, $verdict, $name, $app, $seen);
                        """;
                    insert.Parameters.AddWithValue("$tunnel", tunnel);
                    var address = insert.Parameters.Add("$address", SqliteType.Text);
                    var verdict = insert.Parameters.Add("$verdict", SqliteType.Text);
                    var byName = insert.Parameters.Add("$name", SqliteType.Integer);
                    var byApp = insert.Parameters.Add("$app", SqliteType.Integer);
                    var seen = insert.Parameters.Add("$seen", SqliteType.Text);
                    foreach (var route in routes)
                    {
                        address.Value = route.Address;
                        verdict.Value = route.Verdict;
                        byName.Value = route.ByName ? 1 : 0;
                        byApp.Value = route.ByApp ? 1 : 0;
                        seen.Value = route.SeenAt.ToString("O", CultureInfo.InvariantCulture);
                        await insert.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RememberedRoute>> ListRememberedRoutesAsync(string tunnel, CancellationToken ct = default)
    {
        var routes = new List<RememberedRoute>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT address, verdict, by_name, by_app, seen_at FROM route_memory WHERE tunnel = $tunnel ORDER BY seen_at DESC;";
                command.Parameters.AddWithValue("$tunnel", tunnel);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        routes.Add(new RememberedRoute(
                            reader.GetString(0),
                            reader.GetString(1),
                            reader.GetInt32(2) != 0,
                            reader.GetInt32(3) != 0,
                            ReadMoment(reader.GetString(4)) ?? DateTimeOffset.UtcNow));
                    }
                }
            }
        }

        return routes;
    }

    /// <inheritdoc/>
    public async Task RemoveRememberedRoutesAsync(string tunnel, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM route_memory WHERE tunnel = $tunnel;";
                command.Parameters.AddWithValue("$tunnel", tunnel);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public Task<IReadOnlyList<DomainResolution>> ListDomainResolutionsAsync(string tunnel, CancellationToken ct = default)
    {
        return ReadDomainResolutionsAsync(tunnel, null, ct);
    }

    /// <inheritdoc />
    public Task<IReadOnlyList<DomainResolution>> ListRoutingAnswersAsync(
        string tunnel,
        long listId,
        CancellationToken ct = default)
    {
        return ReadDomainResolutionsAsync(tunnel, listId, ct);
    }

    private async Task<IReadOnlyList<DomainResolution>> ReadDomainResolutionsAsync(
        string tunnel,
        long? listId,
        CancellationToken ct)
    {
        var resolutions = new List<DomainResolution>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // DISTINCT (domain, ip) across list ids: one /32 per domain even if several lists cache it.
                command.CommandText = """
                    SELECT domain, ip, MAX(updated_at) FROM domain_ips
                    WHERE tunnel = $tunnel AND ($list IS NULL OR list_id = $list)
                    GROUP BY domain, ip
                    ORDER BY domain,
                             CASE WHEN $list IS NOT NULL THEN instr(ip, ':') > 0 END,
                             CASE WHEN $list IS NOT NULL THEN MAX(updated_at) END, ip;
                    """;
                var filter = (object?)listId ?? DBNull.Value;
                command.Parameters.AddWithValue("$list", filter);
                command.Parameters.AddWithValue("$tunnel", tunnel);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    var currentDomain = default(string);
                    var currentIps = new List<string>();
                    var currentResolvedAt = default(DateTimeOffset?);
                    var currentIpv6 = false;
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var domain = reader.GetString(0);
                        var ip = reader.GetString(1);
                        var timestamp = reader.GetString(2);
                        var resolvedAt = DateTimeOffset.Parse(timestamp, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                        var ipv6 = ip.Contains(':');
                        var separate = listId.HasValue && (ipv6 != currentIpv6 || resolvedAt != currentResolvedAt);
                        if (domain != currentDomain || separate)
                        {
                            if (currentDomain is not null)
                            {
                                var answer = new DomainResolution(currentDomain, currentIps, currentResolvedAt);
                                resolutions.Add(answer);
                            }

                            currentDomain = domain;
                            currentIps = [];
                            currentResolvedAt = resolvedAt;
                            currentIpv6 = ipv6;
                        }

                        currentIps.Add(ip);
                        if (resolvedAt > currentResolvedAt)
                        {
                            currentResolvedAt = resolvedAt;
                        }
                    }

                    if (currentDomain is not null)
                    {
                        var answer = new DomainResolution(currentDomain, currentIps, currentResolvedAt);
                        resolutions.Add(answer);
                    }
                }
            }
        }

        return resolutions;
    }

    /// <inheritdoc/>
    public async Task RemoveDomainResolutionsAsync(string tunnel, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM domain_ips WHERE tunnel = $tunnel;";
                command.Parameters.AddWithValue("$tunnel", tunnel);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task DeleteDomainResolutionAsync(string tunnel, string domain, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM domain_ips WHERE tunnel = $tunnel AND domain = $domain;";
                command.Parameters.AddWithValue("$tunnel", tunnel);
                command.Parameters.AddWithValue("$domain", domain);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<DomainResolution?> GetDomainResolutionAsync(string tunnel, string domain, CancellationToken ct = default)
    {
        var ips = new List<string>();
        DateTimeOffset? resolvedAt = null;

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Point lookup served by the (tunnel, domain) prefix of the UNIQUE(tunnel, domain, ip) index.
                command.CommandText = "SELECT ip, updated_at FROM domain_ips WHERE tunnel = $tunnel AND domain = $domain;";
                command.Parameters.AddWithValue("$tunnel", tunnel);
                command.Parameters.AddWithValue("$domain", domain);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        ips.Add(reader.GetString(0));
                        // Resolved-at is the freshest write across the domain's IP rows.
                        var rowResolvedAt = DateTimeOffset.Parse(reader.GetString(1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
                        if (resolvedAt is null || rowResolvedAt > resolvedAt)
                        {
                            resolvedAt = rowResolvedAt;
                        }
                    }
                }
            }
        }

        return ips.Count > 0 ? new DomainResolution(domain, ips, resolvedAt) : null;
    }

    /// <inheritdoc/>
    public async Task SaveGeoFileAsync(GeoFileMetadata metadata, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO geo_files (name, source_url, updated_at, sha256, category_count, etag, last_modified)
                    VALUES ($name, $url, $updated, $sha, $count, $etag, $lastmod)
                    ON CONFLICT(name) DO UPDATE SET
                        source_url     = excluded.source_url,
                        updated_at     = excluded.updated_at,
                        sha256         = excluded.sha256,
                        category_count = excluded.category_count,
                        etag           = excluded.etag,
                        last_modified  = excluded.last_modified,
                        update_available = 0;
                    """;
                command.Parameters.AddWithValue("$name", metadata.Name);
                command.Parameters.AddWithValue("$url", metadata.SourceUrl);
                command.Parameters.AddWithValue("$updated", metadata.UpdatedAt.ToString("O", CultureInfo.InvariantCulture));
                command.Parameters.AddWithValue("$sha", metadata.Sha256);
                command.Parameters.AddWithValue("$count", metadata.CategoryCount);
                command.Parameters.AddWithValue("$etag", metadata.ETag);
                command.Parameters.AddWithValue("$lastmod", metadata.LastModified);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<GeoFileMetadata?> GetGeoFileAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT source_url, updated_at, sha256, category_count, etag, last_modified, update_available
                    FROM geo_files
                    WHERE name = $name;
                    """;
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    return ReadGeoFile(name, reader);
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<GeoFileMetadata>> ListGeoFilesAsync(CancellationToken ct = default)
    {
        var files = new List<GeoFileMetadata>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT name, source_url, updated_at, sha256, category_count, etag, last_modified, update_available
                    FROM geo_files
                    ORDER BY name;
                    """;

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        files.Add(ReadGeoFile(reader.GetString(0), reader, 1));
                    }
                }
            }
        }

        return files;
    }

    /// <inheritdoc/>
    public async Task SetGeoUpdateAvailableAsync(string name, bool available, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "UPDATE geo_files SET update_available = $available WHERE name = $name;";
                command.Parameters.AddWithValue("$available", available ? 1 : 0);
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<string?> GetSettingAsync(string key, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT value FROM settings WHERE key = $key;";
                command.Parameters.AddWithValue("$key", key);

                var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result as string;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyDictionary<string, string>> GetSettingsAsync(CancellationToken ct = default)
    {
        var map = new Dictionary<string, string>(StringComparer.Ordinal);

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT key, value FROM settings;";

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        map[reader.GetString(0)] = reader.GetString(1);
                    }
                }
            }
        }

        return map;
    }

    /// <inheritdoc/>
    public async Task SetSettingAsync(string key, string value, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO settings (key, value, updated_at)
                    VALUES ($key, $value, $updated)
                    ON CONFLICT(key) DO UPDATE SET
                        value      = excluded.value,
                        updated_at = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$key", key);
                command.Parameters.AddWithValue("$value", value);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task ClearServerCacheAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var command = lease.Connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM settings WHERE key IN ($offer, $address);";
                command.Parameters.AddWithValue("$offer", ServerOfferStore.Key(name));
                command.Parameters.AddWithValue("$address", ServerOfferStore.EndpointKey(name));
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<bool> ConfigExistsAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT 1 FROM configs WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) is not null;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<string?> GetConfigTextAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT text FROM configs WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                return await command.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<string>> ListConfigNamesAsync(CancellationToken ct = default)
    {
        var names = new List<string>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT name FROM configs ORDER BY sort_order, name;";

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        names.Add(reader.GetString(0));
                    }
                }
            }
        }

        return names;
    }

    /// <inheritdoc/>
    public async Task SetConfigOrderAsync(IReadOnlyList<string> names, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                for (var i = 0; i < names.Count; i++)
                {
                    var update = connection.CreateCommand();
                    await using (update.ConfigureAwait(false))
                    {
                        update.Transaction = transaction;
                        update.CommandText = "UPDATE configs SET sort_order = $order WHERE name = $name;";
                        update.Parameters.AddWithValue("$order", i + 1);
                        update.Parameters.AddWithValue("$name", names[i]);
                        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task SaveConfigAsync(string name, string text, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // A new config lands after the ones already listed; an overwrite keeps its place.
                command.CommandText =
                    """
                    INSERT INTO configs (name, text, created_at, updated_at, sort_order)
                    VALUES ($name, $text, $now, $now, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM configs))
                    ON CONFLICT(name) DO UPDATE SET
                        text       = excluded.text,
                        updated_at = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", name);
                command.Parameters.AddWithValue("$text", text);
                command.Parameters.AddWithValue("$now", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RenameConfigAsync(string oldName, string newName, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "UPDATE configs SET name = $new, updated_at = $now WHERE name = $old;";
                command.Parameters.AddWithValue("$new", newName);
                command.Parameters.AddWithValue("$old", oldName);
                command.Parameters.AddWithValue("$now", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RemoveConfigAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM configs WHERE name = $name; DELETE FROM settings WHERE key = $routing;";
                command.Parameters.AddWithValue("$name", name);
                command.Parameters.AddWithValue("$routing", ConfigRouting.SelectionKey(name));
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task SaveTunnelStateAsync(TunnelState state, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO tunnel_state (name, status, updated_at)
                    VALUES ($name, $status, $updated)
                    ON CONFLICT(name) DO UPDATE SET
                        status     = excluded.status,
                        updated_at = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$name", state.Name);
                command.Parameters.AddWithValue("$status", state.Status);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<TunnelState?> GetTunnelStateAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT status, updated_at
                    FROM tunnel_state
                    WHERE name = $name;
                    """;
                command.Parameters.AddWithValue("$name", name);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    return ReadTunnelState(name, reader);
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<TunnelState>> ListTunnelStatesAsync(CancellationToken ct = default)
    {
        var states = new List<TunnelState>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT name, status, updated_at
                    FROM tunnel_state
                    ORDER BY name;
                    """;

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        states.Add(ReadTunnelState(reader.GetString(0), reader, 1));
                    }
                }
            }
        }

        return states;
    }

    /// <inheritdoc/>
    public async Task RemoveTunnelStateAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM tunnel_state WHERE name = $name;";
                command.Parameters.AddWithValue("$name", name);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task BackupToAsync(string destinationPath, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var source = lease.Connection;

            var checkpoint = source.CreateCommand();
            await using (checkpoint.ConfigureAwait(false))
            {
                checkpoint.CommandText = "PRAGMA wal_checkpoint(TRUNCATE);";
                await checkpoint.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            var destinationConnectionString = new SqliteConnectionStringBuilder
            {
                DataSource = destinationPath,
                Pooling = false,
            }.ToString();
            var destination = new SqliteConnection(destinationConnectionString);
            await using (destination.ConfigureAwait(false))
            {
                await destination.OpenAsync(ct).ConfigureAwait(false);
                source.BackupDatabase(destination);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IAsyncDisposable> SuspendAsync(CancellationToken ct = default)
    {
        var suspension = await _gate.SuspendAsync(ct).ConfigureAwait(false);
        ClearPoolCore();
        return suspension;
    }

    /// <summary>
    /// Waits for the database work in flight and drops the pooled connections.
    /// </summary>
    public void ClearPool()
    {
        using (_gate.Suspend())
        {
            ClearPoolCore();
        }
    }

    // Drops the pooled connections to this database.
    private void ClearPoolCore()
    {
        using var connection = new SqliteConnection(_connectionString);
        SqliteConnection.ClearPool(connection);
    }

    // Opens a connection under a work slot held until the lease is disposed.
    private async Task<ConnectionLease> LeaseAsync(CancellationToken ct)
    {
        await _gate.EnterAsync(ct).ConfigureAwait(false);
        var connection = new SqliteConnection(_connectionString);
        try
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await connection.DisposeAsync().ConfigureAwait(false);
            _gate.Leave();
            throw;
        }

        return new ConnectionLease(_gate, connection);
    }

    /// <inheritdoc/>
    public async Task<long> SaveRoutingListAsync(RoutingList list, CancellationToken ct = default)
    {
        var timestamp = Timestamp();
        var routesJson = JsonSerializer.Serialize(list.Routes);
        var domainsJson = JsonSerializer.Serialize(list.Domains);
        var directRoutesJson = JsonSerializer.Serialize(list.DirectRoutes);
        var directDomainsJson = JsonSerializer.Serialize(list.DirectDomains);
        var blockRoutesJson = JsonSerializer.Serialize(list.BlockRoutes);
        var blockDomainsJson = JsonSerializer.Serialize(list.BlockDomains);
        // Exclude bucket removed; clear its legacy columns while keeping the schema.
        var excludeRoutesJson = "[]";
        var excludeDomainsJson = "[]";

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                long id = list.Id;
                if (id == 0)
                {
                    var insert = connection.CreateCommand();
                    await using (insert.ConfigureAwait(false))
                    {
                        insert.Transaction = transaction;

                        // A new list lands after the ones already listed.
                        insert.CommandText =
                            """
                            INSERT INTO routing_lists (name, routes_json, domains_json, direct_routes_json, direct_domains_json, block_routes_json, block_domains_json, exclude_routes_json, exclude_domains_json, generation, sort_order, updated_at, uid)
                            VALUES ($name, $routes, $domains, $directRoutes, $directDomains, $blockRoutes, $blockDomains, $excludeRoutes, $excludeDomains, 1, (SELECT COALESCE(MAX(sort_order), 0) + 1 FROM routing_lists), $updated,
                                    CASE WHEN $uid = '' OR EXISTS (SELECT 1 FROM routing_lists WHERE uid = $uid) THEN lower(hex(randomblob(16))) ELSE $uid END)
                            RETURNING id;
                            """;
                        insert.Parameters.AddWithValue("$name", list.Name);
                        insert.Parameters.AddWithValue("$uid", list.Uid);
                        insert.Parameters.AddWithValue("$routes", routesJson);
                        insert.Parameters.AddWithValue("$domains", domainsJson);
                        insert.Parameters.AddWithValue("$directRoutes", directRoutesJson);
                        insert.Parameters.AddWithValue("$directDomains", directDomainsJson);
                        insert.Parameters.AddWithValue("$blockRoutes", blockRoutesJson);
                        insert.Parameters.AddWithValue("$blockDomains", blockDomainsJson);
                        insert.Parameters.AddWithValue("$excludeRoutes", excludeRoutesJson);
                        insert.Parameters.AddWithValue("$excludeDomains", excludeDomainsJson);
                        insert.Parameters.AddWithValue("$updated", timestamp);
                        var scalar = await insert.ExecuteScalarAsync(ct).ConfigureAwait(false);
                        id = Convert.ToInt64(scalar, CultureInfo.InvariantCulture);
                    }
                }
                else
                {
                    // Bump generation only when the materialized set changes (byte-equal JSON = unchanged).
                    long generation = 1;
                    var current = connection.CreateCommand();
                    await using (current.ConfigureAwait(false))
                    {
                        current.Transaction = transaction;
                        current.CommandText = "SELECT routes_json, domains_json, direct_routes_json, direct_domains_json, block_routes_json, block_domains_json, exclude_routes_json, exclude_domains_json, generation FROM routing_lists WHERE id = $id;";
                        current.Parameters.AddWithValue("$id", id);
                        var reader = await current.ExecuteReaderAsync(ct).ConfigureAwait(false);
                        await using (reader.ConfigureAwait(false))
                        {
                            if (await reader.ReadAsync(ct).ConfigureAwait(false))
                            {
                                var unchanged = reader.GetString(0) == routesJson
                                    && reader.GetString(1) == domainsJson
                                    && reader.GetString(2) == directRoutesJson
                                    && reader.GetString(3) == directDomainsJson
                                    && reader.GetString(4) == blockRoutesJson
                                    && reader.GetString(5) == blockDomainsJson
                                    && reader.GetString(6) == excludeRoutesJson
                                    && reader.GetString(7) == excludeDomainsJson;
                                var oldGeneration = reader.GetInt64(8);
                                generation = unchanged ? oldGeneration : oldGeneration + 1;
                            }
                        }
                    }

                    var update = connection.CreateCommand();
                    await using (update.ConfigureAwait(false))
                    {
                        update.Transaction = transaction;
                        update.CommandText =
                            """
                            UPDATE routing_lists
                            SET name = $name, routes_json = $routes, domains_json = $domains,
                                direct_routes_json = $directRoutes, direct_domains_json = $directDomains,
                                block_routes_json = $blockRoutes, block_domains_json = $blockDomains,
                                exclude_routes_json = $excludeRoutes, exclude_domains_json = $excludeDomains,
                                generation = $generation, updated_at = $updated
                            WHERE id = $id;
                            """;
                        update.Parameters.AddWithValue("$id", id);
                        update.Parameters.AddWithValue("$name", list.Name);
                        update.Parameters.AddWithValue("$routes", routesJson);
                        update.Parameters.AddWithValue("$domains", domainsJson);
                        update.Parameters.AddWithValue("$directRoutes", directRoutesJson);
                        update.Parameters.AddWithValue("$directDomains", directDomainsJson);
                        update.Parameters.AddWithValue("$blockRoutes", blockRoutesJson);
                        update.Parameters.AddWithValue("$blockDomains", blockDomainsJson);
                        update.Parameters.AddWithValue("$excludeRoutes", excludeRoutesJson);
                        update.Parameters.AddWithValue("$excludeDomains", excludeDomainsJson);
                        update.Parameters.AddWithValue("$generation", generation);
                        update.Parameters.AddWithValue("$updated", timestamp);
                        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                var deleteRules = connection.CreateCommand();
                await using (deleteRules.ConfigureAwait(false))
                {
                    deleteRules.Transaction = transaction;
                    deleteRules.CommandText = "DELETE FROM routing_list_rules WHERE list_id = $id;";
                    deleteRules.Parameters.AddWithValue("$id", id);
                    await deleteRules.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                for (var position = 0; position < list.Rules.Count; position++)
                {
                    var rule = list.Rules[position];
                    var insertRule = connection.CreateCommand();
                    await using (insertRule.ConfigureAwait(false))
                    {
                        insertRule.Transaction = transaction;
                        insertRule.CommandText =
                            """
                            INSERT INTO routing_list_rules (list_id, kind, value, role, position, updated_at)
                            VALUES ($list, $kind, $value, $role, $position, $updated);
                            """;
                        insertRule.Parameters.AddWithValue("$list", id);
                        insertRule.Parameters.AddWithValue("$kind", rule.Kind.ToString());
                        insertRule.Parameters.AddWithValue("$value", rule.Value);
                        insertRule.Parameters.AddWithValue("$role", rule.Role.ToString());
                        insertRule.Parameters.AddWithValue("$position", position);
                        insertRule.Parameters.AddWithValue("$updated", timestamp);
                        await insertRule.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return id;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<bool> TryUpdateRoutingBucketsAsync(
        RoutingListStamp expected,
        RoutingList materialized,
        CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using var release = lease.ConfigureAwait(false);
        var connection = lease.Connection;
        var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using var releaseTransaction = transaction.ConfigureAwait(false);
        var head = await ReadRoutingListHeadAsync(connection, expected.Id, ct, transaction).ConfigureAwait(false);
        if (head is null || head.Value.Name != expected.Name || head.Value.Generation != expected.Generation)
        {
            return false;
        }

        var rules = await ReadRoutingListRulesAsync(connection, expected.Id, ct, transaction).ConfigureAwait(false);
        if (!rules.SequenceEqual(expected.Rules))
        {
            return false;
        }

        var routes = JsonSerializer.Serialize(materialized.Routes);
        var domains = JsonSerializer.Serialize(materialized.Domains);
        var directRoutes = JsonSerializer.Serialize(materialized.DirectRoutes);
        var directDomains = JsonSerializer.Serialize(materialized.DirectDomains);
        var blockRoutes = JsonSerializer.Serialize(materialized.BlockRoutes);
        var blockDomains = JsonSerializer.Serialize(materialized.BlockDomains);
        var timestamp = Timestamp();
        var command = connection.CreateCommand();
        await using var releaseCommand = command.ConfigureAwait(false);
        command.Transaction = transaction;
        command.CommandText =
            """
            UPDATE routing_lists
            SET routes_json = $routes, domains_json = $domains,
                direct_routes_json = $directRoutes, direct_domains_json = $directDomains,
                block_routes_json = $blockRoutes, block_domains_json = $blockDomains,
                exclude_routes_json = '[]', exclude_domains_json = '[]',
                generation = generation + 1, updated_at = $updated
            WHERE id = $id AND (
                routes_json <> $routes OR domains_json <> $domains
                OR direct_routes_json <> $directRoutes OR direct_domains_json <> $directDomains
                OR block_routes_json <> $blockRoutes OR block_domains_json <> $blockDomains
                OR exclude_routes_json <> '[]' OR exclude_domains_json <> '[]');
            """;
        command.Parameters.AddWithValue("$routes", routes);
        command.Parameters.AddWithValue("$domains", domains);
        command.Parameters.AddWithValue("$directRoutes", directRoutes);
        command.Parameters.AddWithValue("$directDomains", directDomains);
        command.Parameters.AddWithValue("$blockRoutes", blockRoutes);
        command.Parameters.AddWithValue("$blockDomains", blockDomains);
        command.Parameters.AddWithValue("$updated", timestamp);
        command.Parameters.AddWithValue("$id", expected.Id);
        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        await transaction.CommitAsync(ct).ConfigureAwait(false);
        return true;
    }

    /// <inheritdoc/>
    public async Task<RoutingList?> GetRoutingListAsync(long id, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            return await ReadRoutingListAsync(connection, "id = $key", "$key", id, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<RoutingList?> GetRoutingListByUidAsync(string uid, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            return await ReadRoutingListAsync(connection, "uid = $key", "$key", uid, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<RoutingList?> GetRoutingListByNameAsync(string name, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            return await ReadRoutingListAsync(connection, "name = $key ORDER BY sort_order, id LIMIT 1", "$key", name, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<RoutingListStamp?> GetRoutingListStampAsync(long id, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            if (await ReadRoutingListHeadAsync(connection, id, ct).ConfigureAwait(false) is not { } head)
            {
                return null;
            }

            var rules = await ReadRoutingListRulesAsync(connection, id, ct).ConfigureAwait(false);
            return new RoutingListStamp(id, head.Name, head.Generation, rules);
        }
    }

    // Reads a list's name and generation, leaving the materialized columns alone.
    private static async Task<(string Name, long Generation)?> ReadRoutingListHeadAsync(
        SqliteConnection connection,
        long id,
        CancellationToken ct,
        SqliteTransaction? transaction = null)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText = "SELECT name, generation FROM routing_lists WHERE id = $id;";
            command.Parameters.AddWithValue("$id", id);
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                return await reader.ReadAsync(ct).ConfigureAwait(false)
                    ? (reader.GetString(0), reader.GetInt64(1))
                    : null;
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RoutingList>> ListRoutingListsAsync(CancellationToken ct = default)
    {
        var lists = new List<(long Id, string Name, string Routes, string Domains, string DirectRoutes, string DirectDomains, string BlockRoutes, string BlockDomains, string ExcludeRoutes, string ExcludeDomains, string Uid)>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT id, name, routes_json, domains_json,
                           direct_routes_json, direct_domains_json, block_routes_json, block_domains_json,
                           exclude_routes_json, exclude_domains_json, uid
                    FROM routing_lists ORDER BY sort_order, name, id;
                    """;
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        lists.Add((reader.GetInt64(0), reader.GetString(1),
                            reader.GetString(2), reader.GetString(3),
                            reader.GetString(4), reader.GetString(5), reader.GetString(6), reader.GetString(7),
                            reader.GetString(8), reader.GetString(9), reader.GetString(10)));
                    }
                }
            }

            var result = new List<RoutingList>(lists.Count);
            foreach (var row in lists)
            {
                var rules = await ReadRoutingListRulesAsync(connection, row.Id, ct).ConfigureAwait(false);
                result.Add(BuildRoutingList(row.Id, row.Name, rules,
                    row.Routes, row.Domains, row.DirectRoutes, row.DirectDomains, row.BlockRoutes, row.BlockDomains,
                    row.ExcludeRoutes, row.ExcludeDomains, row.Uid));
            }

            return result;
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RoutingListSummary>> ListRoutingListSummariesAsync(CancellationToken ct = default)
    {
        var result = new List<RoutingListSummary>();

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Правила считаются по корзинам, политика берётся из настроек списка: каталог показывает и то,
                // и другое, а сами правила для этого читать не нужно.
                command.CommandText =
                    """
                    SELECT rl.id, rl.name,
                           (SELECT COUNT(*) FROM routing_list_rules r WHERE r.list_id = rl.id),
                           totals.route_count, totals.domain_count,
                           (SELECT COUNT(*) FROM routing_list_rules r WHERE r.list_id = rl.id AND r.role = 'Proxy'),
                           (SELECT COUNT(*) FROM routing_list_rules r WHERE r.list_id = rl.id AND r.role = 'Direct'),
                           (SELECT COUNT(*) FROM routing_list_rules r WHERE r.list_id = rl.id AND r.role = 'Block'),
                           COALESCE(rs.all_udp, 0),
                           COALESCE(rs.use_global_proxy, 0),
                           COALESCE(o.source, ''),
                           CASE WHEN COALESCE(o.pending, '') <> '' THEN 1 ELSE 0 END,
                           COALESCE(o.read_only, 0)
                    FROM routing_lists rl INDEXED BY routing_lists_catalog
                    JOIN routing_list_totals totals ON totals.list_id = rl.id
                    LEFT JOIN routing_settings rs ON rs.list_id = rl.id
                    LEFT JOIN routing_list_origins o ON o.list_id = rl.id
                    ORDER BY rl.sort_order, rl.name, rl.id;
                    """;

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        result.Add(new RoutingListSummary(
                            reader.GetInt64(0),
                            reader.GetString(1),
                            reader.GetInt32(2),
                            reader.IsDBNull(3) ? 0 : reader.GetInt32(3),
                            reader.IsDBNull(4) ? 0 : reader.GetInt32(4),
                            reader.GetInt32(5),
                            reader.GetInt32(6),
                            reader.GetInt32(7),
                            reader.GetInt32(8) != 0,
                            reader.GetInt32(9) != 0,
                            reader.GetString(10),
                            reader.GetInt32(11) != 0,
                            reader.GetInt32(12) != 0));
                    }
                }
            }
        }

        return result;
    }

    /// <inheritdoc/>
    public async Task SetRoutingListOrderAsync(IReadOnlyList<long> ids, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                for (var i = 0; i < ids.Count; i++)
                {
                    var update = connection.CreateCommand();
                    await using (update.ConfigureAwait(false))
                    {
                        update.Transaction = transaction;
                        update.CommandText = "UPDATE routing_lists SET sort_order = $order WHERE id = $id;";
                        update.Parameters.AddWithValue("$order", i + 1);
                        update.Parameters.AddWithValue("$id", ids[i]);
                        await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RemoveRoutingListAsync(long id, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var clearSelection = connection.CreateCommand();
                await using (clearSelection.ConfigureAwait(false))
                {
                    // Turns routing off when the removed list was the selected one.
                    clearSelection.Transaction = transaction;
                    clearSelection.CommandText = "UPDATE settings SET value = '', updated_at = $updated WHERE (key = $key OR key = $default OR substr(key, 1, length($prefix)) = $prefix) AND value = $id;";
                    clearSelection.Parameters.AddWithValue("$key", StateKeys.SelectedRoutingList);
                    clearSelection.Parameters.AddWithValue("$default", StateKeys.ConfigRoutingDefault);
                    clearSelection.Parameters.AddWithValue("$prefix", StateKeys.ConfigRoutingPrefix);
                    clearSelection.Parameters.AddWithValue("$id", id.ToString(CultureInfo.InvariantCulture));
                    clearSelection.Parameters.AddWithValue("$updated", Timestamp());
                    await clearSelection.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var deleteRules = connection.CreateCommand();
                await using (deleteRules.ConfigureAwait(false))
                {
                    deleteRules.Transaction = transaction;
                    deleteRules.CommandText = "DELETE FROM routing_list_rules WHERE list_id = $id;";
                    deleteRules.Parameters.AddWithValue("$id", id);
                    await deleteRules.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var deleteSettings = connection.CreateCommand();
                await using (deleteSettings.ConfigureAwait(false))
                {
                    deleteSettings.Transaction = transaction;
                    deleteSettings.CommandText = "DELETE FROM routing_settings WHERE list_id = $id;";
                    deleteSettings.Parameters.AddWithValue("$id", id);
                    await deleteSettings.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var deleteResolutions = connection.CreateCommand();
                await using (deleteResolutions.ConfigureAwait(false))
                {
                    // Drop cached resolutions that belonged to this list so they are not seeded after removal.
                    deleteResolutions.Transaction = transaction;
                    deleteResolutions.CommandText = "DELETE FROM domain_ips WHERE list_id = $id;";
                    deleteResolutions.Parameters.AddWithValue("$id", id);
                    await deleteResolutions.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var deleteOrigin = connection.CreateCommand();
                await using (deleteOrigin.ConfigureAwait(false))
                {
                    deleteOrigin.Transaction = transaction;
                    deleteOrigin.CommandText = "DELETE FROM routing_list_origins WHERE list_id = $id;";
                    deleteOrigin.Parameters.AddWithValue("$id", id);
                    await deleteOrigin.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                var deleteList = connection.CreateCommand();
                await using (deleteList.ConfigureAwait(false))
                {
                    deleteList.Transaction = transaction;
                    deleteList.CommandText = "DELETE FROM routing_lists WHERE id = $id;";
                    deleteList.Parameters.AddWithValue("$id", id);
                    await deleteList.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<IReadOnlyList<RoutingListOrigin>> ListRoutingListOriginsAsync(CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            return await ReadOriginsAsync(lease.Connection, null, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    public async Task<RoutingListOrigin?> GetRoutingListOriginAsync(long listId, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var found = await ReadOriginsAsync(lease.Connection, listId, ct).ConfigureAwait(false);

            return found.Count > 0 ? found[0] : null;
        }
    }

    /// <inheritdoc/>
    public async Task SetRoutingListOriginAsync(RoutingListOrigin origin, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(origin);

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
            await using (transaction.ConfigureAwait(false))
            {
                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.Transaction = transaction;
                    command.CommandText =
                        """
                        DELETE FROM routing_list_origins WHERE preset_id = $preset AND list_id <> $list;
                        INSERT INTO routing_list_origins (list_id, preset_id, source, updated, pending, read_only, config, updated_at)
                        VALUES ($list, $preset, $source, $when, $pending, $readOnly, $config, $updated)
                        ON CONFLICT(list_id) DO UPDATE SET
                            preset_id  = excluded.preset_id,
                            source     = excluded.source,
                            updated    = excluded.updated,
                            pending    = excluded.pending,
                            read_only  = excluded.read_only,
                            config     = excluded.config,
                            updated_at = excluded.updated_at;
                        """;
                    command.Parameters.AddWithValue("$list", origin.ListId);
                    command.Parameters.AddWithValue("$preset", origin.PresetId);
                    command.Parameters.AddWithValue("$source", origin.Source);
                    command.Parameters.AddWithValue("$when", origin.Updated.ToString("O", CultureInfo.InvariantCulture));
                    command.Parameters.AddWithValue("$pending", origin.Pending?.ToPayload() ?? string.Empty);
                    command.Parameters.AddWithValue("$readOnly", origin.ReadOnly ? 1 : 0);
                    command.Parameters.AddWithValue("$config", origin.Config);
                    command.Parameters.AddWithValue("$updated", Timestamp());
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
            }
        }
    }

    // Reads where the routing lists that still stand came from: every one, or the one under the number.
    private static async Task<List<RoutingListOrigin>> ReadOriginsAsync(SqliteConnection connection, long? listId, CancellationToken ct)
    {
        var origins = new List<RoutingListOrigin>();

        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText =
                """
                SELECT o.list_id, o.preset_id, o.source, o.updated, o.pending, o.read_only, o.config
                FROM routing_list_origins o
                JOIN routing_lists rl ON rl.id = o.list_id
                WHERE $id IS NULL OR o.list_id = $id
                ORDER BY o.list_id;
                """;
            command.Parameters.AddWithValue("$id", listId is { } id ? id : DBNull.Value);

            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    origins.Add(new RoutingListOrigin(
                        reader.GetInt64(0),
                        reader.GetString(1),
                        reader.GetString(2),
                        ReadMoment(reader.GetString(3)) ?? DateTimeOffset.MinValue,
                        OfferedPreset.Parse(reader.GetString(4)),
                        reader.GetInt64(5) != 0,
                        reader.GetString(6)));
                }
            }
        }

        return origins;
    }

    /// <inheritdoc/>
    public async Task<long?> GetActiveRoutingListGenerationAsync(string tunnel, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    SELECT rl.generation
                    FROM tunnel_geo tg
                    JOIN routing_lists rl ON rl.id = tg.proj_routing_list_id
                    WHERE tg.name = $name AND tg.projected = 1;
                    """;
                command.Parameters.AddWithValue("$name", tunnel);

                var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result is null or DBNull ? null : Convert.ToInt64(result, CultureInfo.InvariantCulture);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<ActiveRoutingListMaterialization?> GetActiveRoutingListMaterializationAsync(string tunnel, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Read the share this tunnel carries, stamped with the list's current generation.
                command.CommandText =
                    """
                    SELECT rl.id, rl.generation, tg.proj_routes_json, tg.proj_domains_json,
                           tg.proj_direct_routes_json, tg.proj_direct_domains_json,
                           tg.proj_block_routes_json, tg.proj_block_domains_json
                    FROM tunnel_geo tg
                    JOIN routing_lists rl ON rl.id = tg.proj_routing_list_id
                    WHERE tg.name = $name AND tg.projected = 1;
                    """;
                command.Parameters.AddWithValue("$name", tunnel);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    var listId = reader.GetInt64(0);
                    var generation = reader.GetInt64(1);
                    var routesJson = reader.GetString(2);
                    var domainsJson = reader.GetString(3);
                    var directRoutesJson = reader.GetString(4);
                    var directDomainsJson = reader.GetString(5);
                    var blockRoutesJson = reader.GetString(6);
                    var blockDomainsJson = reader.GetString(7);
                    var routes = JsonSerializer.Deserialize<List<string>>(routesJson) ?? [];
                    var domains = JsonSerializer.Deserialize<List<GeoDomain>>(domainsJson) ?? [];
                    var directRoutes = JsonSerializer.Deserialize<List<string>>(directRoutesJson) ?? [];
                    var directDomains = JsonSerializer.Deserialize<List<GeoDomain>>(directDomainsJson) ?? [];
                    var blockRoutes = JsonSerializer.Deserialize<List<string>>(blockRoutesJson) ?? [];
                    var blockDomains = JsonSerializer.Deserialize<List<GeoDomain>>(blockDomainsJson) ?? [];
                    var share = ShareStamp(routesJson, domainsJson, directRoutesJson, directDomainsJson, blockRoutesJson, blockDomainsJson);
                    return new ActiveRoutingListMaterialization(listId, generation, share, routes, domains, directRoutes, directDomains, blockRoutes, blockDomains);
                }
            }
        }
    }

    // Tells one cut of a list from another while the list itself stands still.
    private static long ShareStamp(params string[] parts)
    {
        var stamp = 14695981039346656037UL;
        foreach (var part in parts)
        {
            foreach (var symbol in part)
            {
                stamp = unchecked((stamp ^ symbol) * 1099511628211UL);
            }

            stamp = unchecked((stamp ^ '\n') * 1099511628211UL);
        }

        return unchecked((long)stamp);
    }

    /// <inheritdoc/>
    public async Task<RoutingSettings?> GetRoutingSettingsAsync(long routingListId, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "SELECT exclusions, all_udp, mode, use_global_proxy FROM routing_settings WHERE list_id = $id;";
                command.Parameters.AddWithValue("$id", routingListId);

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        return null;
                    }

                    return new RoutingSettings(routingListId, reader.GetString(0), reader.GetInt32(1) != 0, reader.GetString(2), reader.GetInt32(3) != 0);
                }
            }
        }
    }

    /// <inheritdoc/>
    public async Task SetRoutingSettingsAsync(RoutingSettings settings, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    INSERT INTO routing_settings (list_id, exclusions, all_udp, mode, use_global_proxy, updated_at)
                    VALUES ($id, $excl, $udp, $mode, $globalProxy, $updated)
                    ON CONFLICT(list_id) DO UPDATE SET
                        exclusions       = excluded.exclusions,
                        all_udp          = excluded.all_udp,
                        mode             = excluded.mode,
                        use_global_proxy = excluded.use_global_proxy,
                        updated_at       = excluded.updated_at;
                    """;
                command.Parameters.AddWithValue("$id", settings.ListId);
                command.Parameters.AddWithValue("$excl", settings.Exclusions);
                command.Parameters.AddWithValue("$udp", settings.AllUdp ? 1 : 0);
                command.Parameters.AddWithValue("$mode", settings.Mode);
                command.Parameters.AddWithValue("$globalProxy", settings.UseGlobalProxy ? 1 : 0);
                command.Parameters.AddWithValue("$updated", Timestamp());
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task RemoveRoutingSettingsAsync(long routingListId, CancellationToken ct = default)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = "DELETE FROM routing_settings WHERE list_id = $id;";
                command.Parameters.AddWithValue("$id", routingListId);
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <inheritdoc/>
    public async Task<long?> GetSelectedRoutingListAsync(CancellationToken ct = default)
    {
        var value = await GetSettingAsync(StateKeys.SelectedRoutingList, ct).ConfigureAwait(false);
        return long.TryParse(value, NumberStyles.Integer, CultureInfo.InvariantCulture, out var id) ? id : null;
    }

    /// <inheritdoc/>
    public async Task SetSelectedRoutingListAsync(long? routingListId, CancellationToken ct = default)
    {
        var value = routingListId?.ToString(CultureInfo.InvariantCulture) ?? string.Empty;
        await SetSettingAsync(StateKeys.SelectedRoutingList, value, ct).ConfigureAwait(false);
        await SetSettingAsync(StateKeys.ConfigRoutingDefault, value, ct).ConfigureAwait(false);
    }

    private static async Task<RoutingList?> ReadRoutingListAsync(SqliteConnection connection, string whereClause, string keyParam, object keyValue, CancellationToken ct)
    {
        long id;
        string name;
        string routesJson;
        string domainsJson;
        string directRoutesJson;
        string directDomainsJson;
        string blockRoutesJson;
        string blockDomainsJson;
        string excludeRoutesJson;
        string excludeDomainsJson;
        var uid = string.Empty;

        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText =
                $"""
                SELECT id, name, routes_json, domains_json,
                       direct_routes_json, direct_domains_json, block_routes_json, block_domains_json,
                       exclude_routes_json, exclude_domains_json, uid
                FROM routing_lists WHERE {whereClause};
                """;
            command.Parameters.AddWithValue(keyParam, keyValue);
            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                if (!await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    return null;
                }

                id = reader.GetInt64(0);
                name = reader.GetString(1);
                routesJson = reader.GetString(2);
                domainsJson = reader.GetString(3);
                directRoutesJson = reader.GetString(4);
                directDomainsJson = reader.GetString(5);
                blockRoutesJson = reader.GetString(6);
                blockDomainsJson = reader.GetString(7);
                excludeRoutesJson = reader.GetString(8);
                excludeDomainsJson = reader.GetString(9);
                uid = reader.GetString(10);
            }
        }

        var rules = await ReadRoutingListRulesAsync(connection, id, ct).ConfigureAwait(false);
        return BuildRoutingList(id, name, rules,
            routesJson, domainsJson, directRoutesJson, directDomainsJson, blockRoutesJson, blockDomainsJson,
            excludeRoutesJson, excludeDomainsJson, uid);
    }

    // Deserializes the materialized-bucket columns into a RoutingList; apps come from the rules of each bucket.
    private static RoutingList BuildRoutingList(long id, string name, IReadOnlyList<GeoRule> rules,
        string routesJson, string domainsJson, string directRoutesJson, string directDomainsJson,
        string blockRoutesJson, string blockDomainsJson, string excludeRoutesJson, string excludeDomainsJson, string uid)
    {
        var routes = JsonSerializer.Deserialize<List<string>>(routesJson) ?? [];
        var domains = JsonSerializer.Deserialize<List<GeoDomain>>(domainsJson) ?? [];
        var directRoutes = JsonSerializer.Deserialize<List<string>>(directRoutesJson) ?? [];
        var directDomains = JsonSerializer.Deserialize<List<GeoDomain>>(directDomainsJson) ?? [];
        var blockRoutes = JsonSerializer.Deserialize<List<string>>(blockRoutesJson) ?? [];
        var blockDomains = JsonSerializer.Deserialize<List<GeoDomain>>(blockDomainsJson) ?? [];
        // Fold the removed Exclude bucket's legacy data into Direct (identical bypass semantics).
        directRoutes.AddRange(JsonSerializer.Deserialize<List<string>>(excludeRoutesJson) ?? []);
        directDomains.AddRange(JsonSerializer.Deserialize<List<GeoDomain>>(excludeDomainsJson) ?? []);
        return new RoutingList(id, name, rules, routes, domains, ExtractApps(rules, RouteRole.Proxy),
            directRoutes, directDomains, ExtractApps(rules, RouteRole.Direct), blockRoutes, blockDomains, uid);
    }

    // Collect one bucket's App-kind rule values as matcher tokens.
    private static List<string> ExtractApps(IReadOnlyList<GeoRule> rules, RouteRole role)
    {
        var apps = new List<string>();
        foreach (var rule in rules)
        {
            if (rule.Kind == GeoRuleKind.App && rule.Role == role)
            {
                apps.Add(rule.Value);
            }
        }

        return apps;
    }

    private static async Task<IReadOnlyList<GeoRule>> ReadRoutingListRulesAsync(
        SqliteConnection connection,
        long listId,
        CancellationToken ct,
        SqliteTransaction? transaction = null)
    {
        var rules = new List<GeoRule>();
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                SELECT kind, value, role
                FROM routing_list_rules
                WHERE list_id = $id
                ORDER BY position;
                """;
            command.Parameters.AddWithValue("$id", listId);

            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var kind = Enum.Parse<GeoRuleKind>(reader.GetString(0));
                    var roleText = reader.GetString(2);
                    // Legacy Exclude rows fold into Direct (Exclude bucket removed).
                    var role = roleText.Equals("Exclude", StringComparison.OrdinalIgnoreCase)
                        ? RouteRole.Direct
                        : Enum.TryParse<RouteRole>(roleText, out var parsed) ? parsed : RouteRole.Proxy;
                    rules.Add(new GeoRule(kind, reader.GetString(1), role));
                }
            }
        }

        return rules;
    }

    private static string Timestamp()
    {
        return DateTimeOffset.UtcNow.ToString("O", CultureInfo.InvariantCulture);
    }

    private static string WriteMoment(DateTimeOffset? moment)
    {
        return moment?.ToString("O", CultureInfo.InvariantCulture) ?? string.Empty;
    }

    private static DateTimeOffset? ReadMoment(string text)
    {
        return DateTimeOffset.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind, out var moment) ? moment : null;
    }

    private static GeoFileMetadata ReadGeoFile(string name, SqliteDataReader reader, int offset = 0)
    {
        var updatedAt = DateTimeOffset.Parse(reader.GetString(offset + 1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new GeoFileMetadata(
            name,
            reader.GetString(offset),
            updatedAt,
            reader.GetString(offset + 2),
            reader.GetInt32(offset + 3),
            reader.GetString(offset + 4),
            reader.GetString(offset + 5),
            reader.GetInt32(offset + 6) != 0);
    }

    private static TunnelState ReadTunnelState(string name, SqliteDataReader reader, int offset = 0)
    {
        var updatedAt = DateTimeOffset.Parse(reader.GetString(offset + 1), CultureInfo.InvariantCulture, DateTimeStyles.RoundtripKind);
        return new TunnelState(name, reader.GetString(offset), updatedAt);
    }
}
