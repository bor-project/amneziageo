using AmneziaGeo.Dal;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Signals accumulated journal writes to the agent.
/// </summary>
internal sealed class LogRetentionSignal
{
    internal const string ChangeName = @"Global\AmneziaGeo.Journal.Retention.Changed";
    private const int LogBatchSize = 250;
    private const int DiagnosticBatchSize = 10;

    private readonly object _sync = new();
    private int _logWrites;
    private int _diagnosticWrites;

    /// <summary>
    /// ctor
    /// </summary>
    public LogRetentionSignal(string name)
    {
        Name = name;
    }

    internal string Name { get; }

    internal void OnAppended(string table, int count)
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

        SettingChangeSignal.Notify(Name);
    }
}
