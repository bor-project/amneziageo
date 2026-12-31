using AmneziaGeo.Ipc.Fleet;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// One tunnel of the set while it is up: what it was raised on the hook for, its own state and the task driving it.
/// </summary>
internal sealed class FleetMember(string name, TunnelDuties duties, long stamp, AgentControl control, CancellationTokenSource stop, Task run)
{
    /// <summary>
    /// The configuration it runs.
    /// </summary>
    public string Name => name;

    /// <summary>
    /// What it was raised on the hook for.
    /// </summary>
    public TunnelDuties Duties { get; private set; } = duties;

    internal uint PromotionPid { get; private set; }
    internal uint PromotedPid { get; private set; }

    internal void PreparePromotion(uint pid)
    {
        Duties = TunnelDuties.Sole;
        PromotionPid = pid;
    }

    internal void ConfirmPromotion()
    {
        if (PromotionPid != 0)
        {
            PromotedPid = PromotionPid;
            PromotionPid = 0;
        }
    }

    internal void Demote(uint pid)
    {
        Duties = TunnelDuties.None;
        PromotedPid = 0;
        Control.Promotion.Demote(pid);
    }

    /// <summary>
    /// The rule addresses it carries.
    /// </summary>
    public long Stamp { get; private set; } = stamp;

    /// <summary>
    /// Remembers the rule addresses it has taken up while running.
    /// </summary>
    public void Took(long taken)
    {
        Stamp = taken;
    }

    /// <summary>
    /// Its own connection state.
    /// </summary>
    public AgentControl Control => control;

    /// <summary>
    /// Ends its supervisor.
    /// </summary>
    public CancellationTokenSource Stop => stop;

    /// <summary>
    /// The supervisor's task.
    /// </summary>
    public Task Run => run;
}
