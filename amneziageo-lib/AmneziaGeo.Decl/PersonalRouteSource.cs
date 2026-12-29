namespace AmneziaGeo.Decl;

public interface IPersonalRouteSource
{
    Task<SubscriptionMember?> RouteMemberAsync(string config, CancellationToken ct);
}

public static class PersonalRouteSource
{
    public static async Task<SubscriptionMember?> FindAsync(
        IStateStore store,
        string config,
        CancellationToken ct)
    {
        if (store is IPersonalRouteSource source)
        {
            return await source.RouteMemberAsync(config, ct).ConfigureAwait(false);
        }

        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        return members.FirstOrDefault(row => row.ConfigName == config && row.Profile?.Personal is not null
            && (row.Present || row.Profile.Personal.InstallingHash.Length > 0));
    }
}
