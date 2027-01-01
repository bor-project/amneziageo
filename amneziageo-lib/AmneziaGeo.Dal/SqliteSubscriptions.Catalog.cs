using System.Text.Json;
using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore
{
    private const string SubscriptionCatalogPrefix = "subscription-routing:";

    private sealed record StoredRoutingCatalog(string Revision, string Payload)
    {
        public override string ToString() => Revision;
    }

    private StoredRoutingCatalog? ReadRoutingCatalog(SqliteDataReader reader)
    {
        if (reader.IsDBNull(19))
        {
            return null;
        }

        var raw = reader.GetString(19);
        var data = _privateValues.Open(raw);
        return JsonSerializer.Deserialize<StoredRoutingCatalog>(data)
            ?? throw new InvalidDataException("Invalid subscription routing catalog.");
    }

    private async Task WriteRoutingCatalogAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        Subscription subscription,
        CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            var key = SubscriptionCatalogPrefix + subscription.Name;
            command.Parameters.AddWithValue("$key", key);
            if (subscription.RoutingCatalogRevision.Length == 0 && subscription.RoutingCatalogPayload.Length == 0)
            {
                command.CommandText = "DELETE FROM settings WHERE key = $key;";
            }
            else
            {
                command.CommandText = """
                    INSERT INTO settings (key, value, updated_at) VALUES ($key, $value, $updated)
                    ON CONFLICT(key) DO UPDATE SET value = excluded.value, updated_at = excluded.updated_at;
                    """;
                var catalog = new StoredRoutingCatalog(subscription.RoutingCatalogRevision, subscription.RoutingCatalogPayload);
                var data = JsonSerializer.Serialize(catalog);
                var value = _privateValues.Seal(data);
                var updated = Timestamp();
                command.Parameters.AddWithValue("$value", value);
                command.Parameters.AddWithValue("$updated", updated);
            }

            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    private static async Task DeleteSubscriptionAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string name,
        CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText = """
                DELETE FROM subscription_configs WHERE subscription = $name;
                DELETE FROM subscriptions WHERE name = $name;
                DELETE FROM settings WHERE key = $key;
                """;
            var key = SubscriptionCatalogPrefix + name;
            command.Parameters.AddWithValue("$name", name);
            command.Parameters.AddWithValue("$key", key);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
