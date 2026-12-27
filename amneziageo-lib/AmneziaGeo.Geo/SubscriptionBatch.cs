using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

internal static class SubscriptionBatch
{
    internal static async Task<bool> ReplaceAsync(
        IStateStore store,
        Subscription? expected,
        Subscription? next,
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after,
        CancellationToken ct)
    {
        if (store is ISubscriptionBatchStore batch)
        {
            return await batch.ReplaceSubscriptionAsync(expected, next, before, after, ct).ConfigureAwait(false);
        }

        var name = expected?.Name ?? next?.Name ?? throw new ArgumentException("Missing subscription");
        var subscriptions = await store.ListSubscriptionsAsync(ct).ConfigureAwait(false);
        var members = await store.ListSubscriptionMembersAsync(name, ct).ConfigureAwait(false);
        if (subscriptions.SingleOrDefault(x => x.Name == name) != expected || !members.SequenceEqual(before))
        {
            return false;
        }

        ct.ThrowIfCancellationRequested();
        try
        {
            await WriteAsync(store, name, next, before, after).ConfigureAwait(false);
            return true;
        }
        catch
        {
            await WriteAsync(store, name, expected, after, before).ConfigureAwait(false);
            throw;
        }
    }

    private static async Task WriteAsync(
        IStateStore store,
        string name,
        Subscription? value,
        IReadOnlyList<SubscriptionMember> before,
        IReadOnlyList<SubscriptionMember> after)
    {
        if (value is null)
        {
            await store.RemoveSubscriptionAsync(name, CancellationToken.None).ConfigureAwait(false);
            return;
        }

        await store.SaveSubscriptionAsync(value, CancellationToken.None).ConfigureAwait(false);
        foreach (var old in before.Where(one => !after.Any(item => item.Remark == one.Remark)))
        {
            await store.RemoveSubscriptionMemberAsync(name, old.Remark, CancellationToken.None).ConfigureAwait(false);
        }

        foreach (var member in after)
        {
            await store.SaveSubscriptionMemberAsync(member, CancellationToken.None).ConfigureAwait(false);
        }
    }
}
