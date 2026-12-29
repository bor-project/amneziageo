using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class ServerOffers
{
    public async Task<IpcAck> RoutesAsync(
        IReadOnlyList<string> args,
        Func<string, Task> changed,
        Func<IpcCommand, Task<IpcAck>> refresh,
        CancellationToken ct,
        Func<string, string?>? read = null)
    {
        if (args.Count is < 1 or > 2 || string.IsNullOrWhiteSpace(args[0]) || args.Count == 2 && args[1] != "routes")
        {
            return new IpcAck(false, string.Empty);
        }

        var config = args[0];
        var text = read is null ? await _store.GetConfigTextAsync(config, ct).ConfigureAwait(false) : read(config);
        if (text is null)
        {
            return new IpcAck(false, string.Empty);
        }

        if (args.Count == 2)
        {
            var owner = await PersonalRouteSource.FindAsync(_store, config, ct).ConfigureAwait(false);
            if (owner is not null)
            {
                var arguments = new[] { owner.Subscription, owner.MemberId };
                var request = new IpcCommand(IpcContract.OpRetrySubscriptionProfile, arguments);
                var ack = await refresh(request).ConfigureAwait(false);
                if (!ack.Ok)
                {
                    return ack;
                }

                text = read is null ? await _store.GetConfigTextAsync(config, ct).ConfigureAwait(false) : read(config);
            }
            else
            {
                await AskOneAsync(config, text, changed, true, ct).ConfigureAwait(false);
            }
        }

        var offer = await OfferAsync(config, text, ct).ConfigureAwait(false);
        var routes = offer.Routes;
        if (RouteApplication.Current(_store, config) is not null || IsLoading(config))
        {
            routes = OfferedRoutes.Waiting();
        }

        var view = ServerOffer.None.WithRoutes(routes);
        var message = OfferReply.Render(config, view);
        return new IpcAck(true, message);
    }

    private bool IsLoading(string config)
    {
        lock (_lock)
        {
            return _loads.Keys.Any(key => key.Config == config);
        }
    }
}
