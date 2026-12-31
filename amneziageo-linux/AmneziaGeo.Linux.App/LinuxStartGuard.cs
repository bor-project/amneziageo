using AmneziaGeo.Decl;
using AmneziaGeo.Geo;

namespace AmneziaGeo.Linux.App;

internal static class LinuxStartGuard
{
    public static async Task<bool> EnsureAsync(
        IStateStore store,
        ServerOffers offers,
        string name,
        Func<Task<bool>> install,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (offers.Importing(name))
        {
            return await install().ConfigureAwait(false);
        }

        var text = await store.GetConfigTextAsync(name, ct).ConfigureAwait(false);
        if (text is null)
        {
            return true;
        }

        var transport = await store.GetConfigTransportAsync(name, ct).ConfigureAwait(false);
        var offer = await offers.OfferAsync(name, text, ct).ConfigureAwait(false);
        var settings = ClientProfileSettings.Resolve(name, text, transport, null, offer);
        var hold = settings.Transport?.HoldTraffic ?? true;
        var required = hold || await offers.NeedsRouteHoldAsync(name, text, ct).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return !required || await install().ConfigureAwait(false);
    }
}
