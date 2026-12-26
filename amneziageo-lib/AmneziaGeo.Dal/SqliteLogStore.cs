using System.Text;
using System.Threading.Channels;

using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Dal;

/// <summary>
/// One structured log row: growing id, event time (unix ms), optional level token (leveled tables only),
/// optional source (leveled tables only), message.
/// </summary>
public readonly record struct LogRow(long Id, long UnixMs, string? Level, string? Source, string Message);

/// <summary>
/// A window of log rows, newest first, plus whether older rows exist before it.
/// </summary>
public sealed record LogPage(IReadOnlyList<LogRow> Rows, bool HasOlder, bool IsDelta = false);

/// <summary>
/// Bounds of the viewer's newest page.
/// </summary>
public readonly record struct LogTail(long OldestId, long NewestId);

/// <summary>
/// SQLite-backed structured log store: the agent log (ageo, leveled), the resolver log (dns, leveled), the routing log (routes, levelless) and
/// the diagnostic runs (checks, levelless), each with a growing bigint key. Levels are normalized into a small log_levels dictionary (severity is the
/// id, so a "&gt;= level" viewer filter is a cheap range) and joined back for display. Appends are queued and
/// flushed in batches by a single writer loop; reads/clear/prune/export open their own connections. WAL makes
/// it safe across the agent and per-tunnel processes on the shared local disk.
/// </summary>
public sealed class SqliteLogStore : IDisposable
{
    // PRAGMA auto_vacuum value for incremental mode.
    public const long AutoVacuumIncremental = 2;

    /// <summary>
    /// Table for the agent log (leveled Serilog events).
    /// </summary>
    public const string AgentTable = "ageo";

    /// <summary>
    /// Table for the resolver log (leveled events of the name subsystem).
    /// </summary>
    public const string DnsTable = "dns";

    /// <summary>
    /// Table for the routing log (levelless route/DNS events).
    /// </summary>
    public const string RoutesTable = "routes";

    /// <summary>
    /// Table for the diagnostic runs (levelless; one row carries a whole rendered check).
    /// </summary>
    public const string ChecksTable = "checks";

    /// <summary>
    /// Table for the target probes (levelless; one row carries a whole rendered probe of one destination).
    /// </summary>
    public const string ProbeTable = "probe";

    // Enqueued append not yet written; id is assigned by the table AUTOINCREMENT on insert. LevelId applies to
    // the leveled tables only (0 for the rest).
    private readonly record struct Pending(string Table, long UnixMs, int LevelId, string? Source, string Message, TaskCompletionSource? Flush = null);

    private readonly string _connectionString;
    private readonly Channel<Pending> _queue = Channel.CreateUnbounded<Pending>(
        new UnboundedChannelOptions { SingleReader = true });
    private readonly CancellationTokenSource _shutdown = new();
    private Task? _writerLoop;

    private readonly string _databasePath;
    private readonly Action<string>? _changed;
    private readonly Action<string, int>? _appended;

    /// <summary>
    /// Reports committed changes to a journal table.
    /// </summary>
    public event Action<string>? Changed;

    private readonly ConnectionGate _gate = new();

    // Set while the store cannot be written to, cleared when it can again.
    private volatile string? _failure;

    // Severity id of WRN in the log_levels dictionary seeded below.
    private const int WarningLevelId = 4;

    // SQLite result codes: the database is held by another connection, or its file is damaged.
    private const int SqliteBusy = 5;
    private const int SqliteLocked = 6;
    private const int SqliteCorrupt = 11;

    // Checks the file's structure on every open.
    private readonly bool _verify;

    // Suffix of the note left next to the database while it cannot be opened at all.
    private const string FailureSuffix = ".failure.txt";

    /// <summary>
    /// ctor
    /// </summary>
    public SqliteLogStore(
        string databasePath,
        bool verify = false,
        Action<string>? changed = null,
        Action<string, int>? appended = null)
    {
        _databasePath = databasePath;
        _verify = verify;
        _changed = changed;
        _appended = appended;
        _connectionString = new SqliteConnectionStringBuilder
        {
            DataSource = databasePath,
        }.ToString();
    }

    /// <summary>
    /// Creates the tables (WAL), seeds the level dictionary, and starts the writer loop. Corruption
    /// self-heals, escalating: first quarantine only the -wal/-shm sidecars (a stale pair fails recovery of
    /// an intact file - its rows survive), then quarantine the database and recreate it empty - losing old
    /// log rows must never keep the agent from starting. The writer loop starts even when none of that
    /// worked: it opens the database again on its next batch, so a log that could not be opened once does
    /// not stay dead for the life of the process.
    /// </summary>
    public async Task InitializeAsync(CancellationToken ct = default)
    {
        await OpenOrRecreateAsync(ct).ConfigureAwait(false);
        _writerLoop = Task.Run(() => WriteLoopAsync(_shutdown.Token));
    }

    /// <summary>
    /// Why the store is not writing, or null while it is.
    /// </summary>
    public string? LastFailure => _failure;

    /// <summary>
    /// Waits for the database work in flight and drops the pooled connections, so a caller can move the file
    /// aside.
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

    // Moves the database or its sidecars aside with the store suspended.
    private async Task QuarantineAsync(Action<string> moveAside, CancellationToken ct)
    {
        var suspension = await _gate.SuspendAsync(ct).ConfigureAwait(false);
        await using (suspension.ConfigureAwait(false))
        {
            ClearPoolCore();
            moveAside(_databasePath);
        }
    }

    // Opens a configured connection under a work slot held until the lease is disposed.
    private async Task<ConnectionLease> LeaseAsync(CancellationToken ct)
    {
        await _gate.EnterAsync(ct).ConfigureAwait(false);
        try
        {
            var connection = await OpenAsync(ct).ConfigureAwait(false);
            return new ConnectionLease(_gate, connection);
        }
        catch (Exception)
        {
            _gate.Leave();
            throw;
        }
    }

    // Opens the store, quarantining a corrupt file in two steps. Never throws: a failure is recorded and the
    // next batch tries again.
    private async Task<bool> OpenOrRecreateAsync(CancellationToken ct)
    {
        try
        {
            await InitializeCoreAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (IsHeld(ex))
        {
            RecordFailure(ex);
            return false;
        }
        catch (SqliteException ex)
        {
            await SetAsideAsync(CorruptQuarantine.MoveAsideSidecars, _databasePath + "-wal", $"the log database could not be opened ({ex.Message}); its transaction files were set aside next to it, so the latest events they held are only there", ct).ConfigureAwait(false);
        }

        try
        {
            await InitializeCoreAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (SqliteException ex) when (IsHeld(ex))
        {
            RecordFailure(ex);
            return false;
        }
        catch (SqliteException ex)
        {
            await SetAsideAsync(CorruptQuarantine.MoveAside, _databasePath, $"the log database was damaged ({ex.Message}) and was set aside next to it; a new one was started, so the earlier events are only in the set-aside copy", ct).ConfigureAwait(false);
        }

        try
        {
            await InitializeCoreAsync(ct).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex)
        {
            RecordFailure(ex);
            return false;
        }
    }

    // A database another connection holds is busy, not damaged.
    private static bool IsHeld(SqliteException ex)
    {
        return ex.SqliteErrorCode is SqliteBusy or SqliteLocked;
    }

    // Moves files aside with the store suspended and leaves a line about it in the log when the probed one held anything.
    private async Task SetAsideAsync(Action<string> moveAside, string probe, string notice, CancellationToken ct)
    {
        var present = new FileInfo(probe) is { Exists: true, Length: > 0 };
        await QuarantineAsync(moveAside, ct).ConfigureAwait(false);
        if (present)
        {
            AppendAgent(DateTimeOffset.Now.ToUnixTimeMilliseconds(), WarningLevelId, null, notice);
        }
    }

    // Fails the open as damaged when the file's structure does not hold together.
    private static async Task VerifyAsync(SqliteConnection connection, CancellationToken ct)
    {
        var check = connection.CreateCommand();
        await using (check.ConfigureAwait(false))
        {
            check.CommandText = "PRAGMA quick_check(1);";
            var verdict = await check.ExecuteScalarAsync(ct).ConfigureAwait(false) as string;
            if (!string.Equals(verdict, "ok", StringComparison.Ordinal))
            {
                throw new SqliteException($"the file's structure is damaged: {verdict?.ReplaceLineEndings(" ")}", SqliteCorrupt);
            }
        }
    }

    private async Task InitializeCoreAsync(CancellationToken ct)
    {
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var wal = connection.CreateCommand();
            await using (wal.ConfigureAwait(false))
            {
                wal.CommandText = "PRAGMA journal_mode=WAL;";
                await wal.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }

            if (_verify)
            {
                await VerifyAsync(connection, ct).ConfigureAwait(false);
            }

            await EnableIncrementalVacuumAsync(connection, ct).ConfigureAwait(false);

            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText =
                    """
                    CREATE TABLE IF NOT EXISTS log_levels (
                        id   INTEGER PRIMARY KEY,
                        name TEXT NOT NULL UNIQUE
                    );

                    INSERT OR IGNORE INTO log_levels (id, name) VALUES
                        (1, 'VRB'), (2, 'DBG'), (3, 'INF'), (4, 'WRN'), (5, 'ERR'), (6, 'FTL');

                    CREATE TABLE IF NOT EXISTS ageo (
                        id       INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts       INTEGER NOT NULL,
                        level_id INTEGER NOT NULL REFERENCES log_levels(id),
                        source   TEXT,
                        msg      TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS dns (
                        id       INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts       INTEGER NOT NULL,
                        level_id INTEGER NOT NULL REFERENCES log_levels(id),
                        source   TEXT,
                        msg      TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS routes (
                        id  INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts  INTEGER NOT NULL,
                        msg TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS checks (
                        id  INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts  INTEGER NOT NULL,
                        msg TEXT NOT NULL
                    );

                    CREATE TABLE IF NOT EXISTS probe (
                        id  INTEGER PRIMARY KEY AUTOINCREMENT,
                        ts  INTEGER NOT NULL,
                        msg TEXT NOT NULL
                    );
                    """;
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }
    }

    /// <summary>
    /// Queues a leveled agent-log row. Never blocks and never throws (logging must not break the caller).
    /// </summary>
    public void AppendAgent(long unixMs, int levelId, string? source, string message)
    {
        _queue.Writer.TryWrite(new Pending(AgentTable, unixMs, levelId, source, message));
    }

    /// <summary>
    /// Queues a leveled resolver-log row.
    /// </summary>
    public void AppendDns(long unixMs, int levelId, string? source, string message)
    {
        _queue.Writer.TryWrite(new Pending(DnsTable, unixMs, levelId, source, message));
    }

    /// <summary>
    /// Queues a levelless routing-log row.
    /// </summary>
    public void AppendRoute(long unixMs, string message)
    {
        _queue.Writer.TryWrite(new Pending(RoutesTable, unixMs, 0, null, message));
    }

    /// <summary>
    /// Queues one diagnostic run; the whole rendered report is the row, and no capture floor applies to it - a
    /// check is run by hand and its answer is what support reads first.
    /// </summary>
    public void AppendCheck(long unixMs, string message)
    {
        _queue.Writer.TryWrite(new Pending(ChecksTable, unixMs, 0, null, message));
    }

    /// <summary>
    /// Queues one target probe; like a check it is run by hand and no capture floor applies to it.
    /// </summary>
    public void AppendProbe(long unixMs, string message)
    {
        _queue.Writer.TryWrite(new Pending(ProbeTable, unixMs, 0, null, message));
    }

    /// <summary>
    /// Whether the rows of a table carry a level and a source.
    /// </summary>
    public static bool IsLeveled(string table)
    {
        return table is AgentTable or DnsTable;
    }

    /// <summary>
    /// Reads a window of rows newest-first: the live tail when beforeId is null, otherwise rows with id below
    /// it (page older). minLevelId (leveled tables) hides rows less severe than it; search matches message or source.
    /// A valid tail cursor returns only newer rows.
    /// </summary>
    public async Task<LogPage> QueryAsync(
        string table,
        long? beforeId,
        int limit,
        int? minLevelId,
        string? search,
        CancellationToken ct = default,
        LogTail? tail = null)
    {
        var name = Validate(table);
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            using var transaction = tail is not null && beforeId is null ? connection.BeginTransaction(deferred: true) : null;
            var older = transaction is not null && tail is { } known
                ? await FindTailHistoryAsync(connection, transaction, name, known, minLevelId, search, ct).ConfigureAwait(false)
                : null;
            var afterId = older.HasValue ? tail?.NewestId : null;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.Transaction = transaction;
                var (from, columns) = Projection(name);
                var where = BuildFilter(command, name, beforeId, minLevelId, search, afterId);

                // One row past the limit tells us whether older content exists without a second count query.
                command.CommandText = $"SELECT {columns} FROM {from}{where} ORDER BY {IdColumn(name)} DESC LIMIT $limit;";
                command.Parameters.AddWithValue("$limit", limit + 1);

                var rows = new List<LogRow>(limit + 1);
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        rows.Add(ReadRow(reader));
                    }
                }

                var hasOlder = rows.Count > limit;
                if (hasOlder)
                {
                    rows.RemoveAt(rows.Count - 1);
                }

                return new LogPage(rows, hasOlder || older == true, older.HasValue);
            }
        }
    }

    private static async Task<bool?> FindTailHistoryAsync(
        SqliteConnection connection,
        SqliteTransaction transaction,
        string table,
        LogTail tail,
        int? minLevelId,
        string? search,
        CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.Transaction = transaction;
            var (from, _) = Projection(table);
            var older = BuildFilter(command, table, tail.OldestId, minLevelId, search);
            command.CommandText =
                $"""
                SELECT CASE
                    WHEN NOT EXISTS (SELECT 1 FROM {table} WHERE id = $before)
                      OR NOT EXISTS (SELECT 1 FROM {table} WHERE id = $newest) THEN NULL
                    ELSE EXISTS (SELECT 1 FROM {from}{older})
                END;
                """;
            command.Parameters.AddWithValue("$newest", tail.NewestId);
            var value = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
            return value is long exists ? exists != 0 : null;
        }
    }

    /// <summary>
    /// Counts rows matching the given level/search filter (used for the search match summary).
    /// </summary>
    public async Task<int> CountAsync(string table, int? minLevelId, string? search, CancellationToken ct = default)
    {
        var name = Validate(table);
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                var (from, _) = Projection(name);
                var where = BuildFilter(command, name, beforeId: null, minLevelId, search);
                command.CommandText = $"SELECT COUNT(*) FROM {from}{where};";
                var result = await command.ExecuteScalarAsync(ct).ConfigureAwait(false);
                return result is long count ? (int)Math.Min(count, int.MaxValue) : 0;
            }
        }
    }

    /// <summary>
    /// Destinations the probe journal already carries, newest first: what was measured once is what the field
    /// offers next time, whatever the routing puts a name to.
    /// </summary>
    public async Task<IReadOnlyList<string>> ListProbeTargetsAsync(int limit, CancellationToken ct = default)
    {
        await FlushAsync(ct).ConfigureAwait(false);
        var found = new List<string>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = $"SELECT msg FROM {ProbeTable} ORDER BY id DESC LIMIT $limit;";
                command.Parameters.AddWithValue("$limit", Math.Clamp(limit, 1, 2000));
                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        var target = TargetOf(reader.IsDBNull(0) ? string.Empty : reader.GetString(0));
                        if (target.Length > 0 && seen.Add(target))
                        {
                            found.Add(target);
                        }
                    }
                }
            }
        }

        return found;
    }

    // The destination a rendered probe opens with: "probe <target> over <path> at <time>".
    private static string TargetOf(string message)
    {
        var end = message.IndexOf('\n');
        var head = (end >= 0 ? message[..end] : message).Split(' ', StringSplitOptions.RemoveEmptyEntries);
        return head.Length > 2 && head[0] == "probe" ? head[1] : string.Empty;
    }

    /// <summary>
    /// Empties one table; the growing key keeps advancing (ids are never reused).
    /// </summary>
    public async Task ClearAsync(string table, CancellationToken ct = default)
    {
        var name = Validate(table);
        await FlushAsync(ct).ConfigureAwait(false);
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.CommandText = $"DELETE FROM {name};";
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
        }

        NotifyChanged(name);
    }

    /// <summary>
    /// Drops the oldest rows past maxRows so a table stays bounded; returns how many were removed.
    /// </summary>
    public async Task<int> PruneAsync(string table, int maxRows, CancellationToken ct = default)
    {
        var name = Validate(table);
        if (maxRows <= 0)
        {
            return 0;
        }

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                // Keep the newest maxRows by id; delete everything at or below the cutoff.
                command.CommandText =
                    $"""
                    DELETE FROM {name} WHERE id <= (
                        SELECT id FROM {name} ORDER BY id DESC LIMIT 1 OFFSET $keep
                    );
                    """;
                command.Parameters.AddWithValue("$keep", maxRows);
                var removed = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (removed > 0)
                {
                    NotifyChanged(name);
                    await ReleaseFreePagesAsync(connection, ct).ConfigureAwait(false);
                }

                return removed;
            }
        }
    }

    /// <summary>
    /// Moves the agent-log rows of the named sources into the resolver log, oldest first; returns how many moved.
    /// </summary>
    public async Task<int> MoveToDnsAsync(IReadOnlyCollection<string> sources, CancellationToken ct = default)
    {
        if (sources.Count == 0)
        {
            return 0;
        }

        await FlushAsync(ct).ConfigureAwait(false);
        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var moved = await MoveRowsAsync(connection, sources, ct).ConfigureAwait(false);
            if (moved > 0)
            {
                _appended?.Invoke(DnsTable, moved);
                await ReleaseFreePagesAsync(connection, ct).ConfigureAwait(false);
            }

            return moved;
        }
    }

    // Copies the rows of the sources into the resolver log and drops them from the agent log in one transaction.
    private static async Task<int> MoveRowsAsync(SqliteConnection connection, IReadOnlyCollection<string> sources, CancellationToken ct)
    {
        var transaction = (SqliteTransaction)await connection.BeginTransactionAsync(ct).ConfigureAwait(false);
        await using (transaction.ConfigureAwait(false))
        {
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                command.Transaction = transaction;
                var names = new List<string>(sources.Count);
                foreach (var source in sources)
                {
                    var name = $"$source{names.Count}";
                    names.Add(name);
                    command.Parameters.AddWithValue(name, source);
                }

                var list = string.Join(", ", names);
                command.CommandText =
                    $"INSERT INTO {DnsTable} (ts, level_id, source, msg) SELECT ts, level_id, source, msg FROM {AgentTable} WHERE source IN ({list}) ORDER BY id;";
                var moved = await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                if (moved > 0)
                {
                    command.CommandText = $"DELETE FROM {AgentTable} WHERE source IN ({list});";
                    await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                }

                await transaction.CommitAsync(ct).ConfigureAwait(false);
                return moved;
            }
        }
    }

    // Pages a delete frees are handed back to the file only in this mode, and the mode itself is stored in the
    // file header: a database created without it keeps growing to its high-water mark until it is rebuilt once.
    private static async Task EnableIncrementalVacuumAsync(SqliteConnection connection, CancellationToken ct)
    {
        var read = connection.CreateCommand();
        await using (read.ConfigureAwait(false))
        {
            read.CommandText = "PRAGMA auto_vacuum;";
            if (await read.ExecuteScalarAsync(ct).ConfigureAwait(false) is long mode && mode == AutoVacuumIncremental)
            {
                return;
            }
        }

        var rebuild = connection.CreateCommand();
        await using (rebuild.ConfigureAwait(false))
        {
            rebuild.CommandText = "PRAGMA auto_vacuum=incremental; VACUUM;";
            try
            {
                await rebuild.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                // Another process holds the file: the rebuild is not worth failing startup over, and a caller
                // that treats a SqliteException here as corruption would quarantine an intact log.
            }
        }
    }

    // Hands the pages freed by a prune back to the file system.
    private static async Task ReleaseFreePagesAsync(SqliteConnection connection, CancellationToken ct)
    {
        var command = connection.CreateCommand();
        await using (command.ConfigureAwait(false))
        {
            command.CommandText = "PRAGMA incremental_vacuum;";
            try
            {
                await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
            }
            catch (SqliteException)
            {
                // The rows are already gone; the space returns on the next prune.
            }
        }
    }

    /// <summary>
    /// Streams every row of a table oldest-first through format into a text file at path.
    /// </summary>
    public async Task ExportAsync(string table, string path, Func<LogRow, string> format, CancellationToken ct = default)
    {
        var writer = new StreamWriter(path, append: false);
        await using (writer.ConfigureAwait(false))
        {
            await WriteAllAsync(table, writer, format, ct).ConfigureAwait(false);
        }
    }

    /// <summary>
    /// Renders every row of a table oldest-first through format into a single string.
    /// </summary>
    public async Task<string> RenderAsync(string table, Func<LogRow, string> format, CancellationToken ct = default)
    {
        var buffer = new StringBuilder();
        var writer = new StringWriter(buffer);
        await using (writer.ConfigureAwait(false))
        {
            await WriteAllAsync(table, writer, format, ct).ConfigureAwait(false);
        }

        return buffer.ToString();
    }

    // Streams a table oldest-first through format into writer.
    private async Task WriteAllAsync(string table, TextWriter writer, Func<LogRow, string> format, CancellationToken ct)
    {
        var name = Validate(table);
        await FlushAsync(ct).ConfigureAwait(false);

        var lease = await LeaseAsync(ct).ConfigureAwait(false);
        await using (lease.ConfigureAwait(false))
        {
            var connection = lease.Connection;
            var command = connection.CreateCommand();
            await using (command.ConfigureAwait(false))
            {
                var (from, columns) = Projection(name);
                command.CommandText = $"SELECT {columns} FROM {from} ORDER BY {IdColumn(name)} ASC;";

                var reader = await command.ExecuteReaderAsync(ct).ConfigureAwait(false);
                await using (reader.ConfigureAwait(false))
                {
                    while (await reader.ReadAsync(ct).ConfigureAwait(false))
                    {
                        await writer.WriteLineAsync(format(ReadRow(reader))).ConfigureAwait(false);
                    }
                }
            }
        }
    }

    /// <summary>
    /// Waits until the currently-queued rows are written.
    /// </summary>
    public async Task FlushAsync(CancellationToken ct = default)
    {
        var barrier = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);

        // An empty-table sentinel carrying the barrier: the writer completes it once its own sentinel is reached.
        _queue.Writer.TryWrite(new Pending(string.Empty, 0, 0, null, string.Empty, barrier));

        using (ct.Register(() => barrier.TrySetCanceled(ct)))
        {
            await barrier.Task.ConfigureAwait(false);
        }
    }

    private async Task WriteLoopAsync(CancellationToken ct)
    {
        var reader = _queue.Reader;
        while (await WaitToReadAsync(reader, ct).ConfigureAwait(false))
        {
            var batch = new List<Pending>();
            var barriers = new List<TaskCompletionSource>();
            while (reader.TryRead(out var item))
            {
                if (item.Table.Length == 0)
                {
                    if (item.Flush is not null)
                    {
                        barriers.Add(item.Flush);
                    }

                    continue;
                }

                batch.Add(item);
            }

            if (batch.Count > 0)
            {
                // Already dequeued: write with None so shutdown cannot cancel mid-batch and drop it.
                await WriteBatchAsync(batch, CancellationToken.None).ConfigureAwait(false);
            }

            // Complete only the barriers read this drain: rows queued before each are now in the written batch.
            foreach (var barrier in barriers)
            {
                barrier.TrySetResult();
            }
        }

        // Drain remaining rows on shutdown so nothing queued is lost.
        var tail = new List<Pending>();
        var tailBarriers = new List<TaskCompletionSource>();
        while (reader.TryRead(out var item))
        {
            if (item.Table.Length > 0)
            {
                tail.Add(item);
            }
            else if (item.Flush is not null)
            {
                tailBarriers.Add(item.Flush);
            }
        }

        if (tail.Count > 0)
        {
            await WriteBatchAsync(tail, CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var barrier in tailBarriers)
        {
            barrier.TrySetResult();
        }
    }

    private static async Task<bool> WaitToReadAsync(ChannelReader<Pending> reader, CancellationToken ct)
    {
        try
        {
            return await reader.WaitToReadAsync(ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return false;
        }
    }

    private async Task WriteBatchAsync(IReadOnlyList<Pending> batch, CancellationToken ct)
    {
        // The database is gone when another process quarantined it: a connection opened before that still
        // writes, into the file under its new name, and every row from here on would be lost with it.
        if (File.Exists(_databasePath) && await TryWriteBatchAsync(batch, ct).ConfigureAwait(false))
        {
            NotifyWritten(batch);
            return;
        }

        _failure ??= "the log database was replaced or refused a write";
        if (!await OpenOrRecreateAsync(ct).ConfigureAwait(false))
        {
            return;
        }

        if (await TryWriteBatchAsync(batch, ct).ConfigureAwait(false))
        {
            NotifyWritten(batch);
            ReportRecovery();
        }
    }

    private void NotifyWritten(IReadOnlyList<Pending> batch)
    {
        if (_changed is null && _appended is null && Changed is null)
        {
            return;
        }

        var writes = new Dictionary<string, int>(StringComparer.Ordinal);
        foreach (var row in batch)
        {
            writes[row.Table] = writes.GetValueOrDefault(row.Table) + 1;
        }

        foreach (var (table, count) in writes)
        {
            NotifyChanged(table);
            _appended?.Invoke(table, count);
        }
    }

    private void NotifyChanged(string table)
    {
        _changed?.Invoke(table);
        Changed?.Invoke(table);
    }

    // Records that the store cannot be written to, where it is still readable once the log itself is not.
    private void RecordFailure(Exception ex)
    {
        _failure = ex.Message;
        try
        {
            File.WriteAllText(_databasePath + FailureSuffix, $"{DateTimeOffset.Now:O} {ex}");
        }
        catch (Exception)
        {
            // Nowhere to report to; the flag still marks the gap for a caller that asks.
        }
    }

    // Marks the gap in the log itself the moment writing comes back.
    private void ReportRecovery()
    {
        if (_failure is not { } reason)
        {
            return;
        }

        _failure = null;
        try
        {
            File.Delete(_databasePath + FailureSuffix);
        }
        catch (Exception)
        {
            // The note outliving the failure is harmless.
        }

        AppendAgent(
            DateTimeOffset.Now.ToUnixTimeMilliseconds(),
            WarningLevelId,
            null,
            $"the log database was opened again after it stopped taking rows ({reason}); the events from that window are lost");
    }

    private async Task<bool> TryWriteBatchAsync(IReadOnlyList<Pending> batch, CancellationToken ct)
    {
        try
        {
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

                        foreach (var row in batch)
                        {
                            command.Parameters.Clear();
                            command.Parameters.AddWithValue("$ts", row.UnixMs);
                            command.Parameters.AddWithValue("$msg", row.Message);
                            if (IsLeveled(row.Table))
                            {
                                command.CommandText = $"INSERT INTO {row.Table} (ts, level_id, source, msg) VALUES ($ts, $level, $source, $msg);";
                                command.Parameters.AddWithValue("$level", row.LevelId);
                                command.Parameters.AddWithValue("$source", (object?)row.Source ?? DBNull.Value);
                            }
                            else if (row.Table == RoutesTable)
                            {
                                command.CommandText = "INSERT INTO routes (ts, msg) VALUES ($ts, $msg);";
                            }
                            else if (row.Table == ChecksTable)
                            {
                                command.CommandText = "INSERT INTO checks (ts, msg) VALUES ($ts, $msg);";
                            }
                            else if (row.Table == ProbeTable)
                            {
                                command.CommandText = "INSERT INTO probe (ts, msg) VALUES ($ts, $msg);";
                            }
                            else
                            {
                                continue;
                            }

                            await command.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
                        }
                    }

                    await transaction.CommitAsync(ct).ConfigureAwait(false);
                }
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            // A log must not break the writer loop; the caller reopens the database and tries once more.
            return false;
        }
    }

    private async Task<SqliteConnection> OpenAsync(CancellationToken ct)
    {
        var connection = new SqliteConnection(_connectionString);
        await connection.OpenAsync(ct).ConfigureAwait(false);
        var busy = connection.CreateCommand();
        await using (busy.ConfigureAwait(false))
        {
            busy.CommandText = "PRAGMA busy_timeout=3000;";
            await busy.ExecuteNonQueryAsync(ct).ConfigureAwait(false);
        }

        return connection;
    }

    // The FROM clause and the fixed 5-column projection (id, ts, level, source, msg) for a table; the levelless
    // tables have no level/source, so those columns come back NULL and ReadRow yields nulls for them.
    private static (string From, string Columns) Projection(string table)
    {
        return IsLeveled(table)
            ? ($"{table} a JOIN log_levels l ON a.level_id = l.id", "a.id, a.ts, l.name, a.source, a.msg")
            : (table, "id, ts, NULL, NULL, msg");
    }

    // Qualified id column for ORDER BY / cursor: aliased in the leveled join, bare for the rest.
    private static string IdColumn(string table)
    {
        return IsLeveled(table) ? "a.id" : "id";
    }

    // Appends a WHERE clause for the id cursor, min-severity (leveled tables), and search substring; binds parameters.
    private static string BuildFilter(
        SqliteCommand command,
        string table,
        long? beforeId,
        int? minLevelId,
        string? search,
        long? afterId = null)
    {
        var leveled = IsLeveled(table);
        var idCol = IdColumn(table);
        var msgCol = leveled ? "a.msg" : "msg";

        var clauses = new List<string>();
        if (beforeId is { } cursor)
        {
            clauses.Add($"{idCol} < $before");
            command.Parameters.AddWithValue("$before", cursor);
        }

        if (afterId is { } since)
        {
            clauses.Add($"{idCol} > $after");
            command.Parameters.AddWithValue("$after", since);
        }

        if (leveled && minLevelId is { } min)
        {
            clauses.Add("a.level_id >= $minlevel");
            command.Parameters.AddWithValue("$minlevel", min);
        }

        if (!string.IsNullOrEmpty(search))
        {
            var like = leveled
                ? $"({msgCol} LIKE $q ESCAPE '\\' OR a.source LIKE $q ESCAPE '\\')"
                : $"{msgCol} LIKE $q ESCAPE '\\'";
            clauses.Add(like);
            command.Parameters.AddWithValue("$q", $"%{EscapeLike(search)}%");
        }

        return clauses.Count == 0 ? string.Empty : " WHERE " + string.Join(" AND ", clauses);
    }

    private static string EscapeLike(string value)
    {
        return value.Replace("\\", "\\\\").Replace("%", "\\%").Replace("_", "\\_");
    }

    private static LogRow ReadRow(SqliteDataReader reader)
    {
        return new LogRow(
            reader.GetInt64(0),
            reader.GetInt64(1),
            reader.IsDBNull(2) ? null : reader.GetString(2),
            reader.IsDBNull(3) ? null : reader.GetString(3),
            reader.GetString(4));
    }

    private static string Validate(string table)
    {
        return table is AgentTable or DnsTable or RoutesTable or ChecksTable or ProbeTable
            ? table
            : throw new ArgumentException($"unknown log table: {table}", nameof(table));
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        _queue.Writer.TryComplete();
        _shutdown.Cancel();
        try
        {
            _writerLoop?.Wait(TimeSpan.FromSeconds(5));
        }
        catch (Exception ex) when (ex is AggregateException or OperationCanceledException)
        {
        }

        _shutdown.Dispose();
    }
}
