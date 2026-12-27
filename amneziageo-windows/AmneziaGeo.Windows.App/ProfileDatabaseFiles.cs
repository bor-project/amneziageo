namespace AmneziaGeo.Windows.App;

/// <summary>
/// Переносит базу профиля вместе с ключом и файлами журнала.
/// </summary>
internal static class ProfileDatabaseFiles
{
    internal const string KeySuffix = ".secrets";
    private static readonly string[] Suffixes = [KeySuffix, "-wal", "-shm", "-journal", ""];

    internal static bool Contains(string database, string path)
    {
        foreach (var suffix in Suffixes)
        {
            var file = database + suffix;
            if (string.Equals(file, path, StringComparison.OrdinalIgnoreCase))
            {
                return true;
            }
        }

        return false;
    }

    internal static void Copy(string source, string destination)
    {
        foreach (var suffix in Suffixes)
        {
            var from = source + suffix;
            if (File.Exists(from))
            {
                var to = destination + suffix;
                File.Copy(from, to);
            }
        }
    }

    internal static void Replace(
        string staged,
        string destination,
        string? stagedConfigs = null,
        string? configs = null)
    {
        if (!File.Exists(staged))
        {
            throw new InvalidDataException("A profile database is required.");
        }

        var stamp = $".pre-restore-{DateTimeOffset.UtcNow:yyyyMMddHHmmss}-{Guid.NewGuid():N}";
        var previous = destination + stamp;
        var moves = new Stack<(string From, string To, bool Folder)>();
        try
        {
            MoveDatabase(destination, previous, moves);
            if (configs is not null && stagedConfigs is not null)
            {
                if (Directory.Exists(configs))
                {
                    var previousConfigs = configs + stamp;
                    Directory.Move(configs, previousConfigs);
                    moves.Push((configs, previousConfigs, true));
                }

                Directory.Move(stagedConfigs, configs);
                moves.Push((stagedConfigs, configs, true));
            }

            MoveDatabase(staged, destination, moves, required: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Undo(moves, ex);
            throw;
        }
    }

    internal static void Retire(string source, string destination)
    {
        var moves = new Stack<(string From, string To, bool Folder)>();
        try
        {
            MoveDatabase(source, destination, moves, required: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            Undo(moves, ex);
            throw;
        }
    }

    private static void MoveDatabase(
        string from,
        string to,
        Stack<(string From, string To, bool Folder)> moves,
        bool required = false)
    {
        foreach (var suffix in Suffixes)
        {
            var source = from + suffix;
            if ((!required || suffix.Length != 0) && !File.Exists(source))
            {
                continue;
            }

            var target = to + suffix;
            File.Move(source, target);
            moves.Push((source, target, false));
        }
    }

    private static void Undo(
        Stack<(string From, string To, bool Folder)> moves,
        Exception failure)
    {
        var errors = new List<Exception> { failure };
        while (moves.TryPop(out var move))
        {
            try
            {
                if (move.Folder)
                {
                    Directory.Move(move.To, move.From);
                }
                else
                {
                    File.Move(move.To, move.From);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                errors.Add(ex);
            }
        }

        if (errors.Count > 1)
        {
            var details = new AggregateException(errors);
            throw new IOException("Could not restore the previous files.", details);
        }
    }
}
