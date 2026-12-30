using System.Globalization;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Ipc.Fleet;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// Answers the window while the machine keeps several tunnels up: the set rides the snapshot, and the requests
/// that move it are the mode's own. With the flag off it is the broker below it, to the line.
/// </summary>
internal sealed partial class FleetStatusBroker(
    GeoFileUpdater geoFileUpdater,
    GeoUpdateChecker geoUpdateChecker,
    AgentControl control,
    SettingsStore settingsStore,
    UpdateChecker updateChecker,
    UpdateState updateState,
    RouteManager routes,
    LogLevelController logLevel,
    LogLevelWatcher logSettings,
    DiagnosticsCollector diagnostics,
    SqliteLogStore logStore,
    ScopedStoreFactory storeFactory,
    IGeoFileStore geoFiles,
    ServiceManager serviceManager,
    UserStoreRegistry registry,
    ActiveTunnelScope activeScope,
    RuntimeInspector inspector,
    CheckService checks,
    LocalProxyService proxy,
    WindowsHotspotService hotspot,
    GeoHttp geoHttp,
    ILogger<AgentStatusBroker> logger,
    AgentMode mode,
    FleetControl fleet,
    TunnelDutyRoster sole,
    FleetLive live,
    ActiveTunnelScope owner,
    ILogger<FleetStatusBroker> log) : AgentStatusBroker(
        geoFileUpdater,
        geoUpdateChecker,
        control,
        settingsStore,
        updateChecker,
        updateState,
        routes,
        logLevel,
        logSettings,
        diagnostics,
        logStore,
        storeFactory,
        geoFiles,
        serviceManager,
        registry,
        activeScope,
        inspector,
        checks,
        proxy,
        hotspot,
        geoHttp,
        sole,
        logger)
{
    protected override async Task<TrayStatus> DescribeTrayAsync(
        TrayStatus tray,
        BrokerScope scope,
        IReadOnlyList<TunnelState> states,
        CancellationToken ct)
    {
        if (!mode.MultiServer || !owner.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            return tray;
        }

        var names = await scope.ConfigRepo.ListAsync(ct).ConfigureAwait(false);
        var described = fleet.Describe(names);
        var selected = SelectedServer(tray.SelectedTarget, names, described);
        var standing = selected.Length > 0 ? live.Of(selected) : null;
        return tray with
        {
            SelectedTarget = selected,
            BoundTarget = selected,
            BoundStatus = SetStatus(states),
            Active = fleet.Wanted.Count > 0 || fleet.HoldingWithdrawal,
            ConnectFailed = standing?.ConnectFailed ?? false,
            DisconnectFailed = standing?.DisconnectFailed ?? false,
        };
    }

    internal static string SelectedServer(
        string? selected,
        IReadOnlyList<string> names,
        FleetSnapshot described)
    {
        if (!string.IsNullOrEmpty(selected) && names.Contains(selected, StringComparer.Ordinal))
        {
            return selected;
        }

        return described.Primary.Length > 0
            ? described.Primary
            : described.Servers.Count > 0 ? described.Servers[0].Name : string.Empty;
    }

    /// <inheritdoc/>
    protected override StatusSnapshot Describe(
        StatusSnapshot snapshot,
        BrokerScope scope,
        IReadOnlyList<TunnelState> states,
        AppSettings settings)
    {
        if (!mode.MultiServer)
        {
            return snapshot;
        }

        // The set belongs to the user whose tunnels these are; another user sees their own idle library.
        if (!owner.IsOwnedBy(scope.UserRoot, scope.Sid))
        {
            return snapshot;
        }

        // The cards keep the order of the library: the priority the fallback walks is the place each server
        // holds in the set, and it rides the card rather than the arrangement.
        var names = snapshot.Configs.Select(entry => entry.Name).ToList();
        var current = fleet.Describe(names);
        var connected = DescribeCarrier(current, live);
        var described = DescribeRetries(connected, live);
        var configs = snapshot.Configs.Select(entry => Card(entry, states)).ToList();
        var selected = SelectedServer(snapshot.SelectedTarget, names, described);

        var standing = selected.Length > 0 ? live.Of(selected) : null;
        var protection = standing?.ProtectionFor(selected);
        var retry = described.Servers.FirstOrDefault(entry => string.Equals(entry.Name, selected, StringComparison.Ordinal));

        // The header answers for the selected server alone: the machine may hold several, and the rest of the
        // set is neither connected nor disconnected by it.
        return snapshot with
        {
            Configs = configs,
            SelectedTarget = selected.Length > 0 ? selected : null,
            BoundTarget = selected.Length > 0 ? selected : null,
            // The header is the switch of the whole machine, so it reads the set rather than the server it
            // shows: one selected server standing idle beside a live set would otherwise leave it saying
            // "connecting" for as long as the set is up.
            BoundStatus = SetStatus(states),
            Active = fleet.Wanted.Count > 0 || fleet.HoldingWithdrawal,
            // The mark of a pending reconnect reads every tunnel of the set.
            RestartRequired = live.RestartRequired,
            ConnectFailed = standing?.ConnectFailed ?? false,
            ConnectFailReason = standing?.ConnectFailed == true ? standing.ConnectFailReason.ToString() : string.Empty,
            ConnectFailDetail = standing?.ConnectFailed == true ? (standing.ConnectFailDetail ?? string.Empty) : string.Empty,
            DisconnectFailed = standing?.DisconnectFailed ?? false,
            DisconnectFailDetail = standing?.DisconnectFailed == true ? (standing.DisconnectFailDetail ?? string.Empty) : string.Empty,
            ProtectionIssue = protection?.Issue ?? ProtectionIssue.None,
            ProtectionProduct = protection?.Product,
            ProtectionTarget = protection?.Target,
            RetryAttempt = retry?.RetryAttempt ?? 0,
            RetryPathIssue = retry?.RetryPathIssue ?? DialPathIssue.None,
            RetryPathTarget = retry is { RetryAttempt: > 0 } ? retry.Name : null,
            Fleet = described with { Balance = settings.Balance() },
        };
    }

    internal static FleetSnapshot DescribeCarrier(FleetSnapshot snapshot, FleetLive live)
    {
        var requested = snapshot.Carrier;
        if (requested.Length == 0)
        {
            return snapshot;
        }

        var wanted = snapshot.Servers.Where(entry => entry.Wanted).Select(entry => entry.Name);
        var serving = live.Serving(requested, wanted);
        var active = serving is not null && live.Carrier(serving) is not null ? serving : string.Empty;
        if (active == requested)
        {
            return snapshot;
        }

        return snapshot with
        {
            Carrier = active,
            Servers = [.. snapshot.Servers.Select(entry => entry with
            {
                CarriesDefault = entry.Wanted && entry.Name == active,
                HoldsResolver = entry.Wanted && entry.Name == active,
            })],
        };
    }

    internal static FleetSnapshot DescribeRetries(FleetSnapshot snapshot, FleetLive live)
    {
        return snapshot with { Servers = [.. snapshot.Servers.Select(WithRetry)] };

        FleetEntry WithRetry(FleetEntry entry)
        {
            if (!entry.Wanted || live.Of(entry.Name) is not { Running: true, Connected: false, RetryPath: { } path } member
                || !string.Equals(member.RunningTarget, entry.Name, StringComparison.Ordinal)
                || !string.Equals(path.Target, entry.Name, StringComparison.Ordinal))
            {
                return entry;
            }

            var attempt = member.RetryAttempt;
            var issue = attempt >= DialPathProbe.FailedAttempts && path.Failures >= DialPathProbe.FailedAttempts
                ? path.Issue : DialPathIssue.None;
            if (attempt == 0 || path.Cancelled || !ReferenceEquals(member.RetryPath, path)
                || !ReferenceEquals(live.Of(entry.Name), member))
            {
                return entry;
            }

            return entry with { RetryAttempt = attempt, RetryPathIssue = issue };
        }
    }

    // Limits the wait for the set to reconcile.
    private static readonly TimeSpan SettleWait = TimeSpan.FromSeconds(25);

    // How long the answer to the several-servers flag waits for the machine to change over.
    private static readonly TimeSpan ChangeOverWait = TimeSpan.FromSeconds(15);

    /// <inheritdoc/>
    protected override async Task<(string Config, bool Applied)> InspectTargetAsync(CancellationToken ct)
    {
        if (!mode.MultiServer)
        {
            return await base.InspectTargetAsync(ct);
        }

        // Every server runs a tunnel of its own, so a question about the tunnel is about the picked server.
        var name = Control.Target ?? await CurrentScope.Store.GetSettingAsync(AgentControl.SelectedTargetKey, ct) ?? string.Empty;
        return (name, live.Of(name) is { Running: true });
    }

    /// <inheritdoc/>
    protected override async Task<IpcAck> UnknownAsync(IpcCommand command, CancellationToken ct)
    {
        if (!mode.MultiServer)
        {
            return await base.UnknownAsync(command, ct);
        }

        return command.Op switch
        {
            FleetOps.Connect => await ConnectAsync(Named(command.Args), command.Args, ct),
            FleetOps.Disconnect => Disconnect(Named(command.Args)),
            FleetOps.SetPrimary => await RoleAsync(Named(command.Args), TunnelRoles.Primary, ct),
            FleetOps.SetRole => await RoleAsync(Named(command.Args), command.Args.Count > 1 ? command.Args[1] : string.Empty, ct),
            FleetOps.SetSlot => await SlotAsync(command.Args, ct),
            FleetOps.Reorder => await ReorderAsync(command.Args, ct),
            FleetOps.SaveRules => await SaveRulesAsync(command.Args, ct).ConfigureAwait(false),
            FleetOps.SetTarget => await TargetAsync(command.Args, ct),
            _ => await base.UnknownAsync(command, ct),
        };
    }

    /// <inheritdoc/>
    protected override async Task ForgetConfigAsync(string name, CancellationToken ct)
    {
        if (!RunsSet())
        {
            await EditStoredSetAsync(set => set.Forget(name), ct).ConfigureAwait(false);
            return;
        }

        if (fleet.Forget(name))
        {
            log.LogInformation("'{Name}' was removed, so the set no longer lists it; the machine is asked for {Count} tunnel(s)", name, fleet.Wanted.Count);
        }
    }

    /// <inheritdoc/>
    protected override async Task RetargetConfigAsync(string oldName, string newName, CancellationToken ct)
    {
        if (!RunsSet())
        {
            await EditStoredSetAsync(set => set.Rename(oldName, newName), ct).ConfigureAwait(false);
            return;
        }

        if (fleet.Rename(oldName, newName))
        {
            log.LogInformation("'{Old}' is called '{New}' from now on, and the set lists it under that name", oldName, newName);
        }
    }

    private async Task<IpcAck> SaveRulesAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!FleetRuleEdits.TryRead(args, out var list, out var changes))
        {
            return new IpcAck(false, "Invalid routing list assignments");
        }

        var names = changes.Values.SelectMany(route => new[] { route.Target, route.Fallback })
            .Where(end => end.Mode == RuleTarget.Server).Select(end => end.Name).Distinct(StringComparer.Ordinal);
        foreach (var name in names)
        {
            if (!await CurrentScope.ConfigRepo.ExistsAsync(name, ct).ConfigureAwait(false))
            {
                return new IpcAck(false, $"unknown config: {name}");
            }
        }

        return await SaveEditableListAsync(list, changes, ct).ConfigureAwait(false);
    }

    protected override async Task ApplySavedRulesAsync(
        long listId,
        IReadOnlySet<string> tokens,
        IReadOnlyDictionary<string, RuleRoute>? changes,
        CancellationToken ct)
    {
        if (!mode.MultiServer)
        {
            await base.ApplySavedRulesAsync(listId, tokens, changes, ct).ConfigureAwait(false);
            return;
        }

        if (!RunsSet())
        {
            await EditStoredSetAsync(set => set.ReplaceRules(listId, tokens, changes), ct).ConfigureAwait(false);
            return;
        }

        fleet.ReplaceRules(listId, tokens, changes, out var revision);
        if (!await SettledAsync(revision, ct, false).ConfigureAwait(false))
        {
            log.LogDebug("The VPN fleet did not confirm revision {Revision} for routing list {List}", revision, listId);
        }
    }

    /// <inheritdoc/>
    protected override async Task KeepAddressesAsync(long listId, IReadOnlySet<string> tokens, CancellationToken ct)
    {
        if (!RunsSet())
        {
            await EditStoredSetAsync(set => set.KeepRules(listId, tokens), ct).ConfigureAwait(false);
            return;
        }

        if (fleet.KeepRules(listId, tokens))
        {
            log.LogInformation("rules gone from the tunnel buckets of list {List} took their addresses with them", listId);
        }
    }

    /// <inheritdoc/>
    protected override async Task<IpcAck?> AppliedAsync(string key, string value, CancellationToken ct)
    {
        if (key != SettingKeys.MultiServer || !SettingsStore.TryParseBool(value, out var wanted))
        {
            return null;
        }

        var revision = mode.Request();
        var state = wanted ? "on" : "off";
        log.LogInformation("set setting {Key} = {Value}", key, state);
        return await mode.WaitForModeAsync(wanted, revision, ChangeOverWait, ct).ConfigureAwait(false)
            ? new IpcAck(true, $"several servers is {state}")
            : new IpcAck(true, $"set {key} (VPN mode change not confirmed)");
    }

    // Whether the running set stands on the caller's library.
    private bool RunsSet()
    {
        return mode.MultiServer && owner.IsOwnedBy(CurrentScope.UserRoot, CurrentScope.Sid);
    }

    // Edits the mode's state as the caller's library stores it.
    private async Task EditStoredSetAsync(Func<FleetControl, bool> edit, CancellationToken ct)
    {
        var store = CurrentScope.Store;
        await EditStoredSetAsync(store, edit, ct).ConfigureAwait(false);
    }

    private static async Task EditStoredSetAsync(
        IStateStore store,
        Func<FleetControl, bool> edit,
        CancellationToken ct)
    {
        var written = new Dictionary<string, string>(StringComparer.Ordinal);
        var stored = new FleetControl(new FleetLive());
        stored.Restore(await FleetStore.ReadAsync(store, written, ct).ConfigureAwait(false));
        if (edit(stored))
        {
            await FleetStore.WriteAsync(store, stored.Snapshot(), written, ct).ConfigureAwait(false);
        }
    }

    /// <inheritdoc/>
    protected override bool AnotherVpnOwner => mode.MultiServer
        ? fleet.Wanted.Count > 0 && !RunsSet()
        : base.AnotherVpnOwner;

    protected override AgentControl? VpnMember(string name)
    {
        if (!mode.MultiServer)
        {
            return base.VpnMember(name);
        }

        return fleet.Wanted.Contains(name) ? live.Of(name) : null;
    }

    protected override Task<IpcAck> ConnectNodeAsync(string name, CancellationToken ct)
    {
        if (!mode.MultiServer)
        {
            return base.ConnectNodeAsync(name, ct);
        }

        var target = new[] { name };
        return ConnectAsync(name, target, ct);
    }

    /// <inheritdoc/>
    protected override IReadOnlyCollection<string> RunningMembers()
    {
        if (!mode.MultiServer)
        {
            return base.RunningMembers();
        }

        return [.. fleet.Wanted.Where(name => live.Of(name) is { Running: true })];
    }

    /// <inheritdoc/>
    protected override void ReconnectForNetworkRepair(IReadOnlyCollection<string> active)
    {
        if (!mode.MultiServer)
        {
            base.ReconnectForNetworkRepair(active);
            return;
        }

        foreach (var name in active)
        {
            live.Of(name)?.Invalidate();
        }
    }

    /// <inheritdoc/>
    protected override IReadOnlyList<string> ServerListsOrder(string config)
    {
        if (!mode.MultiServer || !fleet.Wanted.Contains(config, StringComparer.Ordinal))
        {
            return base.ServerListsOrder(config);
        }

        return [.. fleet.Wanted.Where(name => string.Equals(name, config, StringComparison.Ordinal) || live.Of(name) is { Running: true })];
    }

    /// <inheritdoc/>
    protected override TunnelDutyRoster Roster => mode.MultiServer ? fleet : base.Roster;

    protected override bool IsConnectedMember(string config) =>
        mode.MultiServer ? live.Of(config)?.Connected == true : base.IsConnectedMember(config);

    /// <inheritdoc/>
    protected override void MarkRestartRequired(string config)
    {
        if (!mode.MultiServer)
        {
            base.MarkRestartRequired(config);
            return;
        }

        live.Of(config)?.SetRestartRequired();
    }

    /// <inheritdoc/>
    protected override void TakeRefreshed(SubscriptionOutcome outcome)
    {
        if (!mode.MultiServer)
        {
            base.TakeRefreshed(outcome);
            return;
        }

        // Снесённую конфигурацию набор роняет сам, туннель переписанной поднимается заново.
        foreach (var name in outcome.Reconnect.Where(IsRunningMember))
        {
            live.Of(name)?.Invalidate();
        }
    }

    /// <inheritdoc/>
    protected override async Task<IpcAck> SetConnectionAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (!mode.MultiServer)
        {
            return await base.SetConnectionAsync(args, ct);
        }

        if (args.Count < 1)
        {
            return new IpcAck(false, "set-connection requires connect or disconnect");
        }

        var connect = args[0].Equals("connect", StringComparison.OrdinalIgnoreCase);
        if (!connect && !args[0].Equals("disconnect", StringComparison.OrdinalIgnoreCase))
        {
            return new IpcAck(false, $"unknown connection state: {args[0]}");
        }

        // The header is the switch of the whole machine: it takes every tunnel of the set down at once and
        // brings back the ones that stood. One server is asked for by its own card instead.
        if (!connect)
        {
            var stopping = fleet.Wanted;
            if (!fleet.TakeAllDown())
            {
                return new IpcAck(true, "nothing stands");
            }

            var selections = VpnNodeSelections.For(owner.Store);
            foreach (var name in stopping)
            {
                selections.Clear(name);
            }

            log.LogInformation("the set was taken down as a whole; it comes back up on {Names}", string.Join(", ", fleet.Resume));
            return new IpcAck(true, "the set is down");
        }

        return await ConnectAsync(null, args, ct).ConfigureAwait(false);
    }

    private readonly SemaphoreSlim _connectGate = new(1, 1);

    private async Task<IpcAck> ConnectAsync(
        string? name,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        await _connectGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            return await ConnectLockedAsync(name, args, ct).ConfigureAwait(false);
        }
        finally
        {
            _connectGate.Release();
        }
    }

    private async Task<IpcAck> ConnectLockedAsync(
        string? name,
        IReadOnlyList<string> args,
        CancellationToken ct)
    {
        var scope = CurrentScope;
        var ownsSet = owner.IsOwnedBy(scope.UserRoot, scope.Sid);
        var refusal = ConnectRefusal(fleet, ownsSet, args);
        if (refusal is not null)
        {
            return refusal;
        }

        if (name is { Length: 0 })
        {
            return new IpcAck(false, "a server has to be named");
        }

        if (name is not null && !await scope.ConfigRepo.ExistsAsync(name, ct).ConfigureAwait(false))
        {
            return new IpcAck(false, $"unknown config: {name}");
        }

        var incoming = ownsSet ? null : await FleetStore.ReadForConnectionAsync(scope.Store, ct).ConfigureAwait(false);
        var selected = name ?? await scope.Store.GetSettingAsync(AgentControl.SelectedTargetKey, ct).ConfigureAwait(false) ?? string.Empty;
        if (selected.Length == 0)
        {
            selected = incoming?.Primary ?? fleet.Primary;
        }

        var resume = incoming?.Resume ?? fleet.Resume;
        if (resume.Count == 0 && selected.Length == 0)
        {
            return new IpcAck(false, "no configuration is selected");
        }

        if (incoming is not null)
        {
            var confirmed = ConfirmedTakeover(args);
            var ready = await WaitForPreviousOwnerAsync(fleet, live, confirmed, SettleWait, ct).ConfigureAwait(false);
            if (!ready || !mode.MultiServer)
            {
                return UnconfirmedChange();
            }

            var restoreSet = name is null && resume.Count > 0;
            incoming = incoming with
            {
                Desired = restoreSet ? resume : [selected],
                Resume = name is null ? [] : resume,
            };
        }

        await scope.Store.SetSettingAsync("last-owner-root", scope.UserRoot, ct).ConfigureAwait(false);
        owner.SetOwner(scope.UserRoot, scope.Sid);
        if (incoming is not null)
        {
            fleet.Restore(incoming, requested: true);
            return new IpcAck(true, "connecting");
        }

        if (name is null)
        {
            var raised = fleet.BringBack(selected);
            var names = string.Join(", ", raised);
            log.LogInformation("the set is asked back up on {Names}", names);
            return new IpcAck(true, $"asked for {names}");
        }

        if (!fleet.Add(name))
        {
            return new IpcAck(true, $"already asked for: {name}");
        }

        log.LogInformation("'{Name}' was asked for by {Root}; the machine is now asked for {Count} tunnel(s)", name, scope.UserRoot, fleet.Wanted.Count);
        return new IpcAck(true, "connecting");
    }

    internal static async Task<bool> WaitForPreviousOwnerAsync(
        FleetControl fleet,
        FleetLive live,
        bool confirmed,
        TimeSpan budget,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (confirmed)
        {
            fleet.TakeAllDown(holdForOwnerChange: true);
        }
        else if (fleet.Wanted.Count != 0 || fleet.HoldingWithdrawal)
        {
            return false;
        }

        var revision = fleet.Changes().Revision;
        if (fleet.Moved || live.All().Count != 0)
        {
            var settled = await live.WaitForSettlementAsync(fleet, revision, false, budget, ct).ConfigureAwait(false);
            if (!settled)
            {
                return false;
            }
        }

        return fleet.Wanted.Count == 0 && live.All().Count == 0 && fleet.Changes().Revision == revision;
    }

    private static bool ConfirmedTakeover(IReadOnlyList<string> args)
    {
        return args.Count == 2 && string.Equals(args[1], "takeover", StringComparison.OrdinalIgnoreCase);
    }

    internal static IpcAck? ConnectRefusal(
        FleetControl fleet,
        bool ownsSet,
        IReadOnlyList<string> args)
    {
        if (ownsSet || fleet.Wanted.Count == 0 && !fleet.HoldingWithdrawal)
        {
            return null;
        }

        if (ConfirmedTakeover(args))
        {
            return null;
        }

        var message = IpcMessage.Key("Agent_TunnelOwnedByOther");
        return new IpcAck(false, message);
    }

    // Takes one server out of the set; the rest stand.
    private IpcAck Disconnect(string name)
    {
        if (name.Length == 0)
        {
            return new IpcAck(false, "a server has to be named");
        }

        if (!fleet.Remove(name))
        {
            return new IpcAck(true, $"not asked for: {name}");
        }

        var selections = VpnNodeSelections.For(owner.Store);
        selections.Clear(name);
        log.LogInformation("'{Name}' is no longer asked for; the machine is asked for {Count} tunnel(s)", name, fleet.Wanted.Count);
        return new IpcAck(true, "disconnecting");
    }

    private async Task<IpcAck> RoleAsync(string name, string role, CancellationToken ct)
    {
        if (name.Length == 0)
        {
            return new IpcAck(false, "a server has to be named");
        }

        if (!TunnelRoles.IsKnown(role))
        {
            return new IpcAck(false, $"unknown role: {role}");
        }

        if (!await CurrentScope.ConfigRepo.ExistsAsync(name, ct))
        {
            return new IpcAck(false, $"unknown config: {name}");
        }

        var changed = fleet.SetRole(name, role, out var revision);
        await RememberPriorityAsync([name], ct).ConfigureAwait(false);
        if (changed)
        {
            log.LogInformation("'{Name}' is the {Role} server from now on", name, TunnelRoles.Of(role));
            if (!await SettledAsync(revision, ct).ConfigureAwait(false))
            {
                return UnconfirmedChange();
            }
        }

        return new IpcAck(true, $"{name}: {TunnelRoles.Of(role)}");
    }

    // Says where one rule of a routing list rides. Both ends left to the machine clear the address, so the
    // same request takes it back off the rule.
    private async Task<IpcAck> TargetAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        if (args.Count < 2 || !long.TryParse(args[0], out var listId) || args[1].Trim().Length == 0)
        {
            return new IpcAck(false, "fleet-set-target requires a list, a rule and where it rides");
        }

        var route = new RuleRoute(
            RuleTarget.Parse(args.Count > 2 ? args[2] : string.Empty),
            RuleTarget.Parse(args.Count > 3 ? args[3] : string.Empty));
        if (!route.IsDefault && RuleAddressing.ByName(args[1]))
        {
            log.LogInformation("rule '{Rule}' of list {List} is matched by name: the tunnel holding this machine's lookups hands the name to {Server}, and its addresses go through that one", args[1], listId, route.Target.Name.Length > 0 ? route.Target.Name : route.Fallback.Name);
        }

        if (!route.IsDefault && !(await TunnelTokensAsync(listId, ct).ConfigureAwait(false)).Contains(args[1].Trim()))
        {
            return new IpcAck(false, $"'{args[1].Trim()}' is not a tunnel rule of list {listId}");
        }

        foreach (var end in new[] { route.Target, route.Fallback })
        {
            if (end.Mode == RuleTarget.Server && !await CurrentScope.ConfigRepo.ExistsAsync(end.Name, ct))
            {
                return new IpcAck(false, $"unknown config: {end.Name}");
            }
        }

        var key = FleetTargets.Key(listId, args[1]);
        if (!RunsSet())
        {
            await EditStoredSetAsync(set => set.SetTarget(key, route), ct).ConfigureAwait(false);
        }
        else
        {
            if (fleet.SetTarget(key, route, out var revision))
            {
                var target = route.Target.Format();
                var fallback = route.Fallback.Format();
                log.LogInformation("rule '{Rule}' of list {List} rides {Target}, and {Fallback} while that one is not up",
                    args[1], listId, target, fallback);
                if (!await SettledAsync(revision, ct, false).ConfigureAwait(false))
                {
                    return UnconfirmedChange();
                }
            }
        }

        var message = $"{args[1]}: {route.Format()}";
        return new IpcAck(true, message);
    }

    private Task<bool> SettledAsync(
        long revision,
        CancellationToken ct,
        bool waitForConnections = true)
    {
        return live.WaitForSettlementAsync(fleet, revision, waitForConnections, SettleWait, ct);
    }

    private static IpcAck UnconfirmedChange()
    {
        var message = IpcMessage.Key("Agent_FleetChangeUnconfirmed");
        return new IpcAck(false, message);
    }

    // The place a server holds in the chain is its priority: the first carries the machine, the rest are the
    // reserve in order, and nought stands out of the chain.
    private async Task<IpcAck> SlotAsync(IReadOnlyList<string> args, CancellationToken ct)
    {
        var name = Named(args);
        if (name.Length == 0)
        {
            return new IpcAck(false, "a server has to be named");
        }

        if (args.Count < 2 || !int.TryParse(args[1], NumberStyles.Integer, CultureInfo.InvariantCulture, out var slot) || slot < TunnelRoles.Aside)
        {
            return new IpcAck(false, "a place has to be a number, nought for out of the chain");
        }

        if (!await CurrentScope.ConfigRepo.ExistsAsync(name, ct))
        {
            return new IpcAck(false, $"unknown config: {name}");
        }

        var changed = fleet.Place(name, slot, out var revision);
        await RememberPriorityAsync([name], ct).ConfigureAwait(false);
        if (changed)
        {
            log.LogInformation("'{Name}' stands at place {Slot} of the set from now on", name, slot);
            if (!await SettledAsync(revision, ct).ConfigureAwait(false))
            {
                return UnconfirmedChange();
            }
        }

        return new IpcAck(true, $"{name}: {slot}");
    }

    // The order the servers are listed in is the order the mode falls back through.
    private async Task<IpcAck> ReorderAsync(IReadOnlyList<string> names, CancellationToken ct)
    {
        if (names.Count == 0)
        {
            return new IpcAck(false, "the order has to name the servers");
        }

        foreach (var name in names)
        {
            if (!await CurrentScope.ConfigRepo.ExistsAsync(name, ct))
            {
                return new IpcAck(false, $"unknown config: {name}");
            }
        }

        fleet.SetOrder([.. names]);
        await RememberPriorityAsync(names, ct).ConfigureAwait(false);
        return new IpcAck(true, "reordered");
    }

    // A card shows its own tunnel: the status its supervisor wrote down and the readings it takes. One the mode
    // does not hold shows nothing, whatever the machine stood on before the flag moved.
    private ConfigEntry Card(ConfigEntry entry, IReadOnlyList<TunnelState> states)
    {
        var standing = live.Of(entry.Name);
        if (standing is null)
        {
            return entry with
            {
                Status = ConnectionStatus.Idle,
                ActiveVpnNode = null,
                HandshakeAgeSeconds = -1,
                RxBitsPerSecond = 0,
                TxBitsPerSecond = 0,
                HandshakesPerMinute = 0,
                LinkChurning = false,
                LossStreak = 0,
                LossPercent = LinkHealth.LossUnknown,
                RttMs = -1,
            };
        }

        var link = standing.Link;
        var now = standing.Now;
        var current = Status(entry.Name, states) ?? ConnectionStatus.Connecting;
        var status = DisplayStatus(current);
        var node = status == ConnectionStatus.Connected ? standing.ActiveVpnNodeFor(entry.Name) : null;
        return entry with
        {
            Status = status,
            ActiveVpnNode = node,
            HandshakeAgeSeconds = standing.HandshakeAge,
            RxBitsPerSecond = link.RxBitsPerSecond,
            TxBitsPerSecond = link.TxBitsPerSecond,
            HandshakesPerMinute = link.HandshakesPerMinute,
            LinkChurning = link.Churning,
            LossStreak = now.LossStreak,
            LossPercent = now.LossPercent,
            RttMs = now.RttMs,
        };
    }

    // The set as one state, read off the server carrying the machine, or the first one the chain lists while
    // none does: what the machine sends goes through it. Each server writes its own state on its own card.
    private string SetStatus(IReadOnlyList<TunnelState> states)
    {
        if (fleet.HoldingWithdrawal)
        {
            return ConnectionStatus.Connecting;
        }

        var wanted = fleet.Wanted;
        if (wanted.Count == 0)
        {
            return ConnectionStatus.Disconnected;
        }

        var carrier = live.Serving(fleet.Carrier, wanted);
        if (carrier is not null && live.Carrier(carrier) is null && live.Of(carrier)?.Connected == true)
        {
            return ConnectionStatus.Connecting;
        }

        var lead = carrier ?? fleet.Order.FirstOrDefault(wanted.Contains) ?? wanted[0];
        return Status(lead, states) ?? ConnectionStatus.Connecting;
    }

    // What a tunnel of the set last wrote down, or null while it is not up.
    private string? Status(string name, IReadOnlyList<TunnelState> states)
    {
        if (name.Length == 0 || live.Of(name) is not { } member)
        {
            return null;
        }

        var status = states.FirstOrDefault(state => string.Equals(state.Name, name, StringComparison.Ordinal))?.Status;
        return status == ConnectionStatus.Connected && !member.Connected ? ConnectionStatus.Connecting : status;
    }

    private static string Named(IReadOnlyList<string> args)
    {
        return args.Count > 0 ? args[0].Trim() : string.Empty;
    }
}
