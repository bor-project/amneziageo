using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Handles common transport proxy commands.
/// </summary>
public static class TransportProxyCommands
{
    /// <summary>
    /// Executes a transport proxy command.
    /// </summary>
    public static async Task<IpcAck?> TryExecuteAsync(IStateStore store, IpcCommand command, CancellationToken ct = default,
        Func<CatalogTransportProxy, CancellationToken, Task<TransportProxyProbeResult>>? probe = null,
        IReadOnlyCollection<string>? running = null, Action<string>? changed = null,
        IReadOnlyDictionary<string, RunningTransportProxy>? actual = null,
        Func<ResolvedTransportProxy, CancellationToken, Task<TransportProxyProbeResult>>? probeTarget = null)
    {
        var planEdit = command.Op == IpcContract.OpProxyFailover && command.Args.Count is 2 or 3;
        var affected = planEdit ? (running ?? []).Where(config => config == command.Args[0]).ToArray() : running ?? [];
        var before = changed is not null && (planEdit
            || command.Op is IpcContract.OpSaveTransportProxy or IpcContract.OpRemoveTransportProxy or IpcContract.OpSelectTransportProxy)
            ? await TransportProxyChanges.CaptureAsync(store, affected, ct,
                command.Op == IpcContract.OpSelectTransportProxy ? null : actual, compareSelection: planEdit).ConfigureAwait(false)
            : null;
        var ack = await ExecuteAsync(store, command, ct, probe, probeTarget).ConfigureAwait(false);
        if (ack is { Ok: true } && before is not null)
        {
            foreach (var config in await before.ChangedAsync(ct).ConfigureAwait(false))
            {
                changed!(config);
            }
        }

        return ack;
    }

    private static async Task<IpcAck?> ExecuteAsync(IStateStore store, IpcCommand command, CancellationToken ct,
        Func<CatalogTransportProxy, CancellationToken, Task<TransportProxyProbeResult>>? probe,
        Func<ResolvedTransportProxy, CancellationToken, Task<TransportProxyProbeResult>>? probeTarget)
    {
        if (command.Op is not (IpcContract.OpListTransportProxies or IpcContract.OpGetTransportProxy
            or IpcContract.OpSaveTransportProxy or IpcContract.OpRemoveTransportProxy
            or IpcContract.OpSelectTransportProxy or IpcContract.OpProxyFailover or IpcContract.OpProbeTransportProxy or IpcContract.OpProbeTransportProxyDraft))
        {
            return null;
        }

        try
        {
            var catalog = TransportProxyCatalog.For(store);
            var args = command.Args;
            switch (command.Op)
            {
                case IpcContract.OpListTransportProxies when args.Count == 0:
                    return Reply(await catalog.ListAsync(ct).ConfigureAwait(false));

                case IpcContract.OpGetTransportProxy when args.Count == 1:
                    return await catalog.LocalAsync(Reference(args[0]), ct).ConfigureAwait(false) is { } local
                        ? Reply(local) : new IpcAck(false, "proxy-not-local");

                case IpcContract.OpSaveTransportProxy when args.Count is 2 or 3:
                    var draft = JsonSerializer.Deserialize<OfferedProxy>(args[1], IpcJson.Options)
                        ?? throw new TransportProxyFault("bad-proxy");
                    return Reply(await catalog.SaveLocalAsync(args[0].Length == 0 ? null : args[0], draft, ct,
                        args.Count == 3 ? args[2] : null).ConfigureAwait(false));

                case IpcContract.OpRemoveTransportProxy when args.Count == 1:
                    await catalog.RemoveLocalAsync(Reference(args[0]), ct).ConfigureAwait(false);
                    return new IpcAck(true, "");

                case IpcContract.OpProxyFailover when args.Count == 1:
                    return Reply(await catalog.FailoverPlanAsync(args[0], ct).ConfigureAwait(false));

                case IpcContract.OpProxyFailover when args.Count == 2 && args[1] is "on" or "off":
                    await catalog.SetUsageAsync(args[0], args[1] == "on", ct).ConfigureAwait(false);
                    return Reply(await catalog.FailoverPlanAsync(args[0], ct).ConfigureAwait(false));

                case IpcContract.OpProxyFailover when args.Count == 2 && args[1] is "server" or "custom":
                    await catalog.SetOrderModeAsync(args[0], args[1] == "server", ct).ConfigureAwait(false);
                    return Reply(await catalog.FailoverPlanAsync(args[0], ct).ConfigureAwait(false));

                case IpcContract.OpProxyFailover when args.Count == 2 || args.Count == 3 && args[2] == "selection":
                    var plan = JsonSerializer.Deserialize<ProxyFailoverPlan>(args[1], IpcJson.Options)
                        ?? throw new TransportProxyFault("bad-proxy-command");
                    await catalog.ConfigureFailoverAsync(args[0], plan, ct, selectionOnly: args.Count == 3).ConfigureAwait(false);
                    return Reply(await catalog.FailoverPlanAsync(args[0], ct).ConfigureAwait(false));

                case IpcContract.OpSelectTransportProxy when args.Count == 2 || args.Count == 3 && args[2] is "on" or "off":
                    await catalog.SelectAsync(args[0], args[1] == "null" ? null : Reference(args[1]), ct,
                        args.Count == 2 || args[2] == "on").ConfigureAwait(false);
                    return new IpcAck(true, "");

                case IpcContract.OpProbeTransportProxy when args.Count == 5 && args[1].Length == 0:
                    var draftCandidate = await catalog.ResolveImportedCandidateAsync(Reference(args[0]),
                        Destination(args[2], args[3]), args[4], ct).ConfigureAwait(false);
                    return Reply(await ProbeCandidateAsync(draftCandidate, store, ct, probeTarget).ConfigureAwait(false));

                case IpcContract.OpProbeTransportProxy when args.Count is 2 or 4:
                    var candidate = await catalog.ResolveCandidateAsync(args[1], Reference(args[0]), ct, args.Count == 4 ? Destination(args[2], args[3]) : null).ConfigureAwait(false);
                    return Reply(await ProbeCandidateAsync(candidate, store, ct, probeTarget).ConfigureAwait(false));

                case IpcContract.OpProbeTransportProxyDraft when args.Count is 3 or 5:
                    var proposed = JsonSerializer.Deserialize<OfferedProxy>(args[2], IpcJson.Options)
                        ?? throw new TransportProxyFault("bad-proxy");
                    var resolved = await catalog.ResolveDraftAsync(args[0], args[1].Length == 0 ? null : args[1], proposed, ct,
                        args.Count == 5 ? Destination(args[3], args[4]) : null).ConfigureAwait(false);
                    return Reply(await ProbeCandidateAsync(resolved, store, ct, probeTarget).ConfigureAwait(false));

                case IpcContract.OpProbeTransportProxy when args.Count == 1:
                    return Reply(await catalog.ProbeAsync(Reference(args[0]), probe ?? (async (record, token) =>
                        await TransportProxyProbes.CheckAsync(record, token, legacyConfig: record.Legacy
                            ? await store.GetConfigTextAsync(record.LegacyPublisher, token).ConfigureAwait(false) : null).ConfigureAwait(false)), ct).ConfigureAwait(false));

                default:
                    return new IpcAck(false, "bad-proxy-command");
            }
        }
        catch (TransportProxyFault ex)
        {
            return new IpcAck(false, ex.Code);
        }
        catch (Exception ex) when (ex is JsonException or ArgumentException or NullReferenceException)
        {
            return new IpcAck(false, "bad-proxy");
        }
    }

    private static async Task<TransportProxyProbeResult> ProbeCandidateAsync(
        ResolvedTransportProxy candidate,
        IStateStore store,
        CancellationToken ct,
        Func<ResolvedTransportProxy, CancellationToken, Task<TransportProxyProbeResult>>? probeTarget)
    {
        if (probeTarget is not null)
        {
            return await probeTarget(candidate, ct).ConfigureAwait(false);
        }
        var legacyConfig = candidate.Record.LegacyOffered
            ? await store.GetConfigTextAsync(candidate.Record.LegacyPublisher, ct).ConfigureAwait(false) : null;
        return await TransportProxyProbes.CheckAsync(candidate.Record, ct, legacyConfig: legacyConfig,
            target: new ProxyDestination(candidate.TargetHost, candidate.TargetPort)).ConfigureAwait(false);
    }

    private static ProxyDestination Destination(string host, string port)
    {
        if (ProxyTargetRules.NormalizeHost(host) is not { } normalized || !int.TryParse(port, out var number) || number is < 1 or > 65535)
        {
            throw new TransportProxyFault("bad-proxy-target");
        }
        return new ProxyDestination(normalized, number);
    }

    private static ProxyReference Reference(string payload)
    {
        var reference = JsonSerializer.Deserialize<ProxyReference>(payload, IpcJson.Options);
        if (reference is null || !Guid.TryParse(reference.Source, out var source) || source == Guid.Empty
            || reference.Id is not { Length: > 0 and <= 64 }
            || !reference.Id.All(letter => char.IsAsciiLetterOrDigit(letter) || letter is '-' or '_'))
        {
            throw new TransportProxyFault("bad-proxy-reference");
        }

        return reference with { Source = source.ToString("D") };
    }

    private static IpcAck Reply<T>(T value) => new(true, JsonSerializer.Serialize(value, IpcJson.Options));
}
