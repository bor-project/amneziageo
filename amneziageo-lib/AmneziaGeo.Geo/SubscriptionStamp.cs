using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public static class SubscriptionStamp
{
    /// <summary>
    /// Отмечает изменения списка подписок и привязок профилей.
    /// </summary>
    public static int Compute(
        IReadOnlyList<Subscription> subscriptions,
        IEnumerable<SubscriptionMember> members)
    {
        var stamp = new HashCode();
        foreach (var source in subscriptions)
        {
            stamp.Add(source.Name);
            stamp.Add(source.Title);
            stamp.Add(source.CheckedAt);
            stamp.Add(source.LinkedAppliedAt);
            stamp.Add(source.IntervalHours);
            stamp.Add(source.Upload);
            stamp.Add(source.Download);
            stamp.Add(source.Total);
            stamp.Add(source.Expires);
            stamp.Add(source.LastError);
            stamp.Add(source.Fault);
            stamp.Add(source.FaultDetail);
            stamp.Add(source.Offered);
            stamp.Add(source.Revision);
            if (source.Personal is { } state)
            {
                stamp.Add(state.State);
                stamp.Add(state.Version);
                stamp.Add(state.AppliedVersion);
                stamp.Add(state.ReportedVersion);
                stamp.Add(state.AppliedAt);
                stamp.Add(state.LastSuccessAt);
                stamp.Add(state.ItemErrors);
                stamp.Add(state.History);
                stamp.Add(state.UsageEnvelope);
                stamp.Add(state.UsageStale);
            }
        }

        foreach (var member in members)
        {
            stamp.Add(member.Subscription);
            stamp.Add(member.ConfigName);
            stamp.Add(member.MemberId);
            stamp.Add(member.Present);
            if (member.Profile?.Personal is { } state)
            {
                stamp.Add(state.Generation);
                stamp.Add(state.Revision);
                stamp.Add(state.PendingRevision);
                stamp.Add(state.Priority);
            }
        }

        return stamp.ToHashCode();
    }
}
