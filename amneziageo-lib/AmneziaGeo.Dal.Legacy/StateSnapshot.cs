using System.Security.Cryptography;

using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal.Legacy;

/// <summary>
/// Сохраняет базу вместе с ключом до обновления.
/// </summary>
internal static class StateSnapshot
{
    internal static string Save(string path, string suffix, CancellationToken ct)
    {
        var id = Guid.NewGuid();
        var temp = $"{path}.{id:N}.tmp";
        var key = path + ".secrets";
        var pendingKey = default(string);
        try
        {
            Copy(path, temp);
            ct.ThrowIfCancellationRequested();
            var existing = FindSnapshot(path, suffix, temp, key, ct);
            if (existing is not null)
            {
                return existing;
            }

            ct.ThrowIfCancellationRequested();
            var backup = path + suffix;
            var firstKey = backup + ".secrets";
            if (File.Exists(backup) || File.Exists(firstKey) || HasJournal(backup))
            {
                backup = $"{path}.{id:N}{suffix}";
            }

            if (File.Exists(key))
            {
                var backupKey = backup + ".secrets";
                File.Copy(key, backupKey);
                pendingKey = backupKey;
            }

            File.Move(temp, backup);
            pendingKey = null;
            return backup;
        }
        finally
        {
            if (pendingKey is not null)
            {
                File.Delete(pendingKey);
            }

            File.Delete(temp);
        }
    }

    private static string? FindSnapshot(
        string path,
        string suffix,
        string temp,
        string key,
        CancellationToken ct)
    {
        var fullPath = Path.GetFullPath(path);
        var directory = Path.GetDirectoryName(fullPath)!;
        var name = Path.GetFileName(fullPath);
        var mask = "*" + suffix;
        var hasKey = File.Exists(key);
        foreach (var candidate in Directory.EnumerateFiles(directory, mask))
        {
            ct.ThrowIfCancellationRequested();
            var file = Path.GetFileName(candidate);
            if (!IsSnapshotName(file, name, suffix))
            {
                continue;
            }

            var candidateKey = candidate + ".secrets";
            if (HasJournal(candidate) || File.Exists(candidateKey) != hasKey)
            {
                continue;
            }

            if (hasKey && !SameContents(key, candidateKey))
            {
                continue;
            }

            if (SameContents(temp, candidate))
            {
                ct.ThrowIfCancellationRequested();
                return candidate;
            }
        }

        return null;
    }

    private static bool IsSnapshotName(string file, string name, string suffix)
    {
        if (file == name + suffix)
        {
            return true;
        }

        var prefix = name + ".";
        if (!file.StartsWith(prefix, StringComparison.Ordinal) || file.Length != prefix.Length + 32 + suffix.Length)
        {
            return false;
        }

        var identifier = file.AsSpan(prefix.Length, 32);
        return Guid.TryParseExact(identifier, "N", out _);
    }

    private static bool HasJournal(string path)
    {
        var wal = path + "-wal";
        var shm = path + "-shm";
        var journal = path + "-journal";
        return File.Exists(wal) || File.Exists(shm) || File.Exists(journal);
    }

    private static bool SameContents(string current, string saved)
    {
        var file = new FileInfo(saved);
        if (!file.Exists || (file.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            return false;
        }

        using var source = File.OpenRead(current);
        if (source.Length != file.Length)
        {
            return false;
        }

        using var copy = file.OpenRead();
        var expected = SHA256.HashData(source);
        var actual = SHA256.HashData(copy);
        return CryptographicOperations.FixedTimeEquals(expected, actual);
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
