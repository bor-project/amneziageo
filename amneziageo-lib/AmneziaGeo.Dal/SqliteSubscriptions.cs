using System.Text.Json;
using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore : ISubscriptionBatchStore, IPersonalRouteSource
{
    public async Task<bool> ReplaceSubscriptionAsync(
        Subscription? expected,
        Subscription? next,
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after,
        CancellationToken ct)
    {
        var name = expected?.Name ?? next?.Name ?? throw new ArgumentException("Missing subscription");
        if (next is not null && next.Name != name || after.Any(item => item.Subscription != name))
        {
            throw new ArgumentException("Subscription mismatch");
        }

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var transaction = connection.BeginTransaction();
            await using (transaction.ConfigureAwait(false))
            {
                var subscriptions = await ReadSubscriptionsAsync(connection, transaction, ct).ConfigureAwait(false);
                var members = await ReadMembersAsync(connection, transaction, name, ct).ConfigureAwait(false);
                if (subscriptions.SingleOrDefault(x => x.Name == name) != expected || !members.SequenceEqual(before))
                {
                    return false;
                }

                if (next is null)
                {
                    await DeleteSubscriptionAsync(connection, transaction, name, ct).ConfigureAwait(false);
                }
                else if (!ReferenceEquals(before, after))
                {
                    var command = connection.CreateCommand();
                    await using (command.ConfigureAwait(false))
                    {
                        command.Transaction = transaction;
                        command.CommandText = "DELETE FROM subscription_configs WHERE subscription = $name;";
                        command.Parameters.AddWithValue("$name", name);
                        await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    }
                }

                if (next is not null && next != expected)
                {
                    await WriteSubscriptionAsync(connection, transaction, next, ct).ConfigureAwait(false);
                    if (next.RoutingCatalogRevision != expected?.RoutingCatalogRevision
                        || next.RoutingCatalogPayload != expected?.RoutingCatalogPayload)
                    {
                        await WriteRoutingCatalogAsync(connection, transaction, next, ct).ConfigureAwait(false);
                    }
                }

                if (next is not null && !ReferenceEquals(before, after))
                {
                    foreach (var member in after)
                    {
                        await WriteMemberAsync(connection, transaction, member, ct).ConfigureAwait(false);
                    }
                }

                ct.ThrowIfCancellationRequested();
                await transaction.CommitAsync(CancellationToken.None).ConfigureAwait(false);
            }
        }

        SubscriptionsChanged?.Invoke();
        return true;
    }

    private SubscriptionProfile? ReadProfile(string raw)
    {
        if (raw.Length == 0)
        {
            return null;
        }

        var data = _privateValues.Open(raw);
        return data.Length == 0 ? null : JsonSerializer.Deserialize<SubscriptionProfile>(data);
    }

    private async Task<IReadOnlyList<Subscription>> ReadSubscriptionsAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        CancellationToken ct)
    {
        var subscriptions = new List<Subscription>();
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                SELECT name, url, title, interval_hours, upload, download, total, expires_at, checked_at, last_error,
                       revision, offered, pin, from_hello, fault, fault_detail, linked_applied_at, cache_scope, personal_state,
                       (SELECT value FROM settings WHERE key = $prefix || subscriptions.name)
                FROM subscriptions
                ORDER BY name;
                """;
            command.Parameters.AddWithValue("$prefix", SubscriptionCatalogPrefix);

            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var name = reader.GetString(0);
                    var address = reader.GetString(1);
                    var title = reader.GetString(2);
                    var hours = reader.GetInt32(3);
                    var upload = reader.GetInt64(4);
                    var download = reader.GetInt64(5);
                    var total = reader.GetInt64(6);
                    var expiresText = reader.GetString(7);
                    var expires = ReadMoment(expiresText);
                    var checkedAtText = reader.GetString(8);
                    var checkedAt = ReadMoment(checkedAtText);
                    var lastError = reader.GetString(9);
                    var revision = reader.GetString(10);
                    var offered = reader.GetString(11);
                    var pin = reader.GetString(12);
                    var fromHello = reader.GetInt64(13) != 0;
                    var fault = reader.GetString(14);
                    var detail = reader.GetString(15);
                    var appliedText = reader.GetString(16);
                    var applied = ReadMoment(appliedText);
                    var scope = reader.GetString(17);
                    var raw = reader.GetString(18);
                    var data = _privateValues.Open(raw);
                    var personal = data.Length == 0 ? null
                        : JsonSerializer.Deserialize<PersonalSubscriptionState>(data) ?? throw new InvalidDataException("Invalid subscription state.");
                    var catalog = ReadRoutingCatalog(reader);
                    var url = _privateValues.Open(address);
                    var item = new Subscription(
                        name, url, title, hours, upload, download, total, expires, checkedAt, lastError,
                        revision, offered, pin, fromHello, fault, detail, applied)
                    {
                        CacheScope = scope,
                        Personal = personal,
                        RoutingCatalogRevision = catalog?.Revision ?? string.Empty,
                        RoutingCatalogPayload = catalog?.Payload ?? string.Empty,
                    };
                    subscriptions.Add(item);
                }
            }
        }

        return subscriptions;
    }

    private async Task WriteSubscriptionAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        Subscription subscription,
        CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO subscriptions (name, url, title, interval_hours, upload, download, total, expires_at, checked_at, last_error, revision, offered, pin, from_hello, fault, fault_detail, linked_applied_at, cache_scope, personal_state, created_at, updated_at)
                VALUES ($name, $url, $title, $interval, $upload, $download, $total, $expires, $checked, $error, $revision, $offered, $pin, $hello, $fault, $faultDetail, $applied, $scope, $personal, $updated, $updated)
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
                    cache_scope    = excluded.cache_scope,
                    personal_state = excluded.personal_state,
                    updated_at     = excluded.updated_at;
                """;
            command.Parameters.AddWithValue("$name", subscription.Name);
            var data = subscription.Personal is null ? string.Empty : JsonSerializer.Serialize(subscription.Personal);
            var personal = _privateValues.Seal(data);
            command.Parameters.AddWithValue("$personal", personal);
            var address = _privateValues.Seal(subscription.Url);
            command.Parameters.AddWithValue("$url", address);
            command.Parameters.AddWithValue("$scope", subscription.CacheScope);
            command.Parameters.AddWithValue("$title", subscription.Title);
            command.Parameters.AddWithValue("$interval", subscription.IntervalHours);
            command.Parameters.AddWithValue("$upload", subscription.Upload);
            command.Parameters.AddWithValue("$download", subscription.Download);
            command.Parameters.AddWithValue("$total", subscription.Total);
            var expires = WriteMoment(subscription.Expires);
            command.Parameters.AddWithValue("$expires", expires);
            var applied = WriteMoment(subscription.LinkedAppliedAt);
            command.Parameters.AddWithValue("$applied", applied);
            var checkedAt = WriteMoment(subscription.CheckedAt);
            command.Parameters.AddWithValue("$checked", checkedAt);
            command.Parameters.AddWithValue("$error", subscription.LastError);
            command.Parameters.AddWithValue("$revision", subscription.Revision);
            command.Parameters.AddWithValue("$offered", subscription.Offered);
            command.Parameters.AddWithValue("$pin", subscription.Pin);
            var hello = subscription.FromHello ? 1 : 0;
            command.Parameters.AddWithValue("$hello", hello);
            command.Parameters.AddWithValue("$fault", subscription.Fault);
            command.Parameters.AddWithValue("$faultDetail", subscription.FaultDetail);
            var updated = Timestamp();
            command.Parameters.AddWithValue("$updated", updated);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }

    public async Task<SubscriptionMember?> RouteMemberAsync(string config, CancellationToken ct)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var members = await ReadMembersAsync(lease.Connection, null, null, ct, config).ConfigureAwait(false);
            return members.FirstOrDefault(PersonalRouteSource.HasProfile);
        }
    }

    private async Task<IReadOnlyList<SubscriptionMember>> ReadMembersAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        string? subscription,
        CancellationToken ct,
        string? configName = null)
    {
        var members = new List<SubscriptionMember>();
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            const string select = "SELECT subscription, remark, config_name, present, profile FROM subscription_configs";
            command.CommandText = configName is not null
                ? select + " WHERE config_name = $config ORDER BY present DESC, rowid;"
                : subscription is null
                    ? select + " ORDER BY subscription, position, remark;"
                    : select + " WHERE subscription = $name ORDER BY position, remark;";
            if (configName is not null)
            {
                command.Parameters.AddWithValue("$config", configName);
            }
            else if (subscription is not null)
            {
                command.Parameters.AddWithValue("$name", subscription);
            }

            var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
            await using (reader.ConfigureAwait(false))
            {
                while (await reader.ReadAsync(ct).ConfigureAwait(false))
                {
                    var raw = reader.GetString(4);
                    var profile = ReadProfile(raw);
                    var source = reader.GetString(0);
                    var remark = reader.GetString(1);
                    var config = reader.GetString(2);
                    var present = reader.GetInt32(3) != 0;
                    var item = new SubscriptionMember(source, remark, config, present) { Profile = profile };
                    members.Add(item);
                }
            }
        }

        return members;
    }

    private async Task WriteMemberAsync(
        SqliteConnection connection,
        SqliteTransaction? transaction,
        SubscriptionMember member,
        CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            command.CommandText =
                """
                INSERT INTO subscription_configs (subscription, remark, config_name, present, profile, position, updated_at)
                VALUES ($subscription, $remark, $config, $present, $profile, $position, $updated)
                ON CONFLICT(subscription, remark) DO UPDATE SET
                    config_name = excluded.config_name,
                    present     = excluded.present,
                    profile     = excluded.profile,
                    position    = excluded.position,
                    updated_at  = excluded.updated_at;
                """;
            var data = member.Profile is null ? string.Empty : JsonSerializer.Serialize(member.Profile);
            var profile = data.Length == 0 ? string.Empty : _privateValues.Seal(data);
            var position = member.Profile?.Position ?? 0;
            command.Parameters.AddWithValue("$profile", profile);
            command.Parameters.AddWithValue("$position", position);
            command.Parameters.AddWithValue("$subscription", member.Subscription);
            command.Parameters.AddWithValue("$remark", member.Remark);
            command.Parameters.AddWithValue("$config", member.ConfigName);
            var present = member.Present ? 1 : 0;
            command.Parameters.AddWithValue("$present", present);
            var updated = Timestamp();
            command.Parameters.AddWithValue("$updated", updated);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }
    }
}
