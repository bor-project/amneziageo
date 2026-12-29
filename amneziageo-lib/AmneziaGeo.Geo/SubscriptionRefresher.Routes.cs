using AmneziaGeo.Decl;

namespace AmneziaGeo.Geo;

public sealed partial class SubscriptionRefresher
{
    private static bool CurrentRoutes(PersonalItem item, PersonalProfileState access)
    {
        if (item.Routes is null)
        {
            return access.RoutePayload.Length == 0;
        }

        var saved = OfferedRoutes.Decode(access.RoutePayload);
        return item.Routes.Matches(saved);
    }

    private static async Task<string> ReadRoutesAsync(
        PersonalRun run,
        PersonalItem item,
        PersonalProfileState? access,
        CancellationToken ct)
    {
        var policy = item.Routes;
        var prior = access?.RoutePayload ?? string.Empty;
        if (policy is null)
        {
            return access?.Generation == item.Generation ? prior : string.Empty;
        }

        var saved = OfferedRoutes.Decode(prior);
        if (access?.Generation == item.Generation && saved is not null)
        {
            if (saved.Updated > policy.Updated)
            {
                throw StaleSnapshot();
            }

            if (policy.Matches(saved))
            {
                return prior;
            }

            if (saved.Revision == policy.Revision && saved.Source == policy.Source && saved.State == policy.State)
            {
                var current = saved with { Updated = policy.Updated };
                return current.Encode();
            }
        }

        if (!policy.Compact)
        {
            var embedded = policy.Content() ?? throw InvalidSnapshot();
            return embedded.Encode();
        }

        var bytes = await run.Client.RoutesAsync(item, ct).ConfigureAwait(false);
        var payload = StrictUtf8.GetString(bytes);
        var routes = OfferedRoutes.Decode(payload);
        if (routes is null || !policy.Matches(routes))
        {
            throw InvalidSnapshot();
        }

        ct.ThrowIfCancellationRequested();
        return routes.Encode();
    }

    private async Task RoutesChangedAsync(
        PersonalRun run,
        string name,
        CancellationToken ct,
        bool settingsChanged = false)
    {
        if (!run.Changed.Contains(name))
        {
            run.Changed.Add(name);
        }

        if (!run.Reconnect.Contains(name)
            && (settingsChanged || await RouteApplication.AffectsTunnelAsync(store, name, ct).ConfigureAwait(false)))
        {
            run.Reconnect.Add(name);
        }
    }
}
