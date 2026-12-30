namespace AmneziaGeo.Dal.Legacy;

/// <summary>
/// Опознаёт сводки без прежних исключений.
/// </summary>
internal static class LegacyRoutingTotals
{
    private const string Totals = """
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

    internal static IReadOnlyDictionary<string, string> BeforeExclusions(IReadOnlyDictionary<string, string> current)
    {
        return new Dictionary<string, string>(current)
        {
            ["routing_list_totals_insert"] = $"""
                CREATE TRIGGER routing_list_totals_insert AFTER INSERT ON routing_lists
                BEGIN
                    {Totals} WHERE id = NEW.id;
                END
                """,
            ["routing_list_totals_update"] = $"""
                CREATE TRIGGER routing_list_totals_update
                AFTER UPDATE OF routes_json, domains_json, direct_routes_json, direct_domains_json,
                                block_routes_json, block_domains_json ON routing_lists
                BEGIN
                    {Totals} WHERE id = NEW.id;
                END
                """,
        };
    }
}
