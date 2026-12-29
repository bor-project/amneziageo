using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

public sealed partial class ServerOffers
{
    private static readonly TimeSpan RouteTimeout = TimeSpan.FromSeconds(30);
    private readonly Dictionary<(string Config, long Generation, string Mark), Task<(ServerOffer Offer, bool Bound)>> _loads = [];

    public event Action<string>? RoutesChanged;

    public bool Importing(string name) => RouteApplication.Current(_store, name) is not null;

    public async Task<bool> NeedsRouteHoldAsync(
        string name,
        string? text,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (Importing(name) || OfferedRoutes.Required(text))
        {
            return true;
        }

        var offer = await OfferAsync(name, text, ct).ConfigureAwait(false);
        if (offer.Routes is not null and not { State: "removed" } || Importing(name))
        {
            return true;
        }

        if (!XrayClientProfile.IsConfig(text))
        {
            return false;
        }

        var origin = await XrayOrigin.TargetAsync(_store, name, text, ct).ConfigureAwait(false);
        return origin is SignedXrayTarget || Importing(name);
    }

    public async Task<bool> WaitForImportAsync(string name, CancellationToken ct)
    {
        if (RouteApplication.Current(_store, name) is { } importing)
        {
            try
            {
                await importing.WaitAsync(RouteTimeout, ct).ConfigureAwait(false);
            }
            catch (TimeoutException ex)
            {
                _note?.Invoke($"{name}: route preparation timed out", ex);
                return false;
            }
        }

        ct.ThrowIfCancellationRequested();
        return true;
    }

    private async Task<ServerOffer> PrepareRoutesAsync(
        string config,
        string? text,
        Func<string, Task>? changed,
        CancellationToken ct)
    {
        if (!await WaitForImportAsync(config, ct).ConfigureAwait(false))
        {
            throw new InvalidOperationException(OfferedRoutes.Unavailable);
        }

        var offer = await OfferAsync(config, text, ct).ConfigureAwait(false);
        var required = OfferedRoutes.Required(text);
        var signed = XrayClientProfile.IsConfig(text)
            ? await XrayOrigin.TargetAsync(_store, config, text, ct).ConfigureAwait(false) as SignedXrayTarget
            : null;
        var waited = false;
        if (required || signed is not null || offer.Routes is not null)
        {
            var point = await XrayOrigin.TargetAsync(_store, config, text, ct).ConfigureAwait(false);
            if (point is not null)
            {
                var generation = ServerOfferStore.CacheGeneration(_store, config);
                var mark = point.Mark();
                var key = (config, generation, mark);
                var current = ActiveLoad(key);
                if (current is not null)
                {
                    await current.WaitAsync(RouteTimeout, ct).ConfigureAwait(false);
                    waited = true;
                }
                else if (offer.Routes is { State: "pending" or "failed" } || required && offer.Routes is not { State: "ready" }
                    || signed is not null && !offer.Ours && offer.Routes is null)
                {
                    var attempt = AskOneAsync(config, text, changed, true, ct);
                    await attempt.WaitAsync(RouteTimeout, ct).ConfigureAwait(false);
                    waited = true;
                }
            }

            if (waited)
            {
                offer = await OfferAsync(config, text, ct).ConfigureAwait(false);
                var current = await XrayOrigin.TargetAsync(_store, config, text, ct).ConfigureAwait(false);
                if (signed is not null && current is null)
                {
                    throw new InvalidOperationException(OfferedRoutes.Unavailable);
                }
            }

            if (offer.Routes is { State: "pending" or "failed" } || required && offer.Routes is not { State: "ready" })
            {
                throw new InvalidOperationException(OfferedRoutes.Unavailable);
            }
        }

        ct.ThrowIfCancellationRequested();
        if (!waited)
        {
            WarmFresh(config, text, changed, ct);
        }

        return offer;
    }

    private Task<(ServerOffer Offer, bool Bound)>? ActiveLoad((string Config, long Generation, string Mark) key)
    {
        lock (_lock)
        {
            return _loads.GetValueOrDefault(key);
        }
    }

    private async Task<(ServerOffer Offer, bool Bound)> AskBindingAsync(
        string config,
        string? text,
        bool refresh,
        CancellationToken ct,
        bool manual = false,
        ServerOffer? connectedOffer = null,
        Action<string>? received = null)
    {
        ct.ThrowIfCancellationRequested();
        var generation = ServerOfferStore.CacheGeneration(_store, config);
        var point = await XrayOrigin.TargetAsync(_store, config, text, ct).ConfigureAwait(false);
        if (point is null || manual)
        {
            return await AskCoreAsync(config, text, refresh, ct, manual, connectedOffer, received, generation, point)
                .ConfigureAwait(false);
        }

        var mark = point.Mark();
        var key = (config, generation, mark);
        var complete = new TaskCompletionSource<(ServerOffer Offer, bool Bound)>(TaskCreationOptions.RunContinuationsAsynchronously);
        var owner = false;
        var request = complete.Task;
        lock (_lock)
        {
            owner = _loads.TryAdd(key, request);
            request = _loads[key];
        }

        if (owner)
        {
            _ = RunAsync();
        }

        return await request.WaitAsync(ct).ConfigureAwait(false);

        async Task RunAsync()
        {
            using var timeout = new CancellationTokenSource(RouteTimeout);
            try
            {
                var result = await AskCoreAsync(config, text, refresh, timeout.Token, false, connectedOffer, received,
                    generation, point).ConfigureAwait(false);
                complete.TrySetResult(result);
            }
            catch (Exception ex)
            {
                complete.TrySetException(ex);
            }
            finally
            {
                lock (_lock)
                {
                    _loads.Remove(key);
                }
            }
        }
    }

    private static ServerOffer ResolveRoutes(ServerOffer offer, OfferedRoutes? previous)
    {
        if (!offer.Features.TryGetValue(OfferedRoutes.Feature, out var raw))
        {
            return previous is null ? offer : offer.WithRoutes(previous);
        }

        var stamp = RouteAnnouncement.Read(raw);
        if (stamp is null)
        {
            var failure = previous ?? OfferedRoutes.Waiting(true);
            return offer.WithRoutes(failure);
        }

        if (previous is not null && (stamp.Updated < previous.Updated || stamp.Matches(previous)))
        {
            return offer.WithRoutes(previous);
        }

        if (stamp.Compact && stamp.Revision == previous?.Revision && stamp.State == previous.State && stamp.Source == previous.Source)
        {
            var current = previous with { Updated = stamp.Updated };
            return offer.WithRoutes(current);
        }

        var data = stamp.Content() ?? previous ?? OfferedRoutes.Waiting(true);
        return offer.WithRoutes(data);
    }
}
