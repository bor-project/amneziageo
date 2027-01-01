using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;

namespace AmneziaGeo.Decl;

/// <summary>
/// Reports a transport proxy error.
/// </summary>
public sealed class TransportProxyFault : InvalidOperationException
{
    public string Code { get; }
    public TransportProxyDiagnostic? Diagnostic { get; }

    /// <summary>
    /// ctor
    /// </summary>
    public TransportProxyFault(string code, TransportProxyDiagnostic? diagnostic = null, Exception? inner = null)
        : base(diagnostic?.Encode(code) ?? code, inner)
    {
        Code = code;
        Diagnostic = diagnostic?.Valid == true ? diagnostic : null;
    }
}

/// <summary>
/// Reports a transport-level availability check.
/// </summary>
public sealed record TransportProxyProbeResult(TransportProxyAvailability Availability, string Fault = "", DateTimeOffset? Checked = null, int ProtocolVersion = 0,
    TransportProxyDiagnostic? Diagnostic = null);

/// <summary>
/// Maintains the common proxy catalog and explicit selections.
/// </summary>
public sealed class TransportProxyCatalog
{
    private static readonly ConditionalWeakTable<IStateStore, TransportProxyCatalog> Instances = new();
    private readonly IStateStore _store;
    private readonly bool _fullRuntime;
    private Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? _configurations;
    private readonly ConcurrentDictionary<ProxyReference, (string Stamp, TransportProxyProbeResult Result)> _probes = new();
    private static readonly JsonSerializerOptions Json = new(JsonSerializerDefaults.Web);

    /// <summary>
    /// ctor
    /// </summary>
    public TransportProxyCatalog(IStateStore store, bool? fullRuntime = null)
    {
        _store = store;
        _fullRuntime = fullRuntime ?? (OperatingSystem.IsWindows() || OperatingSystem.IsLinux() || OperatingSystem.IsAndroid());
    }

    /// <summary>
    /// Returns the catalog of a state store.
    /// </summary>
    public static TransportProxyCatalog For(IStateStore store,
        Func<CancellationToken, Task<IReadOnlyDictionary<string, string>>>? configurations = null)
    {
        var catalog = Instances.GetValue(store, one => new TransportProxyCatalog(one));
        if (configurations is not null)
        {
            Volatile.Write(ref catalog._configurations, configurations);
        }

        return catalog;
    }

    /// <summary>
    /// Checks whether a configuration remains registered.
    /// </summary>
    public async Task<bool> HasConfigurationAsync(string config, CancellationToken ct = default) =>
        (await ConfigurationsAsync(ct).ConfigureAwait(false)).ContainsKey(config);

    /// <summary>
    /// Applies an authenticated hello publication.
    /// </summary>
    public async Task<bool> SynchronizeAsync(string publisher, ServiceTarget target, ServerOffer offer, int endpointPort = 0, CancellationToken ct = default)
    {
        var configurations = await ConfigurationsAsync(ct).ConfigureAwait(false);
        if (!configurations.TryGetValue(publisher, out var text) || ConfigServices.Target(text)?.Mark() != target.Mark())
        {
            return false;
        }

        var before = (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Revision;
        await ChangeAsync(state =>
        {
            var imported = Bootstrap(state, publisher, text, target);
            var synchronized = Synchronize(imported, publisher, target, offer, endpointPort).State;
            return (DefaultSelection(synchronized, publisher, new Context(target, endpointPort, publisher)), true);
        }, ct).ConfigureAwait(false);
        return before != (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Revision;
    }

    /// <summary>
    /// Applies the signed catalog of an accepted subscription profile.
    /// </summary>
    public Task ApplySubscriptionAsync(string config, string text, CancellationToken ct = default)
    {
        if (ConfigServices.ProxyList(text).Length == 0 || ConfigServices.Target(text) is not { } target)
        {
            return Task.CompletedTask;
        }

        return ChangeAsync(state =>
        {
            var next = Bootstrap(state, config, text, target, acceptedSubscription: true);
            return (next, true);
        }, ct);
    }

    /// <summary>
    /// Migrates the transport choice of one configuration.
    /// </summary>
    public async Task EnsureSelectionAsync(string config, CancellationToken ct = default)
    {
        var configurations = await ConfigurationsAsync(ct).ConfigureAwait(false);
        if (!configurations.TryGetValue(config, out var text))
        {
            throw new TransportProxyFault("unknown-config");
        }

        var endpoint = DescribeConfig(config, text);
        await ChangeStateAsync(async held =>
        {
            var next = await EnsureSelectionAsync(held, text, endpoint, ct).ConfigureAwait(false);
            return (next, true);
        }, ct).ConfigureAwait(false);
    }

    private async ValueTask<TransportProxyState> EnsureSelectionAsync(
        TransportProxyState state,
        string text,
        Context endpoint,
        CancellationToken ct)
    {
        var config = endpoint.Config;
        var target = endpoint.Target;
        if (target is not null)
        {
            state = RefreshLegacyTrust(state, config, target);
            state = Bootstrap(state, config, text, target);
        }

        var selection = state.Selections.FirstOrDefault(one => one.Config == config);
        var mark = target?.Mark();
        var published = mark is not null && state.Publications.Any(one =>
            one.Publisher == config && one.Slot == "catalog" && one.Mark == mark);
        if (selection is { UserChosen: true } or { Automatic: true } or { Reference: not null }
            && (target is null || published))
        {
            return DefaultSelection(state, config, endpoint);
        }

        if (selection is null || (target is not null && !published))
        {
            var kept = await ServerOfferStore.KeptAsync(_store, config, text, ct).ConfigureAwait(false);
            if (selection is null)
            {
                var transport = await _store.GetConfigTransportAsync(config, ct).ConfigureAwait(false);
                state = Migrate(state, config, text, transport, kept?.Offer).State;
            }

            if (target is not null && !published && kept is { Heard: true, Offer.Ours: true })
            {
                state = Synchronize(state, config, target, kept.Offer, endpoint.Port).State;
            }
        }

        return DefaultSelection(state, config, endpoint);
    }

    private static TransportProxyState RefreshLegacyTrust(
        TransportProxyState state,
        string config,
        ServiceTarget target)
    {
        if (target.TlsName.Length == 0 && target.TlsPin.Length == 0)
        {
            return state;
        }

        CatalogTransportProxy Trust(CatalogTransportProxy record)
        {
            if (record.Local || !record.Legacy || record.LegacyPublisher != config
                || !string.Equals(record.Proxy.Host, target.Host, StringComparison.OrdinalIgnoreCase))
            {
                return record;
            }

            var name = target.TlsName.Length > 0 ? target.TlsName : target.Host;
            var tls = new OfferedProxyTls(name, target.TlsPin, record.Proxy.Tls.Enabled);
            return record.Proxy.Tls == tls ? record : record with { Proxy = record.Proxy with { Tls = tls } };
        }

        TransportProxyPublication TrustPublication(TransportProxyPublication publication)
        {
            var records = ReplaceChanged(publication.Records, Trust);
            return ReferenceEquals(records, publication.Records) ? publication : publication with { Records = records };
        }

        var locals = ReplaceChanged(state.Locals, Trust);
        var publications = ReplaceChanged(state.Publications, TrustPublication);
        return ReferenceEquals(locals, state.Locals) && ReferenceEquals(publications, state.Publications)
            ? state
            : state with { Locals = locals, Publications = publications };
    }

    private static IReadOnlyList<T> ReplaceChanged<T>(IReadOnlyList<T> items, Func<T, T> replace) where T : class
    {
        var changed = default(T[]);
        for (var index = 0; index < items.Count; index++)
        {
            var value = items[index];
            var next = replace(value);
            if (!ReferenceEquals(value, next))
            {
                changed ??= items.ToArray();
                changed[index] = next;
            }
        }

        return changed ?? items;
    }

    /// <summary>
    /// Returns the explicit choice of a configuration.
    /// </summary>
    public async Task<TransportProxySelection> SelectionAsync(string config, CancellationToken ct = default)
    {
        await EnsureSelectionAsync(config, ct).ConfigureAwait(false);
        return (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Selections.Single(one => one.Config == config);
    }

    /// <summary>
    /// Selects one registered proxy or direct UDP.
    /// </summary>
    public async Task SelectAsync(string config, ProxyReference? reference, CancellationToken ct = default, bool enabled = true)
    {
        if (!(await ConfigurationsAsync(ct).ConfigureAwait(false)).ContainsKey(config))
        {
            throw new TransportProxyFault("unknown-config");
        }

        var context = await ContextAsync(ct).ConfigureAwait(false);
        await ChangeAsync(state =>
        {
            if (reference is not null && enabled)
            {
                var candidate = Choose(Candidates(state, context).Where(one => one.Record.Reference == reference), config)
                    ?? throw new TransportProxyFault("proxy-missing");
                Check(candidate.Record.Proxy, candidate.Record.Legacy);
                CheckRuntime(candidate.Record);
                if (TargetFault(candidate.Record, context.GetValueOrDefault(config)) is { } fault)
                {
                    throw new TransportProxyFault(fault);
                }
            }

            var held = state.Selections.FirstOrDefault(one => one.Config == config) ?? new TransportProxySelection(config, null);
            var choice = held with
            {
                Reference = reference, Enabled = enabled, UserChosen = true, Automatic = false, FollowServerOrder = null,
            };
            var selections = state.Selections.Where(one => one.Config != config).Append(choice).ToArray();
            return (state with { Selections = selections }, true);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Applies an explicit legacy transport edit.
    /// </summary>
    public async Task LegacySettingsAsync(string config, ConfigTransport? previous, ConfigTransport updated,
        bool explicitChoice = false, CancellationToken ct = default)
    {
        var configurations = await ConfigurationsAsync(ct).ConfigureAwait(false);
        if (!configurations.TryGetValue(config, out var text))
        {
            throw new TransportProxyFault("unknown-config");
        }

        var offer = (await ServerOfferStore.KeptAsync(_store, config, text, ct).ConfigureAwait(false))?.Offer;
        await ChangeAsync(state =>
        {
            var selection = state.Selections.FirstOrDefault(one => one.Config == config);
            var legacy = selection?.Reference is { } reference
                && state.Locals.Concat(state.Publications.SelectMany(one => one.Records)).Any(one => one.Reference == reference && one.Legacy);
            var legacyChanged = (previous?.UseWebSocket ?? false) != updated.UseWebSocket
                || legacy && (!string.Equals(previous?.WebSocketHost ?? string.Empty, updated.WebSocketHost, StringComparison.Ordinal)
                    || (previous?.WebSocketPort ?? 0) != updated.WebSocketPort);
            if (!explicitChoice && !legacyChanged)
            {
                return (state, false);
            }

            var migrated = Migrate(state with { Selections = [.. state.Selections.Where(one => one.Config != config)] }, config, text, updated, offer).State;
            return (migrated with { Selections = [.. migrated.Selections.Select(one => one.Config == config ? one with { UserChosen = true } : one)] }, true);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Saves a local proxy definition.
    /// </summary>
    public async Task<ProxyReference> SaveLocalAsync(string? id, OfferedProxy draft, CancellationToken ct = default, string? ownerConfig = null)
    {
        if (draft is not { Name: not null, Host: not null, Path: not null, Tls: not null, Auth: not null })
        {
            throw new TransportProxyFault("bad-proxy");
        }

        var key = id ?? Guid.NewGuid().ToString("N");
        if (ownerConfig is not null && !(await ConfigurationsAsync(ct).ConfigureAwait(false)).ContainsKey(ownerConfig))
        {
            throw new TransportProxyFault("unknown-config");
        }
        return await ChangeAsync(state =>
        {
            var held = state.Locals.FirstOrDefault(one => one.Reference.Id == key);
            if (id is not null && held is null)
            {
                throw new TransportProxyFault("proxy-not-local");
            }
            if (held?.OwnerConfig is { } owner && ownerConfig is not null && owner != ownerConfig)
            {
                throw new TransportProxyFault("proxy-target-denied");
            }

            if (!ProxyTargetRules.Valid(draft.Targets))
            {
                throw new TransportProxyFault("bad-proxy-targets");
            }

            var definition = ProxyTransportModes.Normalize(draft, held?.Proxy) with { Id = key, Name = draft.Name.Trim(), Host = draft.Host.Trim().Trim('[', ']'),
                Path = draft.Path.Trim('/'), Updated = DateTimeOffset.UtcNow, Targets = ProxyTargetRules.Normalize(draft.Targets) };
            Check(definition, held?.Legacy == true);
            var reference = new ProxyReference(state.LocalSource, key);
            var record = held is null ? new CatalogTransportProxy(reference, definition, Local: true, OwnerConfig: ownerConfig)
                : held with { Proxy = definition, OwnerConfig = held.OwnerConfig ?? ownerConfig };
            return (state with { Locals = [.. state.Locals.Where(one => one.Reference != reference), record] }, reference);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns a local proxy definition.
    /// </summary>
    public async Task<CatalogTransportProxy?> LocalAsync(ProxyReference reference, CancellationToken ct = default) =>
        (await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false)).Locals.FirstOrDefault(one => one.Reference == reference);

    /// <summary>
    /// Resolves a proxy for a configuration check.
    /// </summary>
    public async Task<ResolvedTransportProxy> ResolveCandidateAsync(string config, ProxyReference reference, CancellationToken ct = default, ProxyDestination? target = null)
    {
        var context = await ContextAsync(ct).ConfigureAwait(false);
        return await ResolveReferenceAsync(config, reference, ProbeContext(context.GetValueOrDefault(config), target), context, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves a proxy for an imported configuration.
    /// </summary>
    public async Task<ResolvedTransportProxy> ResolveImportedCandidateAsync(ProxyReference reference, ProxyDestination target,
        string serverKey, CancellationToken ct = default)
    {
        var key = new byte[32];
        if (!Convert.TryFromBase64String(serverKey, key, out var length) || length != key.Length)
        {
            throw new TransportProxyFault("bad-endpoint");
        }

        var context = await ContextAsync(ct).ConfigureAwait(false);
        var endpoint = new Context(new ServiceTarget(target.Host, target.Port, string.Empty, serverKey), target.Port);
        return await ResolveReferenceAsync(string.Empty, reference, endpoint, context, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Validates a local draft against its configuration.
    /// </summary>
    public async Task<ResolvedTransportProxy> ResolveDraftAsync(string config, string? id, OfferedProxy draft, CancellationToken ct = default, ProxyDestination? target = null)
    {
        var state = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        var context = ProbeContext((await ContextAsync(ct).ConfigureAwait(false)).GetValueOrDefault(config), target)
            ?? throw new TransportProxyFault("unknown-config");
        var held = id is null ? null : state.Locals.FirstOrDefault(one => one.Reference.Id == id)
            ?? throw new TransportProxyFault("proxy-not-local");
        if (held?.OwnerConfig is { } owner && owner != config)
        {
            throw new TransportProxyFault("proxy-target-denied");
        }

        var key = id ?? "draft";
        var record = held is null
            ? new CatalogTransportProxy(new ProxyReference(state.LocalSource, key), draft with { Id = key }, Local: true, OwnerConfig: config)
            : held with { Proxy = draft with { Id = key } };
        Check(record.Proxy, record.Legacy);
        CheckRuntime(record);
        if (TargetFault(record, context) is { } fault)
        {
            throw new TransportProxyFault(fault);
        }

        return new ResolvedTransportProxy(record, "", context.Target!.Host, context.Port);
    }

    /// <summary>
    /// Removes a local proxy without replacing its selections.
    /// </summary>
    public Task<bool> RemoveLocalAsync(ProxyReference reference, CancellationToken ct = default) => ChangeAsync(state =>
    {
        var held = state.Locals.FirstOrDefault(one => one.Reference == reference)
            ?? throw new TransportProxyFault("proxy-not-local");
        return (Retire(state with { Locals = [.. state.Locals.Where(one => one.Reference != reference)] }, [held]), true);
    }, ct);

    /// <summary>
    /// Saves the ordered proxy candidates of a configuration.
    /// </summary>
    public async Task ConfigureFailoverAsync(string config, ProxyFailoverPlan plan, CancellationToken ct = default, bool selectionOnly = false)
    {
        if (plan.Order.Count > 256 || plan.Disabled.Count > 256 || plan.Manual.Count > 256)
        {
            throw new TransportProxyFault("bad-proxy-command");
        }

        await EnsureSelectionAsync(config, ct).ConfigureAwait(false);
        var context = await ContextAsync(ct).ConfigureAwait(false);
        var endpoint = context.GetValueOrDefault(config);
        await ChangeAsync(state =>
        {
            var held = state.Selections.Single(one => one.Config == config);
            var published = AutomaticReferences(state, config, endpoint?.Target).ToArray();
            var known = (held.Manual ?? []).Concat(published).ToHashSet();
            if (!held.Automatic && held.Reference is { } prior)
            {
                known.Add(prior);
            }

            var enabled = selectionOnly ? ReadFailoverPlan(state, held, endpoint?.Target).Enabled : plan.Enabled;
            var candidates = Candidates(state, context).ToArray();
            foreach (var reference in plan.Manual.Distinct().Where(reference => !known.Contains(reference)))
            {
                var record = Choose(candidates.Where(one => one.Record.Reference == reference && one.Error.Length == 0), config)?.Record
                    ?? throw new TransportProxyFault("proxy-missing");
                Check(record.Proxy, record.Legacy);
                CheckRuntime(record);
                if (TargetFault(record, endpoint) is { } fault)
                {
                    throw new TransportProxyFault(fault);
                }
            }

            var manual = plan.Manual.Distinct().Where(reference => !published.Contains(reference)).ToArray();
            var previousOrder = held.Order ?? [];
            var followServerOrder = selectionOnly && plan.FollowServerOrder;
            var savedOrder = followServerOrder
                ? previousOrder.Concat(plan.Order.Where(manual.Contains)).Distinct().ToArray()
                : OrderedReferences(plan.Order, manual, published, followServerOrder: false);
            var order = OrderedReferences(savedOrder, manual, published, followServerOrder);
            var disabled = (held.Disabled ?? []).Where(reference => !order.Contains(reference))
                .Concat(plan.Disabled).Distinct().ToArray();
            var primary = order.FirstOrDefault(reference => !disabled.Contains(reference));
            if (primary is null && held.Automatic && held.Reference is { } last
                && plan.Order.Contains(last) && !disabled.Contains(last))
            {
                primary = last;
            }

            var selection = held with
            {
                Reference = primary, Automatic = true, Enabled = enabled && primary is not null,
                UserChosen = held.UserChosen || !selectionOnly, FollowServerOrder = followServerOrder,
                Order = savedOrder, Disabled = disabled, Manual = manual,
            };
            return (state with { Selections = [.. state.Selections.Select(one => one.Config == config ? selection : one)] }, true);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets the source of the proxy order.
    /// </summary>
    public async Task SetOrderModeAsync(string config, bool followServerOrder, CancellationToken ct = default)
    {
        await EnsureSelectionAsync(config, ct).ConfigureAwait(false);
        var contexts = await ContextAsync(ct).ConfigureAwait(false);
        var target = contexts.GetValueOrDefault(config)?.Target;
        await ChangeAsync(state =>
        {
            var held = state.Selections.Single(one => one.Config == config);
            if (held.UsesServerOrder == followServerOrder)
            {
                return (state, false);
            }

            var before = ReadFailoverPlan(state, held, target);
            var published = AutomaticReferences(state, config, target).ToArray();
            var savedOrder = held.Order is { Count: > 0 } previous ? previous : before.Order;
            var order = OrderedReferences(savedOrder, before.Manual, published, followServerOrder);
            var disabled = held.Disabled ?? [];
            var primary = order.FirstOrDefault(reference => !disabled.Contains(reference));
            var selection = held with
            {
                Reference = primary ?? held.Reference, Automatic = true, Enabled = before.Enabled,
                FollowServerOrder = followServerOrder, Order = savedOrder, Manual = before.Manual,
            };
            return (ReplaceSelection(state, selection), true);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Sets whether a configuration uses its selected proxies.
    /// </summary>
    public async Task SetUsageAsync(string config, bool enabled, CancellationToken ct = default)
    {
        await EnsureSelectionAsync(config, ct).ConfigureAwait(false);
        var contexts = await ContextAsync(ct).ConfigureAwait(false);
        var target = contexts.GetValueOrDefault(config)?.Target;
        await ChangeAsync(state =>
        {
            var held = state.Selections.Single(one => one.Config == config);
            var plan = ReadFailoverPlan(state, held, target);
            var selected = plan.Order.Any(reference => !plan.Disabled.Contains(reference));
            var followServerOrder = held.FollowServerOrder ?? (held.UsesServerOrder && !held.Automatic ? true : (bool?)null);
            var selection = held with
            {
                Enabled = enabled && selected, UserChosen = true, FollowServerOrder = followServerOrder,
            };
            return (ReplaceSelection(state, selection), true);
        }, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the ordered candidates for a connection.
    /// </summary>
    public async Task<IReadOnlyList<ProxyReference>?> FailoverAsync(string config, CancellationToken ct = default)
    {
        var selection = await SelectionAsync(config, ct).ConfigureAwait(false);
        return await ActiveFailoverAsync(selection, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Returns the saved proxy choices of a configuration.
    /// </summary>
    public async Task<ProxyFailoverPlan> FailoverPlanAsync(string config, CancellationToken ct = default)
    {
        var selection = await SelectionAsync(config, ct).ConfigureAwait(false);
        return await ReadFailoverPlanAsync(selection, ct).ConfigureAwait(false);
    }

    /// <summary>
    /// Projects the proxy choices of a configuration.
    /// </summary>
    public static ProxyFailoverPlan ReadFailoverPlan(TransportProxyState state, TransportProxySelection selection, string? text) =>
        ReadFailoverPlan(state, selection, ConfigServices.Target(text));

    private async Task<ProxyFailoverPlan> ReadFailoverPlanAsync(TransportProxySelection selection, CancellationToken ct, bool includeDormant = true)
    {
        var context = await ContextAsync(ct).ConfigureAwait(false);
        var state = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        return ReadFailoverPlan(state, selection, context.GetValueOrDefault(selection.Config)?.Target, includeDormant);
    }

    private static ProxyFailoverPlan ReadFailoverPlan(TransportProxyState state, TransportProxySelection selection, ServiceTarget? target,
        bool includeDormant = true)
    {
        var published = AutomaticReferences(state, selection.Config, target).ToArray();
        var manual = selection.Manual ?? [];
        var followServerOrder = selection.UsesServerOrder;
        var order = OrderedReferences(selection.Order, manual, published, followServerOrder);
        var disabled = selection.Disabled ?? [];
        if (selection.Automatic)
        {
            if (includeDormant && selection.Reference is { } previous && !disabled.Contains(previous)
                && order.All(disabled.Contains))
            {
                order = [previous, .. order];
            }

            var enabled = selection.Enabled && order.Any(reference => !disabled.Contains(reference));
            return new ProxyFailoverPlan(true, enabled, order, disabled, manual) { FollowServerOrder = followServerOrder };
        }

        if (selection.Reference is { } reference)
        {
            if (!order.Contains(reference))
            {
                order = [reference, .. order];
            }

            if (!published.Contains(reference) && !manual.Contains(reference))
            {
                manual = [.. manual, reference];
            }
        }

        var inactive = disabled.Concat(order).Where(reference => reference != selection.Reference).Distinct().ToArray();
        return new ProxyFailoverPlan(false, selection.Enabled && selection.Reference is not null, order, inactive, manual)
        {
            FollowServerOrder = followServerOrder,
        };
    }

    private async Task<IReadOnlyList<ProxyReference>?> ActiveFailoverAsync(TransportProxySelection selection, CancellationToken ct)
    {
        if (!selection.Enabled || !selection.Automatic)
        {
            return null;
        }

        var plan = await ReadFailoverPlanAsync(selection, ct, includeDormant: false).ConfigureAwait(false);
        var disabled = plan.Disabled.ToHashSet();
        var active = plan.Order.Where(reference => !disabled.Contains(reference)).ToArray();
        var expected = selection.Reference is { } primary && !disabled.Contains(primary)
            || selection.Order?.Any(reference => !disabled.Contains(reference)) == true;
        return active.Length > 0 || expected ? active : null;
    }

    private static ProxyReference[] OrderedReferences(
        IReadOnlyList<ProxyReference>? order,
        IReadOnlyList<ProxyReference> manual,
        IReadOnlyList<ProxyReference> published,
        bool followServerOrder)
    {
        if (followServerOrder)
        {
            var manualOrder = (order ?? []).Where(manual.Contains);
            return [.. published.Concat(manualOrder).Distinct()];
        }

        var permitted = manual.Concat(published).ToHashSet();
        return [.. (order ?? []).Where(permitted.Contains).Concat(published).Distinct()];
    }

    private static IEnumerable<ProxyReference> AutomaticReferences(TransportProxyState state, string config, ServiceTarget? target) =>
        state.Publications.Where(one => one.Publisher == config && one.Slot == "catalog" && one.PublishesOrder
            && one.Mark == target?.Mark() && one.Error.Length == 0).SelectMany(one => one.Records).Select(one => one.Reference);

    /// <summary>
    /// Resolves the selected proxy for the original UDP endpoint.
    /// </summary>
    public async Task<ResolvedTransportProxy?> ResolveAsync(string config, CancellationToken ct = default)
    {
        var selection = await SelectionAsync(config, ct).ConfigureAwait(false);
        if (!selection.Enabled)
        {
            return null;
        }

        var context = await ContextAsync(ct).ConfigureAwait(false);
        if (selection.Automatic)
        {
            var ordered = await ActiveFailoverAsync(selection, ct).ConfigureAwait(false);
            if (ordered is null)
            {
                return null;
            }

            var fault = default(TransportProxyFault);
            foreach (var proxy in ordered)
            {
                try
                {
                    return await ResolveReferenceAsync(config, proxy, context.GetValueOrDefault(config), context, ct).ConfigureAwait(false);
                }
                catch (TransportProxyFault ex)
                {
                    fault = ex;
                }
            }

            throw fault ?? new TransportProxyFault("proxy-missing");
        }

        return selection.Reference is { } reference
            ? await ResolveReferenceAsync(config, reference, context.GetValueOrDefault(config), context, ct).ConfigureAwait(false) : null;
    }

    /// <summary>
    /// Resolves the running reference for its original UDP endpoint.
    /// </summary>
    public async Task<ResolvedTransportProxy> ResolveRunningAsync(string config, string text, ProxyReference reference, CancellationToken ct = default)
    {
        var context = await ContextAsync(ct).ConfigureAwait(false);
        if (!context.ContainsKey(config))
        {
            throw new TransportProxyFault("unknown-config");
        }

        return await ResolveReferenceAsync(config, reference,
            new Context(ConfigServices.Target(text), ConfigServices.EndpointPort(text), config), context, ct, running: true).ConfigureAwait(false);
    }

    /// <summary>
    /// Resolves the actual transport and destination of a running session.
    /// </summary>
    public async Task<ResolvedTransportProxy?> ResolveRunningAsync(string config, RunningTransportProxy transport, CancellationToken ct = default)
    {
        if (transport.Reference is not { } reference)
        {
            return null;
        }

        var context = await ContextAsync(ct).ConfigureAwait(false);
        if (!context.ContainsKey(config))
        {
            throw new TransportProxyFault("unknown-config");
        }

        var target = new ServiceTarget(transport.TargetHost, transport.TargetPort, string.Empty, transport.ServerKey);
        return await ResolveReferenceAsync(config, reference, new Context(target, transport.TargetPort, config), context, ct, running: true).ConfigureAwait(false);
    }

    private async Task<ResolvedTransportProxy> ResolveReferenceAsync(string config, ProxyReference reference, Context? endpoint,
        IReadOnlyDictionary<string, Context> context, CancellationToken ct, bool running = false)
    {
        if (endpoint?.Target is null || endpoint.Port is < 1 or > 65535
            || Uri.CheckHostName(endpoint.Target.Host) == UriHostNameType.Unknown)
        {
            throw new TransportProxyFault("bad-endpoint");
        }

        var state = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        var candidates = Candidates(state, context).ToArray();
        var candidate = Choose(candidates.Where(one => one.Record.Reference == reference), config)
            ?? (running ? UpgradedRunning(state, candidates, reference, config) : null)
            ?? throw new TransportProxyFault("proxy-missing");
        var record = candidate.Record;
        Check(record.Proxy, record.Legacy);
        CheckRuntime(record);
        if (TargetFault(record, endpoint) is { } targetFault)
        {
            throw new TransportProxyFault(targetFault);
        }

        return new ResolvedTransportProxy(record, candidate.Publisher,
            ProxyTargetRules.NormalizeHost(endpoint.Target.Host) ?? endpoint.Target.Host, endpoint.Port, candidate.Origin);
    }

    private static Candidate? UpgradedRunning(TransportProxyState state, IReadOnlyList<Candidate> candidates,
        ProxyReference reference, string config)
    {
        var unsigned = state.Trust.FirstOrDefault(one => one.Source == reference.Source && one.Kind == "unsigned");
        if (unsigned is null || !Guid.TryParse(unsigned.AdvertisedSource, out var advertised))
        {
            return null;
        }

        var source = ProxySourceIdentity.Signed(advertised.ToString("D"));
        if (!state.Trust.Any(one => one.Source == source && one.Kind == "signed" && one.PublicKey.Length > 0))
        {
            return null;
        }

        return Choose(candidates.Where(one => one.Record.Reference == new ProxyReference(source, reference.Id)
            && state.Publications.Any(publication => publication.Publisher == one.Publisher && publication.Source == source
                && publication.Issuer == unsigned.Issuer && publication.Slot == "catalog")), config);
    }

    /// <summary>
    /// Returns public metadata from every registered source.
    /// </summary>
    public async Task<IReadOnlyList<TransportProxySummary>> ListAsync(CancellationToken ct = default)
    {
        var snapshot = await ReadSnapshotAsync(ct).ConfigureAwait(false);
        return snapshot.Summaries;
    }

    /// <summary>
    /// Reads proxy choices and public metadata from the same catalog revision.
    /// </summary>
    public async Task<(TransportProxyState State, IReadOnlyList<TransportProxySummary> Summaries)> ReadSnapshotAsync(
        CancellationToken ct = default)
    {
        var configurations = await ConfigurationsAsync(ct).ConfigureAwait(false);
        var context = DescribeConfigs(configurations);
        if (configurations.Count == 0)
        {
            var empty = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
            var localProxies = DescribeProxies(empty, context);
            return (empty, localProxies);
        }

        var (state, _) = await ChangeStateAsync(async held =>
        {
            var next = held;
            foreach (var (config, text) in configurations)
            {
                ct.ThrowIfCancellationRequested();
                var endpoint = context[config];
                next = await EnsureSelectionAsync(next, text, endpoint, ct).ConfigureAwait(false);
            }

            return (next, true);
        }, ct).ConfigureAwait(false);
        var summaries = DescribeProxies(state, context);
        return (state, summaries);
    }

    private IReadOnlyList<TransportProxySummary> DescribeProxies(
        TransportProxyState state,
        IReadOnlyDictionary<string, Context> context)
    {
        var candidates = Candidates(state, context).ToArray();
        var summaries = new List<TransportProxySummary>();
        foreach (var group in candidates.GroupBy(one => one.Record.Reference))
        {
            var chosen = Choose(group, "")!;
            var record = chosen.Record;
            var definition = record.Proxy;
            if (record.Legacy && !state.Selections.Any(one => one.Reference == record.Reference)
                && group.Any(alias => candidates.Any(one => one.Publisher == alias.Publisher && !one.Record.Legacy
                    && one.Record.Proxy.Transport == "websocket" && one.Record.Proxy.Port == definition.Port
                    && string.Equals(one.Record.Proxy.Host, definition.Host, StringComparison.OrdinalIgnoreCase)
                    && one.Record.Proxy.Path == definition.Path)))
            {
                continue;
            }

            var recordStamp = Stamp(record);
            var probe = _probes.TryGetValue(record.Reference, out var remembered) && remembered.Stamp == recordStamp
                ? remembered.Result : new TransportProxyProbeResult(TransportProxyAvailability.Unknown);
            var invalid = DefinitionFault(record);
            if (invalid.Length == 0 && !ProxyTransportModes.RuntimeSupported(record.Proxy, _fullRuntime))
            {
                invalid = "proxy-platform-unsupported";
            }
            if (invalid.Length > 0)
            {
                probe = new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, invalid);
            }

            var compatible = context.Where(pair => Choose(group, pair.Key) is { } forConfig
                && DefinitionFault(forConfig.Record).Length == 0 && ProxyTransportModes.RuntimeSupported(forConfig.Record.Proxy, _fullRuntime)
                && TargetFault(forConfig.Record, pair.Value) is null).Select(pair => pair.Key).Order(StringComparer.Ordinal).ToArray();
            var definitionStamp = group.Count() == 1 ? recordStamp : Convert.ToHexString(SHA256.HashData(
                JsonSerializer.SerializeToUtf8Bytes(group.OrderBy(one => one.Publisher, StringComparer.Ordinal)
                    .ThenBy(one => one.Record.Proxy.Updated).Select(one => new { one.Publisher, Stamp = Stamp(one.Record) }), Json)));
            summaries.Add(new TransportProxySummary(record.Reference, definition.Name, definition.Transport, definition.Host,
                definition.Port, record.Legacy ? "" : definition.Path, record.Local,
                [.. group.Select(one => one.Origin).Where(origin => origin.Length > 0).Distinct(StringComparer.Ordinal)],
                probe.Availability, probe.Fault.Length > 0 ? probe.Fault : chosen.Error, probe.Checked,
                Targets: definition.Targets, CompatibleConfigs: compatible, Legacy: record.Legacy,
                LegacyIssuer: record.LegacyIssuer, LegacyPort: record.LegacyPort,
                Aliases: [.. state.Trust.Where(one => one.Kind == "unsigned")
                    .Select(one => new ProxyReference(one.Source, record.Reference.Id))
                    .Where(one => UpgradedRunning(state, candidates, one, "")?.Record.Reference == record.Reference)],
                Http: definition.Http, Quic: definition.Quic, UseCertificate: ProxyTransportModes.UsesCertificate(definition),
                OwnerConfig: record.OwnerConfig, Scope: definition.Scope, Anonymous: definition.Anonymous, Cdn: definition.Cdn,
                Tls: definition.Tls, HasToken: definition.Auth.Credential.Length > 0, DefinitionStamp: definitionStamp, Diagnostic: probe.Diagnostic));
        }

        foreach (var reference in state.Selections.Where(one => context.ContainsKey(one.Config)).Select(one => one.Reference).OfType<ProxyReference>().Distinct()
            .Where(reference => !summaries.Any(one => one.Reference == reference)))
        {
            var retired = state.Retired.LastOrDefault(one => one.Reference == reference);
            summaries.Add(new TransportProxySummary(reference, retired?.Name ?? reference.Id, retired?.Transport ?? "",
                retired?.Host ?? "", retired?.Port ?? 0, retired?.Path ?? "", retired?.Local ?? false, retired?.Sources ?? [],
                TransportProxyAvailability.Unavailable, "proxy-missing", Missing: true,
                Http: retired?.Http, Quic: retired?.Quic, UseCertificate: retired?.UseCertificate ?? true));
        }

        return [.. summaries.OrderBy(one => one.Name, StringComparer.OrdinalIgnoreCase).ThenBy(one => one.Reference.Source, StringComparer.Ordinal)];
    }

    /// <summary>
    /// Checks a proxy through the platform transport.
    /// </summary>
    public async Task<TransportProxyProbeResult> ProbeAsync(ProxyReference reference,
        Func<CatalogTransportProxy, CancellationToken, Task<TransportProxyProbeResult>> probe, CancellationToken ct = default)
    {
        var context = await ContextAsync(ct).ConfigureAwait(false);
        var state = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
        var candidate = Choose(Candidates(state, context).Where(one => one.Record.Reference == reference), "");
        var result = candidate is null ? new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-missing")
            : DefinitionFault(candidate.Record) is { Length: > 0 } invalid ? new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, invalid)
            : !ProxyTransportModes.RuntimeSupported(candidate.Record.Proxy, _fullRuntime)
                ? new TransportProxyProbeResult(TransportProxyAvailability.Unavailable, "proxy-platform-unsupported")
            : await probe(candidate.Record, ct).ConfigureAwait(false);
        if (candidate is not null && ProxyTransportModes.Unconfirmed(candidate.Record.Proxy)
            && result.Availability == TransportProxyAvailability.Available && result.ProtocolVersion == 2)
        {
            var expected = candidate.Record;
            await ChangeAsync(held =>
            {
                CatalogTransportProxy Confirm(CatalogTransportProxy record) => record.Reference == expected.Reference
                    && Stamp(record) == Stamp(expected) ? record with { Proxy = ProxyTransportModes.ConfirmGet(record.Proxy) } : record;
                return (held with
                {
                    Locals = [.. held.Locals.Select(Confirm)],
                    Publications = [.. held.Publications.Select(one => one with { Records = [.. one.Records.Select(Confirm)] })],
                }, true);
            }, ct).ConfigureAwait(false);
            candidate = candidate with { Record = expected with { Proxy = ProxyTransportModes.ConfirmGet(expected.Proxy) } };
        }

        result = result with { Checked = DateTimeOffset.UtcNow };
        _probes[reference] = (candidate is null ? "" : Stamp(candidate.Record), result);
        return result;
    }

    /// <summary>
    /// Follows a configuration rename in its publications and choice.
    /// </summary>
    public Task<bool> RenameAsync(string oldName, string newName, CancellationToken ct = default) => ChangeAsync(state =>
        oldName == newName || !state.Publications.Any(one => one.Publisher == oldName) && !state.Selections.Any(one => one.Config == oldName)
            && !state.Locals.Any(one => one.LegacyPublisher == oldName || one.OwnerConfig == oldName) ? (state, false) : (state with
        {
            Publications = [.. state.Publications.Where(one => one.Publisher != newName).Select(one => one.Publisher == oldName ? one with
            {
                Publisher = newName,
                Records = [.. one.Records.Select(record => record.LegacyPublisher == oldName ? record with { LegacyPublisher = newName } : record)],
            } : one)],
            Selections = [.. state.Selections.Where(one => one.Config != newName || !state.Selections.Any(other => other.Config == oldName))
                .Select(one => one.Config == oldName ? one with { Config = newName } : one)],
            Locals = [.. state.Locals.Select(one => one with { LegacyPublisher = one.LegacyPublisher == oldName ? newName : one.LegacyPublisher,
                OwnerConfig = one.OwnerConfig == oldName ? newName : one.OwnerConfig })],
        }, true), ct);

    /// <summary>
    /// Withdraws the publications and choice of a removed configuration.
    /// </summary>
    public Task<bool> ForgetAsync(string config, CancellationToken ct = default) => ChangeAsync(state =>
    {
        var withdrawn = state.Publications.Where(one => one.Publisher == config).SelectMany(one => one.Records)
            .Concat(state.Locals.Where(one => one.LegacyPublisher == config)).ToArray();
        var sources = state.Publications.Where(one => one.Publisher == config).Select(one => one.Origin).ToArray();
        return (Retire(state with
        {
            Publications = [.. state.Publications.Where(one => one.Publisher != config)],
            Locals = [.. state.Locals.Where(one => one.LegacyPublisher != config)],
            Selections = [.. state.Selections.Where(one => one.Config != config)],
        }, withdrawn, sources), true);
    }, ct);

    private static (TransportProxyState State, bool Changed) Synchronize(TransportProxyState state, string publisher, ServiceTarget target, ServerOffer offer, int endpointPort)
    {
        var legacy = offer.Ours && offer.WebSocketPort > 0
            ? new CatalogTransportProxy(new ProxyReference(ProxySourceIdentity.Legacy(target.ServerKey), "legacy"),
                new OfferedProxy("legacy", LegacyName(publisher), "websocket", target.Host, offer.WebSocketPort, offer.WebSocketPath,
                    new OfferedProxyTls(target.TlsName.Length > 0 ? target.TlsName : target.Host, target.TlsPin), new OfferedProxyAuth("legacy", ""), DateTimeOffset.MinValue),
                Legacy: true, LegacyIssuer: target.ServerKey, LegacyPort: endpointPort > 0 ? endpointPort : target.Port,
                LegacyPublisher: publisher, LegacyOffered: true)
            : null;
        var previousLegacy = state.Publications.FirstOrDefault(one => one.Publisher == publisher && one.Slot == "legacy");
        if (legacy is not null && endpointPort == 0 && previousLegacy?.Records.FirstOrDefault() is { } prior)
        {
            legacy = legacy with { LegacyPort = prior.LegacyPort };
        }

        var next = state;
        if (offer.Ours)
        {
            var reference = new ProxyReference(ProxySourceIdentity.Legacy(target.ServerKey), "legacy");
            var upgraded = next.Locals.Where(one => one.Legacy && one.LegacyPublisher == publisher && one.LegacyIssuer == target.ServerKey).ToArray();
            var references = upgraded.Select(one => one.Reference).ToHashSet();
            next = Retire(next with
            {
                Locals = [.. next.Locals.Where(one => !references.Contains(one.Reference))],
                Selections = [.. next.Selections.Select(one => RemapSelection(one,
                    prior => references.Contains(prior) ? reference : prior))],
            }, upgraded);
        }

        next = Replace(next, new TransportProxyPublication(publisher, target.Mark(), target.ServerKey,
            legacy?.Reference.Source ?? "", legacy is null ? [] : [legacy], target.Host, Slot: "legacy"));
        return (offer.Ours ? SynchronizeCatalog(next, publisher, target, offer.ProxyCatalog, offer.HasProxyCatalog)
            : SynchronizeCatalog(next, publisher, target, null, false), true);
    }

    private static TransportProxyState Bootstrap(
        TransportProxyState state,
        string publisher,
        string text,
        ServiceTarget target,
        bool acceptedSubscription = false)
    {
        var payload = ConfigServices.ProxyList(text);
        if (payload.Length > 1024 * 1024)
        {
            return state;
        }

        var previous = state.Publications.FirstOrDefault(one => one.Publisher == publisher && one.Slot == "catalog" && one.Mark == target.Mark());
        if (payload.Length == 0)
        {
            return previous is { Automatic: true, BootstrapStamp.Length: > 0 }
                ? Replace(state, previous with { Records = [], Automatic = false, BootstrapStamp = "" })
                : state;
        }

        var stamp = Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(payload)));
        if (!acceptedSubscription && previous?.BootstrapStamp == stamp)
        {
            return state;
        }

        try
        {
            using var document = JsonDocument.Parse(Convert.FromBase64String(payload));
            if (OfferedProxyCatalog.Read(document.RootElement) is not { Version: 2, Proof: not null } catalog
                || !acceptedSubscription && catalog.Automatic != true && catalog.UseProxyByDefault is null)
            {
                return state;
            }

            return SynchronizeCatalog(state, publisher, target, catalog, true, stamp);
        }
        catch (Exception ex) when (ex is FormatException or JsonException)
        {
            return state;
        }
    }

    private static TransportProxyState SynchronizeCatalog(TransportProxyState next, string publisher, ServiceTarget target,
        OfferedProxyCatalog? catalog, bool offered, string? bootstrapStamp = null)
    {
        var previous = next.Publications.FirstOrDefault(one => one.Publisher == publisher && one.Slot == "catalog");
        if (!offered)
        {
            if (previous is { Source.Length: > 0 } && next.Trust.Any(one => one.Source == previous.Source && one.Kind == "signed"))
            {
                return Replace(next, previous with { Error = "proxy-source-downgrade" });
            }

            return Replace(next, new TransportProxyPublication(publisher, target.Mark(), target.ServerKey, "", [], target.Host));
        }

        if (catalog is null)
        {
            return Error(next, previous, publisher, target, "proxy-catalog-invalid");
        }

        var source = catalog.Source;
        var identity = "";
        var signed = catalog.Proof is not null;
        if (signed && !ProxySourceIdentity.Verify(catalog, target.ServerKey, out identity))
        {
            return bootstrapStamp is not null ? next : Error(next, previous, publisher, target, "proxy-source-invalid");
        }

        var trust = next.Trust.ToList();
        if (signed)
        {
            var advertised = source;
            source = ProxySourceIdentity.Signed(source);
            var pinned = trust.FirstOrDefault(one => one.Source == source && one.Kind == "signed");
            if (pinned is not null && pinned.PublicKey != identity)
            {
                return bootstrapStamp is not null ? next : Error(next, previous, publisher, target, "proxy-source-conflict");
            }

            if (pinned is null)
            {
                trust.Add(new TransportProxyTrust(source, "signed", identity, AdvertisedSource: advertised));
            }

            var unsigned = ProxySourceIdentity.Unsigned(advertised, target.ServerKey);
            if (previous is not null && previous.Source == unsigned && previous.Issuer == target.ServerKey && previous.Mark == target.Mark())
            {
                next = next with
                {
                    Selections = [.. next.Selections.Select(one => RemapSelection(one,
                        reference => reference.Source == unsigned ? reference with { Source = source } : reference))],
                };
            }
        }
        else
        {
            if (trust.Any(one => one.Source == ProxySourceIdentity.Signed(source) && one.Kind == "signed"))
            {
                return Error(next, previous, publisher, target, "proxy-source-downgrade");
            }

            source = ProxySourceIdentity.Unsigned(source, target.ServerKey);
            if (!trust.Any(one => one.Source == source))
            {
                trust.Add(new TransportProxyTrust(source, "unsigned", Issuer: target.ServerKey, AdvertisedSource: catalog.Source));
            }
        }

        OfferedProxy KeepProof(OfferedProxy item) => ProxyTransportModes.Normalize(item,
            previous?.Source == source ? previous.Records.FirstOrDefault(one => one.Proxy.Id == item.Id)?.Proxy : null);

        next = next with { Trust = trust };
        var mark = target.Mark();
        var automatic = signed && (catalog.Automatic ?? previous?.Automatic ?? false);
        var stamp = bootstrapStamp ?? previous?.BootstrapStamp ?? "";
        var records = catalog.Items.Select(item =>
        {
            var reference = new ProxyReference(source, item.Id);
            var definition = KeepProof(item);
            return new CatalogTransportProxy(reference, definition);
        }).ToArray();
        var publication = new TransportProxyPublication(publisher, mark, target.ServerKey, source, records, target.Host,
            Automatic: automatic, BootstrapStamp: stamp)
        {
            UseProxyByDefault = signed ? catalog.UseProxyByDefault : null,
        };
        return Replace(next, publication);
    }

    private static TransportProxySelection RemapSelection(TransportProxySelection selection, Func<ProxyReference, ProxyReference> map)
    {
        IReadOnlyList<ProxyReference>? Remap(IReadOnlyList<ProxyReference>? references) =>
            references is null ? null : [.. references.Select(map).Distinct()];

        return selection with
        {
            Reference = selection.Reference is { } reference ? map(reference) : null,
            Order = Remap(selection.Order),
            Disabled = Remap(selection.Disabled),
            Manual = Remap(selection.Manual),
        };
    }

    private static TransportProxyState Error(TransportProxyState state, TransportProxyPublication? previous, string publisher, ServiceTarget target, string error) =>
        Replace(state, previous is null ? new TransportProxyPublication(publisher, target.Mark(), target.ServerKey, "", [], target.Host, error)
            : previous with { Error = error });

    private static TransportProxyState Replace(TransportProxyState state, TransportProxyPublication publication)
    {
        var previous = state.Publications.FirstOrDefault(one => one.Publisher == publication.Publisher && one.Slot == publication.Slot);
        var retired = previous?.Records.Where(record => !publication.Records.Any(one => one.Reference == record.Reference)) ?? [];
        return Retire(state with { Publications = [.. state.Publications.Where(one => one.Publisher != publication.Publisher || one.Slot != publication.Slot), publication] }, retired,
            previous is { Origin.Length: > 0 } ? [previous.Origin] : null);
    }

    private static TransportProxyState Retire(TransportProxyState state, IEnumerable<CatalogTransportProxy> records, IEnumerable<string>? sources = null)
    {
        var retired = state.Retired.ToList();
        foreach (var record in records)
        {
            var remembered = retired.LastOrDefault(one => one.Reference == record.Reference);
            var origins = record.Local ? null : state.Publications.Where(one => one.Records.Any(item => item.Reference == record.Reference))
                .Select(one => one.Origin).Concat(sources ?? []).Concat(remembered?.Sources ?? [])
                .Where(one => one.Length > 0).Distinct(StringComparer.Ordinal).OrderBy(one => one, StringComparer.Ordinal).ToArray();
            retired.RemoveAll(one => one.Reference == record.Reference);
            retired.Add(new RetiredTransportProxy(record.Reference, record.Proxy.Name, record.Proxy.Transport, record.Proxy.Host,
                record.Proxy.Port, record.Legacy ? "" : record.Proxy.Path, record.Local, origins,
                record.Proxy.Http, record.Proxy.Quic, ProxyTransportModes.UsesCertificate(record.Proxy)));
        }

        return state with { Retired = retired };
    }

    private TransportProxyState DefaultSelection(TransportProxyState state, string config, Context endpoint)
    {
        var selection = state.Selections.FirstOrDefault(one => one.Config == config);
        if (selection is null || endpoint.Target is null)
        {
            return state;
        }

        var mark = endpoint.Target.Mark();
        var publication = state.Publications.FirstOrDefault(one =>
            one.Publisher == config && one.Slot == "catalog" && one.Mark == mark && one.Error.Length == 0);
        var acceptsServerCatalog = !selection.UserChosen || selection.Automatic
            || selection.UsesServerOrder && selection.Reference is null;
        if (publication?.UseProxyByDefault is { } configured && acceptsServerCatalog)
        {
            var published = AutomaticReferences(state, config, endpoint.Target).ToArray();
            var eligible = publication.Records.Where(record => DefinitionFault(record).Length == 0
                && ProxyTransportModes.RuntimeSupported(record.Proxy, _fullRuntime) && TargetFault(record, endpoint) is null)
                .Select(record => record.Reference).ToHashSet();
            var manual = selection.Manual ?? [];
            var disabled = selection.Disabled ?? [];
            var order = OrderedReferences(selection.Order, manual, published, selection.UsesServerOrder);
            var primary = order.FirstOrDefault(reference =>
                !disabled.Contains(reference) && (eligible.Contains(reference) || manual.Contains(reference)));
            var enabled = selection.UserChosen ? selection.Enabled
                : configured && published.Any(eligible.Contains) && primary is not null;
            var next = selection with
            {
                Automatic = selection.Automatic || publication.PublishesOrder,
                Enabled = enabled,
                Reference = primary ?? selection.Reference,
            };
            return next == selection ? state : ReplaceSelection(state, next);
        }

        if (selection.UserChosen)
        {
            return state;
        }

        if (selection.Automatic || selection.Reference is not null)
        {
            if (publication is null || !selection.Enabled)
            {
                return state;
            }

            var disabled = selection with { Enabled = false };
            return ReplaceSelection(state, disabled);
        }

        if (state.Publications.Any(one => one.Publisher == config && one.Mark == mark && one.Automatic))
        {
            var primary = AutomaticReferences(state, config, endpoint.Target).FirstOrDefault();
            return primary is null ? state : state with
            {
                Selections = [.. state.Selections.Select(one => one.Config == config
                    ? one with { Automatic = true, Enabled = false, Reference = primary } : one)],
            };
        }

        var candidate = state.Publications.Where(one => one.Publisher == config && one.Mark == endpoint.Target.Mark() && one.Error.Length == 0)
            .SelectMany(one => one.Records).Where(one => !one.Local && DefinitionFault(one).Length == 0
                && ProxyTransportModes.RuntimeSupported(one.Proxy, _fullRuntime) && TargetFault(one, endpoint) is null
                && (!_probes.TryGetValue(one.Reference, out var probe) || probe.Stamp != Stamp(one)
                    || probe.Result.Availability != TransportProxyAvailability.Unavailable))
            .OrderBy(one => one.Legacy).ThenBy(one => one.Reference.Id, StringComparer.Ordinal).FirstOrDefault();
        return candidate is null ? state : state with
        {
            Selections = [.. state.Selections.Select(one => one.Config == config ? one with { Reference = candidate.Reference, Enabled = false } : one)],
        };
    }

    private static TransportProxyState ReplaceSelection(TransportProxyState state, TransportProxySelection selection) => state with
    {
        Selections = [.. state.Selections.Select(one => one.Config == selection.Config ? selection : one)],
    };

    private static (TransportProxyState State, bool Changed) Migrate(TransportProxyState state, string name, string? text, ConfigTransport? transport, ServerOffer? offer)
    {
        if (state.Selections.Any(one => one.Config == name))
        {
            return (state, false);
        }

        if (transport?.UseWebSocket != true)
        {
            return (state with { Selections = [.. state.Selections, new TransportProxySelection(name, null, Enabled: false, UserChosen: false)] }, true);
        }

        var target = ConfigServices.Target(text);
        var front = WsEndpoint.Of(text, offer, transport);
        if (offer is { Ours: true } && target is not null)
        {
            var reference = new ProxyReference(ProxySourceIdentity.Legacy(target.ServerKey), "legacy");
            var record = front is null ? null : new CatalogTransportProxy(reference,
                Definition("legacy", "WebSocket " + name, front.Value), Legacy: true, LegacyIssuer: target.ServerKey,
                LegacyPort: ConfigServices.EndpointPort(text), LegacyPublisher: name, LegacyOffered: true);
            var next = Replace(state, new TransportProxyPublication(name, target.Mark(), target.ServerKey, reference.Source,
                record is null ? [] : [record], target.Host, Slot: "legacy"));
            return (next with { Selections = [.. next.Selections, new TransportProxySelection(name, reference)] }, true);
        }

        var held = state.Locals.FirstOrDefault(one => one.Legacy && one.LegacyPublisher == name);
        var localReference = held?.Reference ?? new ProxyReference(state.LocalSource, Guid.NewGuid().ToString("N"));
        var local = front is null ? null : new CatalogTransportProxy(localReference,
            Definition(localReference.Id, "WebSocket " + name, front.Value), Local: true, Legacy: true,
            LegacyIssuer: target?.ServerKey ?? "", LegacyPort: ConfigServices.EndpointPort(text), LegacyPublisher: name, OwnerConfig: name);
        return (state with
        {
            Locals = local is null ? state.Locals : [.. state.Locals.Where(one => one.Reference != localReference), local],
            Selections = [.. state.Selections, new TransportProxySelection(name, localReference)],
        }, true);
    }

    private static OfferedProxy Definition(string id, string name, WsEndpoint front) => new(id, name.Length > 64 ? name[..64] : name,
        "websocket", front.Host, front.Port, front.PathPrefix.Trim('/'), new OfferedProxyTls(front.ServerName.Length > 0 ? front.ServerName : front.Host, front.Pin, front.UseCertificate),
        new OfferedProxyAuth("legacy", front.Credentials), DateTimeOffset.MinValue);

    private static string LegacyName(string publisher)
    {
        var name = "WebSocket " + publisher;
        return name.Length > 64 ? name[..64] : name;
    }

    private static string DefinitionFault(CatalogTransportProxy record)
    {
        try
        {
            Check(record.Proxy, record.Legacy);
            return "";
        }
        catch (TransportProxyFault ex)
        {
            return ex.Code;
        }
    }

    private static void Check(OfferedProxy proxy, bool legacy)
    {
        if (proxy is not { Tls: { ServerName: not null, Pin: not null }, Auth: { Scheme: not null, Credential: not null } })
        {
            throw new TransportProxyFault("bad-proxy");
        }

        if (!ProxyTargetRules.Valid(proxy.Targets))
        {
            throw new TransportProxyFault("bad-proxy-targets");
        }

        if (legacy)
        {
            if (!proxy.Tls.Enabled || Uri.CheckHostName(proxy.Tls.ServerName) == UriHostNameType.Unknown
                || proxy.Tls.Pin.Length != 0 && (proxy.Tls.Pin.Length != 64 || !proxy.Tls.Pin.All(char.IsAsciiHexDigit))
                || proxy.Transport != "websocket" || !WsEndpoint.Dials(new WsEndpoint(proxy.Host, proxy.Port, proxy.Path, proxy.Auth.Credential).Address())
                || proxy.Port is < 1 or > 65535)
            {
                throw new TransportProxyFault("bad-proxy");
            }

            return;
        }

        if (!OfferedProxyCatalog.Valid(proxy))
        {
            throw new TransportProxyFault("bad-proxy");
        }
    }

    private static Context? ProbeContext(Context? context, ProxyDestination? target)
    {
        if (target is null)
        {
            return context;
        }
        if (ProxyTargetRules.NormalizeHost(target.Host) is not { } host || target.Port is < 1 or > 65535)
        {
            throw new TransportProxyFault("bad-proxy-target");
        }

        return context?.Target is { } endpoint ? context with { Target = endpoint with { Host = host }, Port = target.Port } : context;
    }

    private sealed record Context(ServiceTarget? Target, int Port, string Config = "");
    private sealed record Candidate(CatalogTransportProxy Record, string Publisher, string Origin, string Error = "");

    private void CheckRuntime(CatalogTransportProxy record)
    {
        if (!ProxyTransportModes.RuntimeSupported(record.Proxy, _fullRuntime))
        {
            throw new TransportProxyFault("proxy-platform-unsupported");
        }
    }

    private static string? TargetFault(CatalogTransportProxy record, Context? endpoint)
    {
        if (endpoint?.Target is null || endpoint.Port is < 1 or > 65535)
        {
            return "bad-endpoint";
        }

        if (record.Legacy && (record.LegacyIssuer != endpoint.Target.ServerKey || record.LegacyPort != endpoint.Port))
        {
            return "proxy-legacy-target";
        }
        if (record.Local && record.OwnerConfig is { } owner && endpoint.Config != owner)
        {
            return "proxy-target-denied";
        }

        if (!ProxyTargetRules.Valid(record.Proxy.Targets))
        {
            return "bad-proxy-targets";
        }

        return record.Proxy.Targets?.Restricted != true || ProxyTargetRules.Allows(record.Proxy.Targets, endpoint.Target.Host, endpoint.Port)
            ? null : "proxy-target-denied";
    }

    private async Task<IReadOnlyDictionary<string, Context>> ContextAsync(CancellationToken ct)
    {
        var configurations = await ConfigurationsAsync(ct).ConfigureAwait(false);
        return DescribeConfigs(configurations);
    }

    private static IReadOnlyDictionary<string, Context> DescribeConfigs(IReadOnlyDictionary<string, string> configurations)
    {
        var result = new Dictionary<string, Context>(configurations.Count, StringComparer.Ordinal);
        foreach (var (name, text) in configurations)
        {
            result[name] = DescribeConfig(name, text);
        }

        return result;
    }

    private static Context DescribeConfig(string name, string text)
    {
        var target = ConfigServices.Target(text);
        var port = ConfigServices.EndpointPort(text);
        return new Context(target, port, name);
    }

    private async Task<IReadOnlyDictionary<string, string>> ConfigurationsAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _configurations) is { } configurations)
        {
            return await configurations(ct).ConfigureAwait(false);
        }

        var records = new Dictionary<string, string>(StringComparer.Ordinal);
        foreach (var name in await _store.ListConfigNamesAsync(ct).ConfigureAwait(false))
        {
            if (await _store.GetConfigTextAsync(name, ct).ConfigureAwait(false) is { } text)
            {
                records[name] = text;
            }
        }

        return records;
    }

    private static IEnumerable<Candidate> Candidates(TransportProxyState state, IReadOnlyDictionary<string, Context> context)
    {
        foreach (var record in state.Locals)
        {
            if (!record.Legacy || context.TryGetValue(record.LegacyPublisher, out var owner)
                && owner.Target?.ServerKey == record.LegacyIssuer && owner.Port == record.LegacyPort)
            {
                yield return new Candidate(record, "", "");
            }
        }

        foreach (var publication in state.Publications)
        {
            if (!context.TryGetValue(publication.Publisher, out var owner) || owner.Target?.Mark() != publication.Mark)
            {
                continue;
            }

            foreach (var record in publication.Records)
            {
                yield return new Candidate(record, publication.Publisher, publication.Origin, publication.Error);
            }
        }
    }

    private static Candidate? Choose(IEnumerable<Candidate> candidates, string config) => candidates
        .OrderBy(one => one.Publisher == config ? 0 : 1)
        .ThenByDescending(one => one.Record.Proxy.Updated)
        .ThenBy(one => one.Publisher, StringComparer.Ordinal).FirstOrDefault();

    private static string Stamp(CatalogTransportProxy record) => Convert.ToHexString(SHA256.HashData(Encoding.UTF8.GetBytes(JsonSerializer.Serialize(record, Json))));

    private async Task<T> ChangeAsync<T>(Func<TransportProxyState, (TransportProxyState State, T Result)> update, CancellationToken ct)
    {
        var (_, result) = await ChangeStateAsync(held => ValueTask.FromResult(update(held)), ct).ConfigureAwait(false);
        return result;
    }

    private async Task<(TransportProxyState State, T Result)> ChangeStateAsync<T>(
        Func<TransportProxyState, ValueTask<(TransportProxyState State, T Result)>> update,
        CancellationToken ct)
    {
        for (var attempt = 0; attempt < 32; attempt++)
        {
            ct.ThrowIfCancellationRequested();
            var held = await _store.GetTransportProxyStateAsync(ct).ConfigureAwait(false);
            var initialized = held.LocalSource.Length == 0 ? held with { LocalSource = Guid.NewGuid().ToString("D") } : held;
            var migrated = MigrateLocalOwners(initialized);
            var (next, result) = await update(migrated).ConfigureAwait(false);
            if (ReferenceEquals(held, next))
            {
                return (held, result);
            }

            next = Normalize(next);
            if (Normalize(held).ToPayload() == next.ToPayload())
            {
                return (held, result);
            }

            next = next with { Revision = checked(held.Revision + 1) };
            if (await _store.TrySaveTransportProxyStateAsync(next, held.Revision, ct).ConfigureAwait(false))
            {
                return (next, result);
            }

            await Task.Yield();
        }

        throw new TransportProxyFault("proxy-catalog-busy");
    }

    private static TransportProxyState MigrateLocalOwners(TransportProxyState state)
    {
        if (state.Version >= 2)
        {
            return state;
        }

        var locals = new List<CatalogTransportProxy>();
        var selections = state.Selections.ToArray();
        foreach (var record in state.Locals)
        {
            var owners = selections.Where(one => one.Reference == record.Reference).Select(one => one.Config)
                .Distinct(StringComparer.Ordinal).Order(StringComparer.Ordinal).ToArray();
            if (record.OwnerConfig is not null || owners.Length == 0)
            {
                locals.Add(record);
                continue;
            }

            for (var at = 0; at < owners.Length; at++)
            {
                var owner = owners[at];
                var key = at == 0 ? record.Reference.Id : Convert.ToHexStringLower(SHA256.HashData(
                    Encoding.UTF8.GetBytes("proxy-owner-v1\n" + record.Reference.Source + "\n" + record.Reference.Id + "\n" + owner)));
                var reference = record.Reference with { Id = key };
                locals.Add(record with { Reference = reference, Proxy = record.Proxy with { Id = key }, OwnerConfig = owner });
                for (var selected = 0; selected < selections.Length; selected++)
                {
                    if (selections[selected].Config == owner && selections[selected].Reference == record.Reference)
                    {
                        selections[selected] = selections[selected] with { Reference = reference };
                    }
                }
            }
        }

        return state with { Version = 2, Locals = locals, Selections = selections };
    }

    private static TransportProxyState Normalize(TransportProxyState state) => state with
    {
        Locals = [.. state.Locals.OrderBy(one => one.Reference.Source, StringComparer.Ordinal).ThenBy(one => one.Reference.Id, StringComparer.Ordinal)],
        Publications = [.. state.Publications.OrderBy(one => one.Publisher, StringComparer.Ordinal).ThenBy(one => one.Slot, StringComparer.Ordinal)
            .Select(one => one.PublishesOrder ? one
                : one with { Records = [.. one.Records.OrderBy(record => record.Reference.Source, StringComparer.Ordinal)
                    .ThenBy(record => record.Reference.Id, StringComparer.Ordinal)] })],
        Trust = [.. state.Trust.OrderBy(one => one.Source, StringComparer.Ordinal).ThenBy(one => one.Kind, StringComparer.Ordinal)],
        Selections = [.. state.Selections.OrderBy(one => one.Config, StringComparer.Ordinal)],
        Retired = [.. state.Retired.OrderBy(one => one.Reference.Source, StringComparer.Ordinal).ThenBy(one => one.Reference.Id, StringComparer.Ordinal)],
    };
}
