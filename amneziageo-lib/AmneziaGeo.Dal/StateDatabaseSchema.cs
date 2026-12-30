namespace AmneziaGeo.Dal;

internal static class StateDatabaseSchema
{
    internal const int Version = 2;

    internal const string Marker = """
        CREATE TABLE state_schema (
            id INTEGER PRIMARY KEY CHECK(id = 1),
            version INTEGER NOT NULL
        )
        """;

    internal static readonly IReadOnlyDictionary<string, string> Tables = new Dictionary<string, string>
    {
        ["geo_files"] = """
            CREATE TABLE geo_files (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                name             TEXT NOT NULL UNIQUE,
                source_url       TEXT NOT NULL,
                updated_at       TEXT NOT NULL,
                sha256           TEXT NOT NULL,
                category_count   INTEGER NOT NULL,
                etag             TEXT NOT NULL DEFAULT '',
                last_modified    TEXT NOT NULL DEFAULT '',
                update_available INTEGER NOT NULL DEFAULT 0
            )
            """,
        ["tunnel_geo"] = """
            CREATE TABLE tunnel_geo (
                id                       INTEGER PRIMARY KEY AUTOINCREMENT,
                name                     TEXT NOT NULL UNIQUE,
                geo_split                INTEGER NOT NULL,
                rules_json               TEXT NOT NULL,
                routes_json              TEXT NOT NULL,
                domains_json             TEXT NOT NULL,
                projected                INTEGER NOT NULL DEFAULT 0,
                proj_split               INTEGER NOT NULL DEFAULT 0,
                proj_routes_json         TEXT NOT NULL DEFAULT '[]',
                proj_domains_json        TEXT NOT NULL DEFAULT '[]',
                proj_apps_json           TEXT NOT NULL DEFAULT '[]',
                proj_direct_routes_json  TEXT NOT NULL DEFAULT '[]',
                proj_direct_domains_json TEXT NOT NULL DEFAULT '[]',
                proj_block_routes_json   TEXT NOT NULL DEFAULT '[]',
                proj_block_domains_json  TEXT NOT NULL DEFAULT '[]',
                proj_routing_list_id     INTEGER,
                updated_at               TEXT NOT NULL
            )
            """,
        ["config_transport"] = """
            CREATE TABLE config_transport (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                name            TEXT NOT NULL UNIQUE,
                use_ws          INTEGER NOT NULL DEFAULT 0,
                ws_host         TEXT NOT NULL DEFAULT '',
                ws_port         INTEGER NOT NULL DEFAULT 0,
                mtu             INTEGER NOT NULL DEFAULT 0,
                use_ipv6        INTEGER NOT NULL DEFAULT 0,
                use_router      INTEGER NOT NULL DEFAULT 1,
                allow_inbound   INTEGER NOT NULL DEFAULT 0,
                inbound_network INTEGER NOT NULL DEFAULT 0,
                use_routing     INTEGER NOT NULL DEFAULT 1,
                allow_signal    INTEGER NOT NULL DEFAULT 1,
                hold_traffic    INTEGER NOT NULL DEFAULT 1,
                updated_at      TEXT NOT NULL,
                ipv6_mode       INTEGER,
                client_choices  INTEGER NOT NULL DEFAULT 0,
                xray_tun        TEXT NOT NULL DEFAULT '',
                mtu_mode        INTEGER NOT NULL DEFAULT 0,
                services_port   INTEGER NOT NULL DEFAULT 0
            )
            """,
        ["transport_proxy_state"] = """
            CREATE TABLE transport_proxy_state (
                id       INTEGER PRIMARY KEY CHECK(id = 1),
                revision INTEGER NOT NULL,
                payload  TEXT NOT NULL
            )
            """,
        ["config_dns"] = """
            CREATE TABLE config_dns (
                id          INTEGER PRIMARY KEY AUTOINCREMENT,
                name        TEXT NOT NULL UNIQUE,
                servers     TEXT NOT NULL DEFAULT '',
                updated_at  TEXT NOT NULL,
                vpn_mode    INTEGER NOT NULL DEFAULT 0,
                vpn_servers TEXT NOT NULL DEFAULT ''
            )
            """,
        ["config_exclusions"] = """
            CREATE TABLE config_exclusions (
                id               INTEGER PRIMARY KEY AUTOINCREMENT,
                name             TEXT NOT NULL UNIQUE,
                exclusions       TEXT NOT NULL DEFAULT '',
                auto_exclude_lan INTEGER NOT NULL DEFAULT 1,
                updated_at       TEXT NOT NULL
            )
            """,
        ["configs"] = """
            CREATE TABLE configs (
                name       TEXT PRIMARY KEY,
                text       TEXT NOT NULL,
                created_at TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                sort_order INTEGER NOT NULL DEFAULT 0
            )
            """,
        ["subscriptions"] = """
            CREATE TABLE subscriptions (
                name              TEXT PRIMARY KEY,
                url               TEXT NOT NULL,
                title             TEXT NOT NULL DEFAULT '',
                interval_hours    INTEGER NOT NULL DEFAULT 0,
                upload            INTEGER NOT NULL DEFAULT 0,
                download          INTEGER NOT NULL DEFAULT 0,
                total             INTEGER NOT NULL DEFAULT 0,
                expires_at        TEXT NOT NULL DEFAULT '',
                checked_at        TEXT NOT NULL DEFAULT '',
                last_error        TEXT NOT NULL DEFAULT '',
                created_at        TEXT NOT NULL,
                updated_at        TEXT NOT NULL,
                revision          TEXT NOT NULL DEFAULT '',
                offered           TEXT NOT NULL DEFAULT '',
                pin               TEXT NOT NULL DEFAULT '',
                from_hello        INTEGER NOT NULL DEFAULT 0,
                fault             TEXT NOT NULL DEFAULT '',
                linked_applied_at TEXT NOT NULL DEFAULT '',
                fault_detail      TEXT NOT NULL DEFAULT '',
                cache_scope       TEXT NOT NULL DEFAULT '',
                personal_state    TEXT NOT NULL DEFAULT ''
            )
            """,
        ["subscription_configs"] = """
            CREATE TABLE subscription_configs (
                subscription TEXT NOT NULL,
                remark       TEXT NOT NULL,
                config_name  TEXT NOT NULL,
                present      INTEGER NOT NULL DEFAULT 1,
                updated_at   TEXT NOT NULL,
                profile      TEXT NOT NULL DEFAULT '',
                position     INTEGER NOT NULL DEFAULT 0,
                PRIMARY KEY (subscription, remark)
            )
            """,
        ["domain_ips"] = """
            CREATE TABLE domain_ips (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                tunnel     TEXT NOT NULL,
                domain     TEXT NOT NULL,
                ip         TEXT NOT NULL,
                updated_at TEXT NOT NULL,
                list_id    INTEGER NOT NULL DEFAULT 0,
                UNIQUE (tunnel, domain, ip)
            )
            """,
        ["route_memory"] = """
            CREATE TABLE route_memory (
                tunnel  TEXT NOT NULL,
                address TEXT NOT NULL,
                verdict TEXT NOT NULL,
                by_name INTEGER NOT NULL,
                by_app  INTEGER NOT NULL,
                seen_at TEXT NOT NULL,
                PRIMARY KEY (tunnel, address)
            )
            """,
        ["geo_sources"] = """
            CREATE TABLE geo_sources (
                id              INTEGER PRIMARY KEY AUTOINCREMENT,
                name            TEXT NOT NULL UNIQUE,
                kind            TEXT NOT NULL,
                url             TEXT NOT NULL,
                position        INTEGER NOT NULL,
                updated_at      TEXT NOT NULL,
                default_key     TEXT NOT NULL DEFAULT '',
                pin             TEXT NOT NULL DEFAULT '',
                expected_sha256 TEXT NOT NULL DEFAULT ''
            )
            """,
        ["settings"] = """
            CREATE TABLE settings (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                key        TEXT NOT NULL UNIQUE,
                value      TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """,
        ["tunnel_state"] = """
            CREATE TABLE tunnel_state (
                name       TEXT PRIMARY KEY,
                status     TEXT NOT NULL,
                updated_at TEXT NOT NULL
            )
            """,
        ["routing_lists"] = """
            CREATE TABLE routing_lists (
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
            )
            """,
        ["routing_list_rules"] = """
            CREATE TABLE routing_list_rules (
                id         INTEGER PRIMARY KEY AUTOINCREMENT,
                list_id    INTEGER NOT NULL REFERENCES routing_lists(id) ON DELETE CASCADE,
                kind       TEXT NOT NULL,
                value      TEXT NOT NULL,
                role       TEXT NOT NULL DEFAULT 'Proxy',
                position   INTEGER NOT NULL,
                updated_at TEXT NOT NULL,
                UNIQUE (list_id, position)
            )
            """,
        ["routing_settings"] = """
            CREATE TABLE routing_settings (
                list_id          INTEGER PRIMARY KEY REFERENCES routing_lists(id) ON DELETE CASCADE,
                exclusions       TEXT NOT NULL DEFAULT '',
                all_udp          INTEGER NOT NULL DEFAULT 0,
                mode             TEXT NOT NULL DEFAULT 'split',
                use_ipv6         INTEGER NOT NULL DEFAULT 0,
                use_global_proxy INTEGER NOT NULL DEFAULT 0,
                updated_at       TEXT NOT NULL
            )
            """,
        ["routing_list_origins"] = """
            CREATE TABLE routing_list_origins (
                list_id    INTEGER PRIMARY KEY,
                preset_id  TEXT NOT NULL UNIQUE,
                source     TEXT NOT NULL DEFAULT '',
                updated    TEXT NOT NULL DEFAULT '',
                pending    TEXT NOT NULL DEFAULT '',
                updated_at TEXT NOT NULL,
                read_only  INTEGER NOT NULL DEFAULT 0,
                config     TEXT NOT NULL DEFAULT ''
            )
            """,
        ["routing_list_totals"] = """
            CREATE TABLE routing_list_totals (
                list_id      INTEGER PRIMARY KEY,
                route_count  INTEGER NOT NULL,
                domain_count INTEGER NOT NULL
            )
            """,
    };

    internal const string Totals = """
        INSERT OR REPLACE INTO routing_list_totals (list_id, route_count, domain_count)
        SELECT id,
               CASE WHEN json_valid(routes_json) THEN json_array_length(routes_json) ELSE 0 END
             + CASE WHEN json_valid(direct_routes_json) THEN json_array_length(direct_routes_json) ELSE 0 END
             + CASE WHEN json_valid(block_routes_json) THEN json_array_length(block_routes_json) ELSE 0 END
             + CASE WHEN json_valid(exclude_routes_json) THEN json_array_length(exclude_routes_json) ELSE 0 END,
               CASE WHEN json_valid(domains_json) THEN json_array_length(domains_json) ELSE 0 END
             + CASE WHEN json_valid(direct_domains_json) THEN json_array_length(direct_domains_json) ELSE 0 END
             + CASE WHEN json_valid(block_domains_json) THEN json_array_length(block_domains_json) ELSE 0 END
             + CASE WHEN json_valid(exclude_domains_json) THEN json_array_length(exclude_domains_json) ELSE 0 END
        FROM routing_lists
        """;

    internal static readonly IReadOnlyDictionary<string, string> VersionOneObjects = new Dictionary<string, string>
    {
        ["routing_lists_uid"] = "CREATE UNIQUE INDEX routing_lists_uid ON routing_lists (uid)",
        ["routing_lists_catalog"] = "CREATE INDEX routing_lists_catalog ON routing_lists (sort_order, name, id)",
        ["routing_list_totals_insert"] = $"""
            CREATE TRIGGER routing_list_totals_insert AFTER INSERT ON routing_lists
            BEGIN
                {Totals} WHERE id = NEW.id;
            END
            """,
        ["routing_list_totals_update"] = $"""
            CREATE TRIGGER routing_list_totals_update
            AFTER UPDATE OF routes_json, domains_json, direct_routes_json, direct_domains_json,
                            block_routes_json, block_domains_json, exclude_routes_json, exclude_domains_json ON routing_lists
            BEGIN
                {Totals} WHERE id = NEW.id;
            END
            """,
        ["routing_list_totals_delete"] = """
            CREATE TRIGGER routing_list_totals_delete AFTER DELETE ON routing_lists
            BEGIN
                DELETE FROM routing_list_totals WHERE list_id = OLD.id;
            END
            """,
    };

    internal static readonly IReadOnlyDictionary<string, string> ReadIndexes = new Dictionary<string, string>
    {
        ["routing_list_rules_role"] = "CREATE INDEX routing_list_rules_role ON routing_list_rules (list_id, role)",
        ["configs_catalog"] = "CREATE INDEX configs_catalog ON configs (sort_order, name)",
        ["subscription_configs_member"] = "CREATE INDEX subscription_configs_member ON subscription_configs (config_name, present DESC)",
    };
}
