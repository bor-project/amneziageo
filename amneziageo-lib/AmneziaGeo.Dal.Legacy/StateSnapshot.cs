using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal.Legacy;

/// <summary>
/// Сохраняет базу вместе с ключом до обновления.
/// </summary>
internal static class StateSnapshot
{
    internal static string Save(string path, string suffix, CancellationToken ct)
    {
        var backup = path + suffix;
        var key = path + ".secrets";
        var backupKey = backup + ".secrets";
        var id = Guid.NewGuid();
        if (File.Exists(backup) || File.Exists(backupKey))
        {
            backup = $"{path}.{id:N}{suffix}";
            backupKey = backup + ".secrets";
        }

        var temp = $"{backup}.{id:N}.tmp";
        var copied = false;
        try
        {
            Copy(path, temp);
            ct.ThrowIfCancellationRequested();
            if (File.Exists(key))
            {
                File.Copy(key, backupKey);
                copied = true;
            }

            File.Move(temp, backup);
            copied = false;
            return backup;
        }
        finally
        {
            if (copied)
            {
                File.Delete(backupKey);
            }

            File.Delete(temp);
        }
    }

    private static void Copy(string path, string destination)
    {
        var options = new SqliteConnectionStringBuilder
        {
            DataSource = path,
            Mode = SqliteOpenMode.ReadOnly,
            Pooling = false,
        };
        var sourceString = options.ToString();
        using var source = new SqliteConnection(sourceString);
        source.Open();

        options.DataSource = destination;
        options.Mode = SqliteOpenMode.ReadWriteCreate;
        var targetString = options.ToString();
        using var target = new SqliteConnection(targetString);
        target.Open();
        source.BackupDatabase(target);

        using var check = target.CreateCommand();
        check.CommandText = "PRAGMA trusted_schema = OFF; PRAGMA journal_mode = DELETE;";
        check.ExecuteNonQuery();
        check.CommandText = "PRAGMA quick_check;";
        if (check.ExecuteScalar() is not "ok")
        {
            throw new InvalidDataException("Invalid state database snapshot.");
        }
    }
}
