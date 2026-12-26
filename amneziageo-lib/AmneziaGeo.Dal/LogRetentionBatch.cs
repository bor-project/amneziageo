namespace AmneziaGeo.Dal;

/// <summary>
/// Signals accumulated journal writes.
/// </summary>
public sealed class LogRetentionBatch
{
    private const int LogBatchSize = 250;
    private const int DiagnosticBatchSize = 10;

    private readonly object _sync = new();
    private readonly Action _notify;
    private int _logWrites;
    private int _diagnosticWrites;

    /// <summary>
    /// ctor
    /// </summary>
    public LogRetentionBatch(Action notify)
    {
        _notify = notify;
    }

    public void OnAppended(string table, int count)
    {
        var diagnostic = table is SqliteLogStore.ChecksTable or SqliteLogStore.ProbeTable;
        var batchSize = diagnostic ? DiagnosticBatchSize : LogBatchSize;
        lock (_sync)
        {
            ref var writes = ref (diagnostic ? ref _diagnosticWrites : ref _logWrites);
            if (count < batchSize - writes)
            {
                writes += count;
                return;
            }

            writes = 0;
        }

        _notify();
    }
}
