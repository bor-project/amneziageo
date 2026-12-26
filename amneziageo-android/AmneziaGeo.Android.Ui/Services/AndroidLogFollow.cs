using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;
using Microsoft.Data.Sqlite;

namespace AmneziaGeo.Android.Ui.Services;

internal sealed class AndroidLogFollow : ILogFollowSession
{
    private static readonly TimeSpan _waitLimit = TimeSpan.FromSeconds(30);
    private readonly AndroidAgentLog _log;
    private readonly object _gate = new();
    private string? _table;
    private TaskCompletionSource? _change;
    private Task? _lastRead;
    private LogFollowQuery? _lastQuery;

    /// <summary>
    /// ctor
    /// </summary>
    public AndroidLogFollow(AndroidAgentLog log)
    {
        _log = log;
        log.Store.Changed += OnChanged;
    }

    public async Task<LogWindow> WaitAsync(LogFollowQuery query, CancellationToken ct)
    {
        var key = query with { OldestId = 0 };
        var signal = Observe(query.Table);
        if (_lastQuery == key && _lastRead == signal)
        {
            try
            {
                await signal.WaitAsync(_waitLimit, ct).ConfigureAwait(false);
            }
            catch (TimeoutException)
            {
            }

            signal = Observe(query.Table);
        }

        var level = SqliteLogStore.IsLeveled(query.Table) ? AndroidAgentLog.MinId(query.Level) : null;
        var search = query.Search.Length == 0 ? null : query.Search;
        var tail = query is { OldestId: > 0, NewestId: > 0 }
            ? new LogTail(query.OldestId, query.NewestId)
            : default(LogTail?);
        var limit = Math.Clamp(query.Limit, 1, 2000);
        try
        {
            var window = await ReadWindowAsync(
                _log, query.Table, null, limit, level, search, tail, ct).ConfigureAwait(false);
            var newest = window.Ids is { Count: > 0 } ids ? ids[0] : window.IsDelta ? query.NewestId : 0;
            _lastQuery = key with { NewestId = newest };
            _lastRead = signal;
            return window;
        }
        catch (SqliteException ex)
        {
            throw new IOException("The journal could not be read", ex);
        }
    }

    internal static async Task<LogWindow> ReadWindowAsync(
        AndroidAgentLog log,
        string table,
        long? beforeId,
        int limit,
        int? level,
        string? search,
        LogTail? tail,
        CancellationToken ct)
    {
        var page = await log.Store.QueryAsync(table, beforeId, limit, level, search, ct, tail).ConfigureAwait(false);
        var rows = page.Rows;
        var matchCount = search is null ? 0 : await log.CountAsync(table, level, search, ct).ConfigureAwait(false);
        return new LogWindow
        {
            Lines = rows.Select(AndroidAgentLog.Render).ToArray(),
            Ids = rows.Select(row => row.Id).ToArray(),
            FirstId = rows.Count == 0 ? 0 : rows[^1].Id,
            IsDelta = page.IsDelta,
            HasOlder = page.HasOlder,
            MatchCount = matchCount
        };
    }

    private Task Observe(string table)
    {
        lock (_gate)
        {
            if (_table != table)
            {
                _change = null;
                _table = table;
            }

            _change ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            return _change.Task;
        }
    }

    private void OnChanged(string table)
    {
        lock (_gate)
        {
            if (_table == table && _change is { } signal)
            {
                _change = null;
                signal.TrySetResult();
            }
        }
    }

    public void Dispose()
    {
        _log.Store.Changed -= OnChanged;
    }
}
