using AmneziaGeo.Decl;

namespace AmneziaGeo.Windows.App;

internal sealed record UpdateCheckTarget(
    string Channel,
    UpdateRoute Selection,
    IReadOnlyList<UpdateRoute> Routes,
    long Revision);

internal sealed class UpdateCheckSchedule
{
    internal static readonly TimeSpan Interval = TimeSpan.FromHours(6);
    internal static readonly TimeSpan WindowMaxAge = TimeSpan.FromHours(1);
    internal static readonly TimeSpan RetryDelay = TimeSpan.FromMinutes(5);

    private readonly TimeProvider _time;
    private UpdateCheckTarget? _target;
    private long _checkedAt;
    private bool _succeeded;

    /// <summary>
    /// ctor
    /// </summary>
    internal UpdateCheckSchedule(TimeProvider time)
    {
        _time = time;
    }

    internal TimeSpan Remaining(UpdateCheckTarget target, TimeSpan maxAge)
    {
        if (_target is not { } last || last.Revision != target.Revision ||
            last.Channel != target.Channel || last.Selection != target.Selection ||
            !last.Routes.SequenceEqual(target.Routes))
        {
            return TimeSpan.Zero;
        }

        var interval = !_succeeded && maxAge == WindowMaxAge ? RetryDelay : maxAge;
        var remaining = interval - _time.GetElapsedTime(_checkedAt);
        return remaining > TimeSpan.Zero ? remaining : TimeSpan.Zero;
    }

    internal void Complete(UpdateCheckTarget target, bool succeeded)
    {
        _target = target;
        _checkedAt = _time.GetTimestamp();
        _succeeded = succeeded;
    }
}
