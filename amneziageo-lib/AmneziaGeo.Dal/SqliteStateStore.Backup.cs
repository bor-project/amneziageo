using System.Security.Cryptography;
using AmneziaGeo.Decl;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

public sealed partial class SqliteStateStore
{
    private static readonly (string Table, string Field)[] ProtectedColumns =
    [
        ("settings", "value"),
        ("configs", "text"),
        ("subscriptions", "url"),
        ("subscriptions", "personal_state"),
        ("subscription_configs", "profile"),
    ];

    /// <summary>
    /// Проверяет и обновляет временную копию профиля.
    /// </summary>
    public static async Task PrepareRestoreAsync(string path, CancellationToken ct)
    {
        await ValidateBackupAsync(path, ct).ConfigureAwait(false);
        await UpgradeBackupAsync(path, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Проверяет целостность базы и возможность прочесть защищённые поля.
    /// </summary>
    public static async Task ValidateBackupAsync(string path, CancellationToken ct)
    {
        try
        {
            var options = new SqliteConnectionStringBuilder
            {
                DataSource = path,
                Mode = SqliteOpenMode.ReadOnly,
                Pooling = false,
            };
            var connectionString = options.ToString();
            var connection = new SqliteConnection(connectionString);
            await using (connection.ConfigureAwait(false))
            {
                await connection.OpenAsync(ct).ConfigureAwait(false);
                var command = connection.CreateCommand();
                await using (command.ConfigureAwait(false))
                {
                    command.CommandText = "PRAGMA trusted_schema = OFF; PRAGMA quick_check;";
                    var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (result is not "ok")
                    {
                        throw new InvalidDataException("Invalid backup database.");
                    }

                    command.CommandText = "PRAGMA foreign_key_check;";
                    var violation = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (violation is not null)
                    {
                        throw new InvalidDataException("The backup contains broken links.");
                    }

                    command.CommandText = "SELECT 1 FROM sqlite_schema WHERE type = 'table' AND name = 'settings';";
                    var settings = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                    if (settings is null)
                    {
                        throw new InvalidDataException("Missing backup settings.");
                    }
                }

                var source = new PrivateValues(path);
                await ProcessProtectedFieldsAsync(connection, source, null, ct).ConfigureAwait(false);
            }
        }
        catch (Exception ex) when (ex is SqliteException or CryptographicException or FormatException or IOException)
        {
            System.Diagnostics.Debug.WriteLine(ex);
            throw new InvalidDataException("The backup or its storage key is invalid.", ex);
        }
    }

    /// <summary>
    /// Сохраняет идентификатор текущей установки при восстановлении.
    /// </summary>
    public static async Task PreserveInstallationAsync(
        IStateStore current,
        string path,
        CancellationToken ct)
    {
        string[] keys = [XrayOrigin.InstallationKey, PersonalSubscriptionState.InstallationKey];
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadWrite,
            Pooling = false,
        };
        var connectionString = options.ToString();
        var connection = new SqliteConnection(connectionString);
        await using (connection.ConfigureAwait(false))
        {
            await connection.OpenAsync(ct).ConfigureAwait(false);
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = """
                    PRAGMA trusted_schema = OFF;
                    PRAGMA journal_mode = DELETE;
                    DELETE FROM settings WHERE key = $device;
                    """;
                var remove = command.CommandText;
                var target = new PrivateValues(path);
                foreach (var key in keys)
                {
                    command.Parameters.Clear();
                    command.CommandText = remove;
                    command.Parameters.AddWithValue("$device", key);
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                    var id = await current.GetSettingAsync(key, ct).ConfigureAwait(false);
                    if (id is null)
                    {
                        continue;
                    }

                    var value = target.Seal(id);
                    var now = Timestamp();
                    command.CommandText = "INSERT INTO settings (key, value, updated_at) VALUES ($device, $value, $now);";
                    command.Parameters.AddWithValue("$value", value);
                    command.Parameters.AddWithValue("$now", now);
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }

    private async Task ProtectBackupAsync(
        SqliteConnection destination,
        string path,
        CancellationToken ct)
    {
        var command = destination.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = """
                PRAGMA journal_mode = DELETE;
                PRAGMA secure_delete = ON;
                DELETE FROM settings WHERE key IN ($device, $personal);
                """;
            command.Parameters.AddWithValue("$device", XrayOrigin.InstallationKey);
            command.Parameters.AddWithValue("$personal", PersonalSubscriptionState.InstallationKey);
            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        var target = new PrivateValues(path);
        await ProcessProtectedFieldsAsync(destination, _privateValues, target, ct).ConfigureAwait(false);
    }

    private static async Task ProcessProtectedFieldsAsync(
        SqliteConnection connection,
        PrivateValues source,
        PrivateValues? target,
        CancellationToken ct)
    {
        foreach (var (table, field) in ProtectedColumns)
        {
            var probe = connection.CreateCommand();
            await using (probe.ConfigureAwait(false))
            {
                probe.CommandText = "SELECT 1 FROM pragma_table_info($table) WHERE name = $field;";
                probe.Parameters.AddWithValue("$table", table);
                probe.Parameters.AddWithValue("$field", field);
                var exists = await probe.ExecuteScalarAsync(ct).ConfigureAwait(false);
                if (exists is null)
                {
                    continue;
                }
            }

            var entries = new List<(long Id, string Value)>();
            var read = connection.CreateCommand();
            await using (read.ConfigureAwait(false))
            {
                read.CommandText = $"SELECT rowid, {field} FROM {table} WHERE {field} GLOB $pattern;";
                const string pattern = PrivateValues.Prefix + "*";
                read.Parameters.AddWithValue("$pattern", pattern);
                var reader = await read.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var raw = reader.GetString(1);
                        var value = source.Open(raw);
                        if (target is not null)
                        {
                            var id = reader.GetInt64(0);
                            var sealedValue = target.Seal(value);
                            entries.Add((id, sealedValue));
                        }
                    }
                }
            }

            foreach (var entry in entries)
            {
                var update = connection.CreateCommand();
                await using (update.ConfigureAwait(false))
                {
                    update.CommandText = $"UPDATE {table} SET {field} = $value WHERE rowid = $id;";
                    update.Parameters.AddWithValue("$value", entry.Value);
                    update.Parameters.AddWithValue("$id", entry.Id);
                    await update.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }
            }
        }
    }
}
