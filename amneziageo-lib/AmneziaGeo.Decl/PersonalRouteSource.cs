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
        var member = await FindProfileAsync(store, config, ct).ConfigureAwait(false);
        return member?.Profile?.Personal is not null ? member : null;
    }

    public static bool HasProfile(SubscriptionMember row) =>
        row.Profile?.Personal is { } state ? row.Present || state.InstallingHash.Length > 0
            : row is { Present: true, Profile.RoutePayload.Length: > 0 }
                or { Present: true, Profile.PresetIds.Length: > 0 }
                or { Present: true, Issuer.Length: 0, Profile.NativeSettings.Length: > 0 };

    public static async Task<SubscriptionMember?> FindProfileAsync(
        IStateStore store,
        string config,
        CancellationToken ct)
    {
        if (store is IPersonalRouteSource source)
        {
            return await source.RouteMemberAsync(config, ct).ConfigureAwait(false);
        }

        var members = await store.ListSubscriptionMembersAsync(null, ct).ConfigureAwait(false);
        return members.FirstOrDefault(row => row.ConfigName == config && HasProfile(row));
    }
}
