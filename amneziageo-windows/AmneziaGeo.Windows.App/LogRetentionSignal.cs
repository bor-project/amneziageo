using AmneziaGeo.Dal;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Signals accumulated journal writes to the agent.
/// </summary>
internal sealed class LogRetentionSignal
{
    internal const string ChangeName = @"Global\AmneziaGeo.Journal.Retention.Changed";
    private readonly LogRetentionBatch _batch;

    /// <summary>
    /// ctor
    /// </summary>
    public LogRetentionSignal(string name)
    {
        Name = name;
        _batch = new LogRetentionBatch(() => SettingChangeSignal.Notify(Name));
    }

    internal string Name { get; }

    internal void OnAppended(string table, int count) => _batch.OnAppended(table, count);
}
