using System.Globalization;
using System.Net;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Geo;

/// <summary>
/// Asks the services of the servers of the configs what they offer and keeps the answers in the store.
/// </summary>
public sealed partial class ServerOffers
{
    public event Action<string>? Received;

    /// <summary>
    /// Уведомляет о записи каталога связанных VPN.
    /// </summary>
    public event Action<string>? VpnCatalogUpdated;

    /// <summary>
    /// How long a pass must still stand for a speed run to take it.
    /// </summary>
    public static readonly TimeSpan PassMargin = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How long the answer of a server of ours stands before it is asked again behind a connect.
    /// </summary>
    public static readonly TimeSpan FreshFor = TimeSpan.FromDays(1);

    /// <summary>
    /// How long a server of ours is let be after a question that got no answer of ours; the pause doubles with every
    /// such question in a row, up to <see cref="FreshFor"/>.
    /// </summary>
    public static readonly TimeSpan RetryAfter = TimeSpan.FromMinutes(1);

    /// <summary>
    /// How many answers of another kind in a row take a server of ours back where no refresh asked.
    /// </summary>
    public const int ForeignAnswers = 3;

    // Two configs of one server answer at once: one of them adds what it hands out, the other finds it held.
    private static readonly SemaphoreSlim _listing = new(1, 1);

    private readonly IStateStore _store;
    private readonly GeoConfigurator? _geo;
    private readonly Action<IReadOnlyList<GeoSource>>? _fetch;
    private readonly Action? _rerouted;
    private readonly Func<IReadOnlyList<long>, CancellationToken, Task>? _take;
    private readonly Func<ServiceTarget, CancellationToken, Task<HelloReply>> _ask;
    private readonly Func<ServiceTarget, CancellationToken, Task<HelloReply>> _askManual;
    private readonly Func<ServiceTarget, CancellationToken, Task<HelloReply>> _askInside;
    private readonly Func<string, bool>? _carried;
    private readonly Func<string, RunningTransportProxy?>? _runningProxy;
    private readonly Func<string, IPAddress, CancellationToken, Task<bool>>? _insidePath;
    private readonly Func<string, ServiceTarget, CancellationToken, Task<HelloReply>>? _askConfined;
    private readonly Func<string, CancellationToken, Task<string?>>? _dialed;
    private readonly Action<string, Exception?>? _note;
    private readonly TimeProvider _time;
    private readonly TransportProxyCatalog _transportProxies;
    private readonly HashSet<string> _asking = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (string? Text, Func<string, Task>? Changed, CancellationToken Token, ServerOffer? ConnectedOffer, Func<Task>? Refreshed)> _next = new(StringComparer.Ordinal);
    private readonly object _lock = new();

    /// <summary>
    /// ctor
    /// </summary>
    public ServerOffers(
        IStateStore store,
        Action<string, Exception?>? note = null,
        Func<ServiceTarget, CancellationToken, Task<HelloReply>>? ask = null,
        TimeProvider? time = null,
        GeoConfigurator? geo = null,
        Action<IReadOnlyList<GeoSource>>? fetch = null,
        Action? rerouted = null,
        Func<IReadOnlyList<long>, CancellationToken, Task>? take = null,
        Func<string, bool>? carried = null,
        Func<ServiceTarget, CancellationToken, Task<HelloReply>>? askInside = null,
        Func<string, CancellationToken, Task<string?>>? dialed = null,
        TransportProxyCatalog? transportProxies = null,
        Func<string, IPAddress, CancellationToken, Task<bool>>? insidePath = null,
        Func<string, ServiceTarget, CancellationToken, Task<HelloReply>>? askConfined = null,
        Func<ServiceTarget, CancellationToken, Task<HelloReply>>? askManual = null,
        Func<string, RunningTransportProxy?>? runningProxy = null)
    {
        _store = store;
        _note = note;
        _ask = ask ?? ServerHello.AskAsync;
        _askManual = askManual ?? _ask;
        _askInside = askInside ?? ServerHello.AskAsync;
        _carried = carried;
        _runningProxy = runningProxy;
        _insidePath = insidePath;
        _askConfined = askConfined;
        _dialed = dialed;
        _time = time ?? TimeProvider.System;
        _geo = geo;
        _fetch = fetch;
        _rerouted = rerouted;
        _take = take;
        _transportProxies = transportProxies ?? TransportProxyCatalog.For(store);
    }

    /// <summary>
    /// Returns what the server of a config offers, as last kept.
    /// </summary>
    public Task<ServerOffer> OfferAsync(string config, string? text, CancellationToken ct) =>
        ServerOfferStore.ReadAsync(_store, config, text, ct);

    /// <summary>
    /// Asks the server of a config now and keeps what it said. Services that answered nothing leave the kept offer
    /// as it stands. Returns the offer that holds afterwards.
    /// </summary>
    public async Task<ServerOffer> AskAsync(string config, string? text, CancellationToken ct) =>
        (await AskBindingAsync(config, text, false, ct, received: Received).ConfigureAwait(false)).Offer;

    /// <summary>
    /// Asks the server of a config now and returns the websocket front that holds for its tunnel afterwards: null
    /// where the config is not carried inside a websocket or its server offers no front.
    /// </summary>
    public async Task<WsEndpoint?> FrontAsync(string config, string? text, CancellationToken ct)
    {
        var offer = await AskAsync(config, text, ct).ConfigureAwait(false);
        var transport = await _store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);

        return transport?.UseWebSocket == true ? WsEndpoint.Of(text, offer, transport) : null;
    }

    /// <summary>
    /// Reads the last verified offer while the tunnel is dialled.
    /// </summary>
    public async Task<ServerOffer> BeforeConnectAsync(string config, string? text, Func<string, Task>? changed, CancellationToken ct)
    {
        try
        {
            return await PrepareRoutesAsync(config, text, changed, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is TimeoutException or OperationCanceledException && !ct.IsCancellationRequested)
        {
            _note?.Invoke($"{config}: route preparation timed out", ex);
            throw new InvalidOperationException(OfferedRoutes.Unavailable, ex);
        }
    }

    /// <summary>
    /// Requests a fresh offer independently of the connection and cache age.
    /// </summary>
    public void WarmFresh(string config, string? text, Func<string, Task>? changed, CancellationToken ct,
        ServerOffer? connectedOffer = null, Func<Task>? refreshed = null)
    {
        lock (_lock)
        {
            if (!_asking.Add(config))
            {
                var current = _next.GetValueOrDefault(config);
                _next[config] = (text, changed, ct, connectedOffer ?? current.ConnectedOffer, refreshed ?? current.Refreshed);
                return;
            }
        }

        _ = Task.Run(() => WarmOneAsync(config, text, changed, true, ct, connectedOffer, refreshed));
    }

    /// <summary>
    /// Asks the servers of the configs in the background, one question per config at a time, a server of ours only
    /// while it keeps the subscription off, when its answer is <see cref="FreshFor"/> old or the pause after a
    /// question it did not answer ran out, and names every config whose offer settles the tunnel otherwise now.
    /// </summary>
    public void Warm(IEnumerable<(string Config, string? Text)> targets, Func<string, Task>? changed = null)
    {
        ArgumentNullException.ThrowIfNull(targets);

        foreach (var (config, text) in targets)
        {
            lock (_lock)
            {
                if (!_asking.Add(config))
                {
                    continue;
                }
            }

            _ = Task.Run(() => WarmOneAsync(config, text, changed, false, CancellationToken.None));
        }
    }

    /// <summary>
    /// Asks in the background the servers of the configs that were never asked under their text or never answered,
    /// naming every config whose offer settles the tunnel otherwise now. Returns the configs it asks.
    /// </summary>
    public async Task<IReadOnlyList<string>> WarmUnaskedAsync(IEnumerable<(string Config, string? Text)> targets, Func<string, Task>? changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);

        var unasked = new List<(string Config, string? Text)>();
        foreach (var (config, text) in targets)
        {
            if (await XrayOrigin.TargetAsync(_store, config, text, ct).ConfigureAwait(false) is not null
                && await ServerOfferStore.KeptAsync(_store, config, text, ct).ConfigureAwait(false) is not { Heard: true })
            {
                unasked.Add((config, text));
            }
        }

        Warm(unasked, changed);

        return [.. unasked.Select(target => target.Config)];
    }

    /// <summary>
    /// Asks the servers of the configs at once, as a refresh does, and waits for every answer, naming every config
    /// whose offer settles the tunnel otherwise now; an answer of another kind takes a server of ours back at once.
    /// </summary>
    public async Task AskEachAsync(IEnumerable<(string Config, string? Text)> targets, Func<string, Task>? changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);

        await Task.WhenAll(targets.Select(target => AskOneAsync(target.Config, target.Text, changed, true, ct))).ConfigureAwait(false);
    }

    /// <summary>
    /// Refreshes the proxy catalog from registered configuration servers.
    /// </summary>
    public async Task<ProxyCatalogRefreshResult> RefreshProxiesAsync(string owner,
        IEnumerable<(string Config, string? Text)> targets, Func<string, Task>? changed, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(targets);
        var configurations = targets
            .Where(target => !XrayClientProfile.IsConfig(target.Text))
            .DistinctBy(target => target.Config, StringComparer.Ordinal)
            .ToArray();
        if (!configurations.Any(target => target.Config == owner)
            || !await _transportProxies.HasConfigurationAsync(owner, ct).ConfigureAwait(false))
        {
            throw new TransportProxyFault("unknown-config");
        }

        var failures = new System.Collections.Concurrent.ConcurrentDictionary<string, ProxyCatalogRefreshFailure>(StringComparer.Ordinal);
        await Parallel.ForEachAsync(configurations, new ParallelOptions { MaxDegreeOfParallelism = 4, CancellationToken = ct },
            async (target, token) =>
            {
                using var deadline = CancellationTokenSource.CreateLinkedTokenSource(token);
                deadline.CancelAfter(TimeSpan.FromSeconds(15));
                try
                {
                    var before = await OfferAsync(target.Config, target.Text, deadline.Token).ConfigureAwait(false);
                    var (after, bound) = await AskBindingAsync(target.Config, target.Text, true, deadline.Token, manual: true, received: Received).ConfigureAwait(false);
                    if (changed is not null && (bound || !before.Settles(after)
                        || ProbeOffer.ReadUploadAuthority(before) != ProbeOffer.ReadUploadAuthority(after)))
                    {
                        await changed(target.Config).ConfigureAwait(false);
                    }
                }
                catch (OperationCanceledException) when (token.IsCancellationRequested)
                {
                    throw;
                }
                catch (Exception ex)
                {
                    _note?.Invoke($"{target.Config}: the proxy catalog could not be refreshed", ex);
                    failures[target.Config] = new(target.Config, ex switch
                    {
                        TransportProxyFault fault => fault.Code,
                        OperationCanceledException => "hello-timeout",
                        IOException or SocketException => "hello-no-answer",
                        _ => "hello-refresh-failed",
                    });
                }
            }).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        return new(await _transportProxies.ListAsync(ct).ConfigureAwait(false),
            [.. configurations.Where(target => failures.ContainsKey(target.Config)).Select(target => failures[target.Config])]);
    }

    /// <summary>
    /// Returns an offer whose pass for a speed run still stands, or null when the server does not measure.
    /// </summary>
    public async Task<ServerOffer?> SpeedAsync(string config, string? text, CancellationToken ct)
    {
        if (await UsesProxyAsync(_store, config, ct).ConfigureAwait(false))
        {
            throw new TransportProxyFault("proxy-service-unavailable");
        }

        var offer = await OfferAsync(config, text, ct).ConfigureAwait(false);
        if (offer.Speed(true) is not null && offer.SpeedExpires - _time.GetUtcNow() > PassMargin)
        {
            return offer;
        }

        var asked = await AskAsync(config, text, ct).ConfigureAwait(false);

        return asked.Speed(true) is not null && asked.SpeedExpires - _time.GetUtcNow() > PassMargin ? asked : null;
    }

    /// <summary>
    /// Returns the address a probe uploads to and whether it is the server of the config: the one chosen, else the
    /// server inside the tunnel, or beside it for a probe held past the tunnel.
    /// </summary>
    public static (string Url, bool Own) Upload(string chosen, ServerOffer? offer, string path)
    {
        ArgumentNullException.ThrowIfNull(chosen);

        if (chosen.Length > 0)
        {
            return (chosen, false);
        }

        return offer?.Speed(path != ProbePaths.Bypass) is { } leg ? (leg.Up, true) : (string.Empty, false);
    }

    /// <summary>
    /// Returns the address a throughput leg pulls bytes from inside the tunnel or beside it, empty where the server
    /// of the config measures nothing.
    /// </summary>
    public static string Download(ServerOffer? offer, bool inside) => offer?.Speed(inside)?.Down ?? string.Empty;

    public static async Task<bool> UsesProxyAsync(IStateStore store, string config, CancellationToken ct)
    {
        var state = await store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        var selected = state.Selections.FirstOrDefault(one => one.Config == config);
        return selected is not null ? (selected.Reference is not null || selected.Automatic) && selected.Enabled
            : (await store.GetConfigTransportAsync(config, ct).ConfigureAwait(false))?.UseWebSocket == true;
    }

    public static async Task<(string Host, int Port)> ProbeEndpointAsync(IStateStore store, string config,
        (string Host, int Port) direct, CancellationToken ct)
    {
        if (!await UsesProxyAsync(store, config, ct).ConfigureAwait(false))
        {
            return direct;
        }

        var selected = await TransportProxyCatalog.For(store).ResolveAsync(config, ct).ConfigureAwait(false)
            ?? throw new TransportProxyFault("proxy-service-unavailable");
        return (selected.Record.Proxy.Host, selected.Record.Proxy.Port);
    }

    private async Task<(ServerOffer Offer, bool Bound)> AskCoreAsync(
        string config,
        string? text,
        bool refresh,
        CancellationToken ct,
        bool manual,
        ServerOffer? connectedOffer,
        Action<string>? received,
        long generation,
        IHelloTarget? point)
    {
        if (point is null)
        {
            if (manual)
            {
                throw new TransportProxyFault("bad-endpoint");
            }

            return (ServerOffer.None, false);
        }

        var (kept, linkedTargetChanged) = await ServerOfferStore.ReadBindingAsync(_store, config, point, ct).ConfigureAwait(false);
        var revision = kept?.Offer.Routes is { Revision.Length: 64 } known ? known.Revision : "v1";
        var probe = await SubscriptionProbeAsync(config, text, point, ct).ConfigureAwait(false);
        var asking = point is ServiceTarget awg
            ? awg with
            {
                RouteRevision = revision,
                SubscriptionSync = probe?.Request,
                SubscriptionDevice = probe?.Device,
                SubscriptionAccess = probe?.Access
            }
            : point;
        var reply = asking switch
        {
            SignedXrayTarget signed => await SignedXrayHello.AskAsync(_store, signed, _time, ct, revision,
                subscription: probe?.Request, access: probe?.Access).ConfigureAwait(false),
            ServiceTarget service => await AskTunnelAsync(config, text, service, kept, connectedOffer, manual, ct).ConfigureAwait(false),
#if DEBUG
            XrayHelloTarget xray => await XrayHello.AskAsync(xray, _note, ct).ConfigureAwait(false),
#endif
            _ => throw new InvalidOperationException()
        };
        ct.ThrowIfCancellationRequested();
        if (reply.Offer?.Features.TryGetValue(Admission, out var admission) == true
            && admission.ValueKind == System.Text.Json.JsonValueKind.Object
            && admission.TryGetProperty("credential", out var secret)
            && secret.ValueKind != System.Text.Json.JsonValueKind.Null)
        {
            reply = new HelloReply(null, false, "hello-bad-answer");
        }

        if (reply.SignedAnswer is null && (!reply.Heard || reply.Offer is not { Ours: true }))
        {
            if (manual)
            {
                throw new TransportProxyFault(reply.Fault.Length > 0 ? reply.Fault : reply.Heard ? "hello-bad-answer" : "hello-no-answer");
            }

            if (linkedTargetChanged)
            {
                return (ServerOffer.None, false);
            }
        }

        using var writing = await ServerOfferStore.EnterCacheWriteAsync(_store, config, generation, ct).ConfigureAwait(false);
        if (writing is null)
        {
            return (ServerOffer.None, false);
        }

        var now = _time.GetUtcNow();
        if (point is SignedXrayTarget origin && reply.SignedAnswer is { } answer)
        {
            var current = await SignedXrayHello.IsCurrentAsync(_store, config, text, origin, answer, ct).ConfigureAwait(false);
            if (!current)
            {
                var latest = await ServerOfferStore.ReadAsync(_store, config, text, ct).ConfigureAwait(false);
                return (latest, false);
            }

            if (answer.Status is "unpublished" or "revoked")
            {
                var removed = await SubscriptionBinding.UnbindXrayAsync(_store, config, ct).ConfigureAwait(false);
                await ServerOfferStore.WriteAsync(_store, config, point, ServerOffer.None, now, ct).ConfigureAwait(false);
                if (answer.Status == "revoked")
                {
                    await XrayOrigin.RevokeAsync(_store, config, origin, ct).ConfigureAwait(false);
                }

                var restored = await ProfileRoutingChoice.ApplyAsync(_store, config, false, ct).ConfigureAwait(false);
                var unlisted = await ListAsync(config, ServerOffer.None, ct).ConfigureAwait(false);
                _note?.Invoke($"{config}: Xray hello {answer.Status}", null);
                return (ServerOffer.None, removed || restored || unlisted || kept?.Offer.Ours == true);
            }
        }

        var binding = await ServerOfferStore.ReadBindingAsync(_store, config, point, ct).ConfigureAwait(false);
        kept = binding.Kept;
        if (kept?.Offer.Policy is not null && (!reply.Heard || reply.Offer is not { Ours: true }))
        {
            var failed = kept with { Misses = kept.Misses + 1, Tried = now };
            await ServerOfferStore.KeepAsync(_store, config, point, failed, ct).ConfigureAwait(false);
            var pending = await OfferAsync(config, text, ct).ConfigureAwait(false);
            return (pending, false);
        }

        if (!reply.Heard)
        {
            if (point is SignedXrayTarget)
            {
                var unchanged = kept ?? new KeptOffer(ServerOffer.None, now, false, 0);
                var failed = unchanged with { Misses = unchanged.Misses + 1, Tried = now };
                await ServerOfferStore.KeepAsync(_store, config, point, failed, ct).ConfigureAwait(false);
                return (unchanged.Offer, false);
            }

            if (kept is { Heard: true } || kept is not null && kept.Offer.Features.ContainsKey(LinkedNodes.Feature))
            {
                await ServerOfferStore.KeepAsync(_store, config, point, kept with { Misses = kept.Misses + 1, Tried = now }, ct).ConfigureAwait(false);
                if (kept.Misses == 0)
                {
                    _note?.Invoke($"{config}: the services at {point} gave no answer; what they offered stays, and they are asked again after a pause", null);
                }

                return (kept.Offer, false);
            }

            await ServerOfferStore.WriteAsync(_store, config, point, ServerOffer.None, now, false, 0, ct).ConfigureAwait(false);
            if (kept is null)
            {
                _note?.Invoke($"{config}: the services at {point} did not answer; they are asked again before the next connects", null);
            }

            return (ServerOffer.None, false);
        }

        var offer = reply.Offer ?? ServerOffer.None;
        var sync = offer.SubscriptionSync();
        if (probe?.Accepts(sync) != true)
        {
            sync = null;
            if (offer.Features.ContainsKey(SubscriptionSyncOffer.Feature))
            {
                offer = offer.WithFeature(SubscriptionSyncOffer.Feature, null);
            }
        }

        if (!offer.Ours && kept is { Offer.Ours: true } && !refresh && kept.Foreign + 1 < ForeignAnswers)
        {
            await ServerOfferStore.KeepAsync(_store, config, point, kept with { Misses = kept.Misses + 1, Foreign = kept.Foreign + 1, Tried = now }, ct)
                .ConfigureAwait(false);
            if (kept.Foreign == 0)
            {
                _note?.Invoke($"{config}: the services at {point} answered as a server of another kind; it stays a server of ours until {ForeignAnswers} such answers in a row", null);
            }

            return (kept.Offer, false);
        }

        if (offer.Ours && point is ServiceTarget linked && (offer.Features.ContainsKey(LinkedNodes.Feature) || kept?.Offer.Features.ContainsKey(LinkedNodes.Feature) == true))
        {
            var key = Curve25519.IsKey(linked.PrivateKey) ? Curve25519.PublicOf(linked.PrivateKey) : string.Empty;
            offer = LinkedNodes.Reconcile(offer, kept?.Offer, linked, now, key);
        }

        var policyChanged = false;
        var priorPresets = kept?.Offer.Arguments(ServerOffer.PresetsFeature);
        var managesPresets = sync?.Manages(ServerOffer.PresetsFeature) == true || probe?.HasPresets == true
            || offer.Arguments(ServerOffer.PresetsFeature) is null
                && sync is { State: "check" } && priorPresets is not null;
        var managesRoutes = sync?.Manages(OfferedRoutes.Feature) == true
            || probe?.HasRoutes == true
            || sync is { State: "check" } && kept?.Offer.SubscriptionSync()?.Manages(OfferedRoutes.Feature) == true;
        if (offer.Ours)
        {
            var prior = kept?.Offer ?? ServerOffer.None;
            offer = managesRoutes ? offer.WithRoutes(null) : ResolveRoutes(offer, prior.Routes);
            if (managesPresets)
            {
                offer = offer.WithFeature(ServerOffer.PresetsFeature, priorPresets);
            }
            if (point is ServiceTarget or SignedXrayTarget)
            {
                offer = ProfilePolicy.Reconcile(offer, prior, point);
                policyChanged = !offer.SamePolicy(prior);
            }
        }

        var proxies = offer.Ours && point is ServiceTarget publisher
            && await KeepProxiesAsync(config, text, publisher, offer, ct).ConfigureAwait(false);
        if (manual && (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Publications
            .FirstOrDefault(one => one.Publisher == config && one.Slot == "catalog") is { Error.Length: > 0 } rejected)
        {
            throw new TransportProxyFault(rejected.Error);
        }

        await ServerOfferStore.WriteAsync(_store, config, point, offer, now, ct).ConfigureAwait(false);
        if (offer.Features.ContainsKey(LinkedNodes.VpnFeature) || kept?.Offer.Features.ContainsKey(LinkedNodes.VpnFeature) == true)
        {
            ServerOfferStore.MarkVpnCatalogChanged(_store, config);
            VpnCatalogUpdated?.Invoke(config);
        }

        if (offer.Ours)
        {
            var routesChanged = !managesRoutes && offer.Routes?.Revision != kept?.Offer.Routes?.Revision;
            if (policyChanged || routesChanged)
            {
                var member = await PersonalRouteSource.FindAsync(_store, config, ct).ConfigureAwait(false);
                if (policyChanged && member?.Profile?.Personal is null
                    || routesChanged && member?.Profile?.Personal is not { RoutePayload.Length: > 0 }
                    && await RouteApplication.AffectsTunnelAsync(_store, config, ct).ConfigureAwait(false))
                {
                    RoutesChanged?.Invoke(config);
                }
            }

            received?.Invoke(config);
        }

        if (offer.Ours != (kept?.Offer.Ours ?? false))
        {
            _note?.Invoke(offer.Ours
                ? $"{config}: the server at {point} offers {string.Join(", ", offer.Features.Keys)}"
                : $"{config}: no server of ours answers at {point}", null);
        }

        var bound = point switch
        {
            SignedXrayTarget when probe?.Request.Format == SubscriptionSyncRequest.Personal => false,
            SignedXrayTarget when offer.Subscription() is null =>
                await SubscriptionBinding.UnbindXrayAsync(_store, config, ct).ConfigureAwait(false),
            SignedXrayTarget => await SubscriptionBinding.BindXrayAsync(_store, config, text, offer, now, ct).ConfigureAwait(false),
            _ => await BindAsync(config, text, offer, ct).ConfigureAwait(false),
        };
        SignalSubscriptionUpdate(probe, sync);
        var restoredRouting = !managesPresets
            && await ProfileRoutingChoice.ApplyAsync(_store, config, offer.PresetsOnly, ct).ConfigureAwait(false);
        var listed = probe?.HasPresets != true && await ListAsync(config, offer, ct, managesPresets).ConfigureAwait(false);
        var limited = !managesPresets && offer.PresetsOnly != (kept?.Offer.PresetsOnly ?? false);
        if (limited)
        {
            _note?.Invoke(offer.PresetsOnly
                ? $"{config}: the server allows none but its own routing lists"
                : $"{config}: the server allows any routing list again", null);
        }

        var settings = policyChanged || point is not ServiceTarget && kept is not null && !SameFeatures(kept.Offer, offer);
        var effective = probe?.HasPresets == true ? await OfferAsync(config, text, ct).ConfigureAwait(false) : offer;
        return (effective, bound || listed || limited || proxies || settings || restoredRouting);
    }

    private static bool SameFeatures(ServerOffer before, ServerOffer after)
    {
        var previous = before.Features.Count - (before.Features.ContainsKey(SubscriptionSyncOffer.Feature) ? 1 : 0);
        var current = after.Features.Count - (after.Features.ContainsKey(SubscriptionSyncOffer.Feature) ? 1 : 0);
        if (previous != current)
        {
            return false;
        }

        foreach (var (name, value) in before.Features)
        {
            if (name == SubscriptionSyncOffer.Feature)
            {
                continue;
            }

            if (name == ProfilePolicy.Feature && before.Policy is not null && before.SamePolicy(after))
            {
                continue;
            }

            if (!after.Features.TryGetValue(name, out var other) || !System.Text.Json.JsonElement.DeepEquals(value, other))
            {
                return false;
            }
        }

        return true;
    }

    private async Task<HelloReply> AskTunnelAsync(
        string config,
        string? text,
        ServiceTarget point,
        KeptOffer? kept,
        ServerOffer? connectedOffer,
        bool manual,
        CancellationToken ct)
    {
        var transport = await _store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
        var asked = point with { TakesSignal = transport?.AllowSignal ?? true };
        var state = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        var selected = state.Selections.FirstOrDefault(one => one.Config == config);
        var proxied = selected is not null ? (selected.Reference is not null || selected.Automatic) && selected.Enabled : transport?.UseWebSocket == true;
        var previous = kept?.Offer ?? connectedOffer;
        var inside = manual ? null : await InsideAsync(config, asked, previous, text, proxied, ct).ConfigureAwait(false);
        if (!manual && proxied && inside is null && _carried?.Invoke(config) == true && _askConfined is { } confined)
        {
            var carried = await confined(config, asked with { InsideTunnel = true }, ct).ConfigureAwait(false);
            inside = carried.Offer is { Ours: true } ? carried
                : await AtRunningProxyAsync(config, asked, transport?.ServicesPort ?? 0, ct).ConfigureAwait(false);
        }

        if (!manual && proxied && inside is null && (selected?.Automatic == true || selected?.UserChosen != false))
        {
            throw new TransportProxyFault("proxy-service-unavailable");
        }

        return inside ?? await OutsideAsync(config, asked, kept, text, ct, manual).ConfigureAwait(false);
    }

    // Updates the verified proxy catalog.
    private async Task<bool> KeepProxiesAsync(string config, string? text, ServiceTarget point, ServerOffer offer, CancellationToken ct)
    {
        if (!await _transportProxies.HasConfigurationAsync(config, ct).ConfigureAwait(false))
        {
            return false;
        }

        var before = (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Revision;
        await _transportProxies.EnsureSelectionAsync(config, ct).ConfigureAwait(false);
        var changed = await _transportProxies.SynchronizeAsync(config, point, offer, ConfigServices.EndpointPort(text), ct).ConfigureAwait(false);
        return changed || before != (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Revision;
    }

    // Asks the service through the connected tunnel.
    private async Task<HelloReply?> InsideAsync(
        string config,
        ServiceTarget point,
        ServerOffer? offer,
        string? text,
        bool proxied,
        CancellationToken ct)
    {
        if (_carried?.Invoke(config) != true)
        {
            return null;
        }

        var origin = offer?.Inside() is { Length: > 0 } plain ? plain : offer?.ServicesInside() ?? string.Empty;
        if (origin.Length == 0 && proxied && text is not null && _insidePath is not null && _askConfined is not null)
        {
            foreach (var gateway in ConfiguredGateways(text))
            {
                if (!await _insidePath(config, gateway, ct).ConfigureAwait(false))
                {
                    continue;
                }

                var host = gateway.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{gateway}]" : gateway.ToString();
                var endpoint = string.Create(CultureInfo.InvariantCulture, $"http://{host}:{point.Port}");
                var target = point with { Origin = endpoint, InsideTunnel = true };
                var answer = await _askConfined(config, target, ct).ConfigureAwait(false);
                if (answer.Offer is { Ours: true })
                {
                    return answer;
                }
            }

            return null;
        }

        if (origin.Length == 0 || proxied && (_insidePath is null || _askConfined is null
            || !Uri.TryCreate(origin, UriKind.Absolute, out var uri)
            || !IPAddress.TryParse(uri.Host.Trim('[', ']'), out var address)
            || !await _insidePath(config, address, ct).ConfigureAwait(false)))
        {
            return null;
        }

        var inside = point with { Origin = origin, InsideTunnel = true };
        var reply = proxied
            ? await _askConfined!(config, inside, ct).ConfigureAwait(false)
            : await _askInside(inside, ct).ConfigureAwait(false);

        return reply.Offer is { Ours: true } ? reply : null;
    }

    // Selects private tunnel gateways listed as DNS servers in the profile.
    private static IEnumerable<IPAddress> ConfiguredGateways(string text)
    {
        var addresses = WgConfigEditor.GetAddresses(text);
        var allowed = WgConfigEditor.GetAllowedIps(text);
        var ranges = TunnelInbound.Ranges(addresses, allowed, false);
        var hosts = TunnelInbound.Hosts(ranges);
        var own = TunnelInbound.Hosts(addresses);
        var dns = WgConfigEditor.GetDns(text);
        var reachable = PrivateNetworks.Reachable(text);
        var servers = PrivateNetworks.InsideLocal(dns, reachable);
        foreach (var server in servers)
        {
            if (!IPAddress.TryParse(server, out var address))
            {
                continue;
            }

            var ip = address.ToString();
            if (hosts.Contains(ip) && !own.Contains(ip))
            {
                yield return address;
            }
        }
    }

    private async Task<HelloReply?> AtRunningProxyAsync(string config, ServiceTarget point, int servicesPort, CancellationToken ct)
    {
        var port = servicesPort > 0 ? servicesPort : point.Port;
        if (_runningProxy?.Invoke(config) is not { Front: { Transport: "websocket" } front } running
            || running.ServerKey != point.ServerKey || front.Port != port
            || ProxyTargetRules.NormalizeHost(point.Host) is not { } host || ProxyTargetRules.NormalizeHost(front.Host) != host)
        {
            return null;
        }

        var target = point with { Port = port };
        var reply = await _askManual(target, ct).ConfigureAwait(false);
        if (reply.Offer is not { Ours: true })
        {
            _note?.Invoke($"{config}: hello at the active WebSocket service failed ({reply.Fault})", null);
        }

        return reply.Offer is { Ours: true } ? reply : null;
    }

    // Asks the services past the tunnel at the port the server last named, then at the one of the text, then at the
    // port of the Endpoint, and once inside the tunnel at the address it dials where none answered as a server of
    // ours. The first answer of a server of ours holds, else the first that told anything.
    private async Task<HelloReply> OutsideAsync(string config, ServiceTarget point, KeptOffer? kept, string? text, CancellationToken ct, bool manual = false)
    {
        var told = default(HelloReply);
        var failed = default(HelloReply);
        var configured = (await _store.GetConfigTransportAsync(config, ct).ConfigureAwait(false))?.ServicesPort ?? 0;
        foreach (var port in configured > 0 ? new[] { configured } : Ports(kept, point, text))
        {
            var reply = await (manual ? _askManual : _ask)(point with { Port = port }, ct).ConfigureAwait(false);
            if (reply.Offer is { Ours: true })
            {
                return reply;
            }

            told ??= reply.Heard ? reply : null;
            failed ??= reply.Fault.Length > 0 ? reply : null;
        }

        return (manual || configured > 0 ? null : await DialedAsync(config, point, ct).ConfigureAwait(false)) ?? told ?? failed ?? new HelloReply(null, false);
    }

    // The ports the services are asked at past the tunnel, the one the server last named first.
    private static IReadOnlyList<int> Ports(KeptOffer? kept, ServiceTarget point, string? text) =>
        [.. new[] { kept?.Offer.ServicesPort() ?? 0, point.Port, ConfigServices.EndpointPort(text) }.Where(port => port > 0).Distinct()];

    // Asks once inside the tunnel at the address it dials, under TLS at the port of the text, while it carries; null
    // when no server of ours answered there.
    private async Task<HelloReply?> DialedAsync(string config, ServiceTarget point, CancellationToken ct)
    {
        if (_dialed is null
            || _carried?.Invoke(config) != true
            || await _dialed(config, ct).ConfigureAwait(false) is not { } dialed
            || !IPAddress.TryParse(dialed, out var address))
        {
            return null;
        }

        var host = address.AddressFamily == AddressFamily.InterNetworkV6 ? $"[{address}]" : address.ToString();
        var reply = await _askInside(point with { Origin = string.Create(CultureInfo.InvariantCulture, $"https://{host}:{point.Port}"), InsideTunnel = true }, ct)
            .ConfigureAwait(false);

        return reply.Offer is { Ours: true } ? reply : null;
    }

    // Takes the geo sources and the routing lists the server hands out, has the files of the sources that came or
    // moved fetched and the newer versions of the lists the server keeps read-only taken. Without the geo of the
    // device it leaves all of it as it is.
    private async Task<bool> ListAsync(
        string config,
        ServerOffer offer,
        CancellationToken ct,
        bool managesPresets = false)
    {
        if (_geo is null)
        {
            return false;
        }

        var (changed, taking) = await KeepListsAsync(config, offer, _geo, managesPresets, ct).ConfigureAwait(false);
        if (taking.Count == 0 || _take is not { } take)
        {
            return changed;
        }

        try
        {
            await take(taking, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _note?.Invoke($"{config}: the newer versions of the read-only lists of the server were not taken; they are taken at the next answer", ex);
        }

        return changed;
    }

    // Keeps what the server hands out under the lock two configs of one server share, and returns whether anything
    // changed and which read-only lists are to take their newer version.
    private async Task<(bool Changed, IReadOnlyList<long> Taking)> KeepListsAsync(
        string config,
        ServerOffer offer,
        GeoConfigurator geo,
        bool managesPresets,
        CancellationToken ct)
    {
        var sources = offer.Sources();
        var presets = offer.Presets();
        await _listing.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            var taken = await OfferedLists.TakeSourcesAsync(_store, sources, ct).ConfigureAwait(false);
            if (taken.Added.Count > 0)
            {
                _note?.Invoke($"{config}: the server added the geo sources {string.Join(", ", taken.Added.Select(source => source.Name))}", null);
            }

            if (taken.Moved.Count > 0)
            {
                _note?.Invoke($"{config}: the geo sources {string.Join(", ", taken.Moved.Select(source => source.Name))} took the addresses the server names", null);
            }

            if (taken.Any)
            {
                _fetch?.Invoke(taken.Fetch);
            }

            if (managesPresets)
            {
                return (taken.Any, []);
            }

            var lists = await OfferedLists.TakePresetsAsync(_store, geo, config, presets, ct).ConfigureAwait(false);
            if (lists.Any)
            {
                var use = lists.InUse is null ? string.Empty : "; a list the server marks default was put in use";
                var kept = lists.TakeNow.Count == 0 ? string.Empty : $", {lists.TakeNow.Count} read-only taking the newer version";
                var marks = lists.Marked == 0 ? string.Empty : $", {lists.Marked} made read-only or ordinary again";
                _note?.Invoke($"{config}: of the routing lists of the server {lists.Added} added, {lists.Waiting} with a newer version{kept}{marks}{use}", null);
            }

            if (lists.InUse is not null)
            {
                _rerouted?.Invoke();
            }

            return (taken.Any || lists.Any, lists.TakeNow);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _note?.Invoke($"{config}: the geo sources and routing lists the server hands out were not kept", ex);

            return (false, []);
        }
        finally
        {
            _listing.Release();
        }
    }

    // Binds the config to the subscription its server names.
    private async Task<bool> BindAsync(string config, string? text, ServerOffer offer, CancellationToken ct)
    {
        if (offer.Subscription() is not { } offered)
        {
            return false;
        }

        try
        {
            return await SubscriptionBinding.BindAsync(_store, config, text, offered, _time.GetUtcNow(), ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _note?.Invoke($"{config}: the subscription the server names was not kept", ex);

            return false;
        }
    }

    // Whether a server of ours is asked again: while it keeps the subscription off, a day after its answer, or after a
    // pause that doubles with every question in a row that got no answer of ours.
    private bool Due(KeptOffer kept)
    {
        if (kept.Offer.Subscription() is { Fault.Length: > 0 })
        {
            return true;
        }

        var now = _time.GetUtcNow();
        if (kept.Misses == 0)
        {
            return now - kept.Asked >= FreshFor;
        }

        var pause = TimeSpan.FromTicks(Math.Min(FreshFor.Ticks, RetryAfter.Ticks << Math.Min(kept.Misses - 1, 16)));

        return now - kept.Tried >= pause;
    }

    private async Task WarmOneAsync(string config, string? text, Func<string, Task>? changed, bool fresh, CancellationToken ct,
        ServerOffer? connectedOffer = null, Func<Task>? refreshed = null)
    {
        while (true)
        {
            await AskOneAsync(config, text, changed, false, ct, fresh, connectedOffer, refreshed).ConfigureAwait(false);
            lock (_lock)
            {
                if (!_next.Remove(config, out var next))
                {
                    _asking.Remove(config);
                    return;
                }

                (text, changed, ct, connectedOffer, refreshed) = next;
                fresh = true;
            }
        }
    }

    // Asks one server and names the config when what it settles or the subscription it names changed; a server of
    // ours is let be behind the connects while its answer stands.
    private async Task AskOneAsync(string config, string? text, Func<string, Task>? changed, bool refresh, CancellationToken ct, bool fresh = false, ServerOffer? connectedOffer = null,
        Func<Task>? refreshed = null)
    {
        try
        {
            ct.ThrowIfCancellationRequested();
            if (!fresh && !refresh && await ServerOfferStore.KeptAsync(_store, config, text, ct).ConfigureAwait(false) is { } kept
                && (kept.Offer.Ours || XrayClientProfile.IsConfig(text) && kept.Misses > 0) && !Due(kept))
            {
                return;
            }

            var generation = ServerOfferStore.CacheGeneration(_store, config);
            var before = await OfferAsync(config, text, ct).ConfigureAwait(false);
            var received = false;
            var (after, bound) = await AskBindingAsync(config, text, refresh, ct, connectedOffer: connectedOffer,
                received: _ => received = true).ConfigureAwait(false);
            if (generation != ServerOfferStore.CacheGeneration(_store, config))
            {
                return;
            }

            var routingChanged = before.RoutingRevision.Length > 0 && after.RoutingRevision.Length > 0
                && !string.Equals(before.RoutingRevision, after.RoutingRevision, StringComparison.Ordinal);
            var revision = after.Subscription()?.ConfigurationRevision;
            var configChanged = revision is { Length: > 0 }
                && !string.Equals(before.Subscription()?.ConfigurationRevision, revision, StringComparison.Ordinal);
            if (changed is not null && (bound || !before.Settles(after) || routingChanged || configChanged
                || ProbeOffer.ReadUploadAuthority(before) != ProbeOffer.ReadUploadAuthority(after)))
            {
                await changed(config).ConfigureAwait(false);
            }

            if (refreshed is not null)
            {
                await refreshed().ConfigureAwait(false);
            }

            if (routingChanged && ConfigServices.HelloTarget(text) is { } point)
            {
                var now = _time.GetUtcNow();
                var keptFresh = await ServerOfferStore.ResetIfCurrentAsync(_store, config, generation, ct,
                    token => ServerOfferStore.WriteAsync(_store, config, point, after, now, token)).ConfigureAwait(false);
                if (!keptFresh)
                {
                    return;
                }
            }

            if (received)
            {
                Received?.Invoke(config);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _note?.Invoke($"{config}: the server could not be asked what it offers", ex);
        }
    }
}
