using System.Net;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Routing;
using AmneziaGeo.Ipc.Fleet;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App.Fleet;

/// <summary>
/// Drives the tunnels the machine keeps up at once: one supervisor each, raised and taken down as the set moves.
/// </summary>
internal sealed class FleetHostedService(
    FleetControl fleet,
    FleetStore fleetStore,
    FleetLive live,
    FleetRunnerFactory factory,
    GeoConfigurator geo,
    AgentMode mode,
    AgentTarget target,
    AgentControl selected,
    SettingsStore settingsStore,
    NetworkReconciler reconciler,
    ActiveTunnelScope activeScope,
    ILogger<WindowsFirewall> firewallLog,
    ILogger<FleetHostedService> logger) : BackgroundService
{
    private readonly Dictionary<string, FleetMember> _members = new(StringComparer.Ordinal);
    private readonly HashSet<string> _changedApps = new(StringComparer.Ordinal);
    private HashSet<string> _appliedMembers = new(StringComparer.Ordinal);
    private bool _retryRules;
    private bool _awaitingTransport;
    private WindowsFirewall? _handoff;
    private WindowsFirewall? _carrierGuard;
    private readonly HashSet<IPAddress> _held = [];

    /// <inheritdoc/>
    public override void Dispose()
    {
        base.Dispose();
        ReleaseHandoff();
    }

    private void ReleaseHandoff()
    {
        _handoff?.Dispose();
        _handoff = null;
        _carrierGuard?.Dispose();
        _carrierGuard = null;
        _held.Clear();
        live.SetHandoff(false);
    }

    internal static void CollectDestinations(
        HashSet<IPAddress> addresses,
        NameRules rules,
        IReadOnlyList<DomainResolution> answers)
    {
        foreach (var answer in answers)
        {
            var match = rules.Match(answer.Domain);
            if (match?.Verdict != RouteVerdict.Proxy)
            {
                continue;
            }

            foreach (var ip in answer.Ips)
            {
                if (IPAddress.TryParse(ip, out var address))
                {
                    addresses.Add(address);
                }
            }
        }
    }

    private async Task<bool> ProtectCarrierAsync(
        string previous,
        IReadOnlyCollection<string> changing,
        CancellationToken ct)
    {
        if (!fleet.HoldingWithdrawal)
        {
            var next = fleet.Carrier;
            if (next is null || next == previous && !live.Pending(previous))
            {
                return true;
            }

            var options = await ClientProfileSettings.TransportAsync(store, previous, ct).ConfigureAwait(false);
            if (options?.HoldTraffic == false)
            {
                return true;
            }
        }

        var serviceName = TunnelPaths.ServiceName(previous);
        using var service = new ServiceStatusWatch(serviceName);
        var pid = service.Read()?.RunningPid ?? 0;
        var peer = pid == 0 ? null
            : await RuntimeSnapshotPipe.ReadVpnPeerAsync(previous, pid, false, logger, ct).ConfigureAwait(false);
        if (peer is { Split: true } && live.Of(previous)?.ServiceLost != true)
        {
            return true;
        }

        var adapters = await FleetHandoff.ReadAdaptersAsync(fleet, changing, logger, ct).ConfigureAwait(false);
        _carrierGuard = WindowsFirewall.HoldAcrossDial(firewallLog, adapters);
        return _carrierGuard is not null;
    }

    private async Task UpdateTransportAsync(CancellationToken ct)
    {
        var guard = _carrierGuard;
        if (guard is null)
        {
            return;
        }

        var candidates = fleet.Wanted;
        var endpoints = await PeerTransports.ReadAsync(candidates, ReadAsync, ct).ConfigureAwait(false);
        guard.PermitHandoffTransports(endpoints);

        Task<PeerTransports?> ReadAsync(string name, CancellationToken token) =>
            RuntimeSnapshotPipe.ReadPeerTransportsAsync(name, logger, token);
    }

    internal static async Task FollowTransportAsync(
        Task settling,
        Func<CancellationToken, Task> update,
        CancellationToken change)
    {
        using var watch = CancellationTokenSource.CreateLinkedTokenSource(change);
        var token = watch.Token;
        var refresh = RefreshAsync();
        try
        {
            await Task.WhenAny(settling, refresh).ConfigureAwait(false);
        }
        finally
        {
            await watch.CancelAsync().ConfigureAwait(false);
        }

        try
        {
            await refresh.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
        }

        async Task RefreshAsync()
        {
            var retry = TimeSpan.FromSeconds(1);
            while (!settling.IsCompleted && !token.IsCancellationRequested)
            {
                await update(token).ConfigureAwait(false);
                await Task.Delay(retry, token).ConfigureAwait(false);
            }
        }
    }

    private async Task<bool> ProtectHandoffAsync(
        IReadOnlyCollection<string> changing,
        CancellationToken ct,
        string? replacement = null)
    {
        try
        {
            var addresses = new HashSet<IPAddress>(_held);
            var previous = default(string);
            foreach (var name in changing)
            {
                if (!_members.TryGetValue(name, out var member))
                {
                    continue;
                }

                if (member.Duties.CarriesDefault && (!live.Pending(name) || !live.HasRemainingOwner(changing)))
                {
                    previous = name;
                }

                var connected = member.Control.Connected;
                var destinations = await RuntimeSnapshotPipe.ReadHandoffAsync(name, logger, ct).ConfigureAwait(false);
                if (destinations is not null)
                {
                    foreach (var destination in destinations)
                    {
                        var address = IPAddress.Parse(destination);
                        addresses.Add(address);
                    }
                }
                else if (connected || member.Control.Connected)
                {
                    logger.LogWarning("{Name}: waiting for the tunnel to report its routes before handoff", name);
                    return false;
                }

                await FleetHandoff.CollectKnownAsync(store, name, addresses, logger, ct).ConfigureAwait(false);
            }

            if (previous is not null && replacement is null && !fleet.HoldingWithdrawal && !live.Handoff
                && fleet.Carrier is { } serving && !changing.Contains(serving) && live.Carrier(serving) is not null)
            {
                var confirmed = await GuardedAsync(serving, ct, requireResolver: true).ConfigureAwait(false);
                if (CanTransfer(fleet, live, serving, confirmed))
                {
                    replacement = serving;
                }
            }

            if (previous is not null && replacement is null && _carrierGuard is null
                && !await ProtectCarrierAsync(previous, changing, ct).ConfigureAwait(false))
            {
                return false;
            }

            await UpdateTransportAsync(ct).ConfigureAwait(false);

            if (addresses.Count > _held.Count)
            {
                var network = XrayTunConfiguration.AdapterNetwork;
                var adapters = await FleetHandoff.ReadAdaptersAsync(fleet, changing, logger, ct).ConfigureAwait(false);
                var next = WindowsFirewall.HoldDestinations(firewallLog, addresses, network, XrayTunnelEngine.ProbePort, adapters);
                _handoff?.Dispose();
                _handoff = next;
                _held.UnionWith(addresses);
                logger.LogDebug("Holding {Count} destinations during VPN handoff", _held.Count);
            }

            if (replacement is not null)
            {
                if (previous is null || changing.Contains(replacement))
                {
                    return false;
                }

                var ready = await GuardedAsync(replacement, ct, requireResolver: true).ConfigureAwait(false);
                return CanTransfer(fleet, live, replacement, ready);
            }

            if (previous is not null && (_handoff is not null || _carrierGuard is not null))
            {
                live.SetHandoff(true);
                selected.SignalStatus();
            }

            return true;
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogError(ex, "Unable to protect destinations during VPN handoff");
            return false;
        }
    }

    // The tunnels carrying nothing addressed to them at the last look.
    private IReadOnlySet<string> _fallen = new HashSet<string>(StringComparer.Ordinal);

    private IStateStore store => activeScope.Store;
    private ConfigRepository configRepo => activeScope.ConfigRepo;

    /// <inheritdoc/>
    protected override async Task ExecuteAsync(CancellationToken stoppingToken)
    {
        // Nothing is connected yet, so every tunnel service left behind is a stray.
        var reaped = InstallerMaintenance.ReapTransientServices(null);
        if (reaped.Count > 0)
        {
            logger.LogInformation("removed {Count} tunnel(s) left behind by a previous run ({Names}); nothing was connected, so they were strays", reaped.Count, string.Join(", ", reaped));
        }

        var swept = TunnelTurn.Sweep(TunnelPaths.TurnFiles());
        if (swept > 0)
        {
            logger.LogInformation("removed {Count} lock file(s) left behind by tunnels that ran before; nothing was connected, so nobody held them", swept);
        }

        // Stand the boot cleanup down the moment a tunnel is asked for: its own reconcile then owns adapter state.
        reconciler.Reconcile(WantsATunnel);
        _ = reconciler.RetryBootAsync(WantsATunnel, stoppingToken);
        _ = BalanceAsync(stoppingToken);

        await SeedSelectionAsync(stoppingToken);
        await RestoreAsync(stoppingToken);
        mode.Stood();

        while (!stoppingToken.IsCancellationRequested)
        {
            // Latched before the set is read, so a request that lands while it is being served is not lost. The
            // stop is one of the three: the wait ends with the supervisor, not only with a request.
            var (revision, requested) = fleet.Changes();
            var selection = selected.ChangeToken;
            using (var change = CancellationTokenSource.CreateLinkedTokenSource(stoppingToken, requested, selection))
            using (var idle = CancellationTokenSource.CreateLinkedTokenSource(change.Token, live.ChangeToken))
            {
                await SyncAsync(stoppingToken, change.Token).ConfigureAwait(false);
                Mirror();
                await PersistAsync(stoppingToken).ConfigureAwait(false);
                if (!_retryRules && !change.IsCancellationRequested && revision == fleet.Changes().Revision)
                {
                    live.Turned(revision);
                }

                if (_retryRules || _awaitingTransport)
                {
                    var retry = TimeSpan.FromSeconds(2);
                    idle.CancelAfter(retry);
                }

                await IdleAsync(idle.Token).ConfigureAwait(false);
            }
        }

        await StopAllAsync();
        logger.LogInformation("the background service is stopping; no tunnel is kept up while it is down");
    }

    // Brings the last owner's library forward and picks up the persisted selection, as the single-tunnel
    // supervisor does. What comes up is the mode's own business, so the selection only points the header.
    private async Task SeedSelectionAsync(CancellationToken ct)
    {
        var lastOwnerRoot = await store.GetSettingAsync("last-owner-root", ct);
        if (!string.IsNullOrEmpty(lastOwnerRoot) && !AppDataRoot.IsMachineRoot(lastOwnerRoot))
        {
            activeScope.SetOwner(lastOwnerRoot, null);
        }

        var stored = await store.GetSettingAsync(AgentControl.SelectedTargetKey, ct);
        var launch = !string.IsNullOrWhiteSpace(stored) ? stored! : target.Name;
        var config = !string.IsNullOrWhiteSpace(launch) && await configRepo.ExistsAsync(launch, ct)
            ? launch
            : string.Empty;
        if (config.Length == 0)
        {
            if (!string.IsNullOrWhiteSpace(stored))
            {
                await store.SetSettingAsync(AgentControl.SelectedTargetKey, string.Empty, ct);
            }

            logger.LogInformation("the background service is up with several servers on, but no configuration is selected; nothing will connect until you pick one");
            return;
        }

        logger.LogInformation("the background service is up with several servers on; configuration '{Config}' is selected", config);
        selected.SetTarget(config);

        if (string.IsNullOrWhiteSpace(stored))
        {
            await store.SetSettingAsync(AgentControl.SelectedTargetKey, config, ct);
        }
    }

    // The mode reads back its own state. The single-tunnel keys are neither read nor written, so switching the
    // mode off leaves the machine to stand back up on the tunnel it was on.
    private async Task RestoreAsync(CancellationToken ct)
    {
        var library = await configRepo.ListAsync(ct);
        var known = new HashSet<string>(library, StringComparer.Ordinal);
        var stored = await ForgetGoneAsync(await fleetStore.LoadAsync(ct), known, ct);

        // A server deleted while the mode was off leaves nothing behind; the first time in, the servers are
        // listed as the library lists them.
        var order = stored.Order.Where(known.Contains).ToArray();
        if (order.Length == 0)
        {
            order = [.. library];
        }

        var desired = stored.Desired.Where(known.Contains).ToArray();
        var settings = await settingsStore.LoadAsync(ct);

        // A set is raised again on a start only when 'stay connected after a restart' allows it; the flag moving
        // under a running machine is a request of its own, and brings the set back either way.
        if (!mode.Switched && !settings.SurviveReboot && desired.Length > 0)
        {
            logger.LogInformation("the mode stands on {Count} tunnel(s) from last time, but 'stay connected after a restart' is off, so none of them is connected until you ask", desired.Length);
            desired = [];
        }

        var carrying = selected.Target ?? string.Empty;
        var standing = StandOn(desired, carrying, mode.Switched && mode.SoleWasUp && known.Contains(carrying));
        var resume = (stored.Resume ?? []).Where(known.Contains).ToArray();
        fleet.Restore(new FleetState(order, stored.Roles, stored.Primary, standing, stored.Targets, resume));
        if (desired.Length > 0)
        {
            logger.LogInformation("the set the mode last stood on is being connected: {Names}", string.Join(", ", desired));
        }
        else if (standing.Count > 0)
        {
            logger.LogInformation("the mode remembers no set of its own, so it stands up on '{Config}', the tunnel the machine was on when the flag moved", carrying);
        }

        Mirror();
    }

    // Strikes from the stored state every server the library no longer holds and writes the state back.
    private async Task<FleetState> ForgetGoneAsync(FleetState stored, IReadOnlySet<string> known, CancellationToken ct)
    {
        var gone = stored.Servers().Where(name => !known.Contains(name)).ToArray();
        if (gone.Length == 0)
        {
            return stored;
        }

        var kept = stored.Within(known);
        try
        {
            await fleetStore.SaveAsync(kept, ct);
            logger.LogInformation("the set named {Names}, which the library no longer holds, so they were struck from its order, roles and addressed rules", string.Join(", ", gone));
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "the set named {Names}, which the library no longer holds; they are left out, but the stored state could not be written", string.Join(", ", gone));
        }

        return kept;
    }

    /// <summary>
    /// The set the mode stands up on: what it remembers, or the tunnel carrying the machine while it remembers
    /// none of its own.
    /// </summary>
    internal static IReadOnlyList<string> StandOn(IReadOnlyList<string> remembered, string carrying, bool carried)
    {
        return remembered.Count == 0 && carried && carrying.Length > 0 ? [carrying] : remembered;
    }

    // The machine's own lamp, which the window's push loop and the resolver watch read: in the mode it stands
    // for the set as a whole, and the snapshot answers for each server on its own.
    private void Mirror()
    {
        var up = fleet.Wanted.Count > 0 || fleet.HoldingWithdrawal;
        if (up != selected.Running)
        {
            selected.SetRunning(up);
        }
    }

    // How long one server is given to come up before the next one behind it is asked for.
    private static readonly TimeSpan RaiseLimit = TimeSpan.FromSeconds(12);
    private static readonly TimeSpan PromotionLimit = TimeSpan.FromSeconds(30);
    private static readonly TimeSpan WintunPromotionLimit = TimeSpan.FromSeconds(60);

    // Brings the running tunnels in line with the set.
    private async Task SyncAsync(CancellationToken ct, CancellationToken change)
    {
        _awaitingTransport = false;
        foreach (var renamed in fleet.DrainRenames())
        {
            Follow(renamed.From, renamed.To);
        }

        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        var wanted = fleet.Wanted;

        // Taken down from the back of the chain, so the one carrying the machine is the last to go and nobody
        // is elected in its place halfway through. A set leaving whole elects nobody, so it goes down at once.
        var removals = _members.Keys.Where(running => !wanted.Contains(running)).ToArray();
        var leaving = Ordered(fleet, removals);
        leaving.Reverse();
        var moved = leaving.Count > 0;
        if (wanted.Count == 0 && !fleet.HoldingWithdrawal)
        {
            await Task.WhenAll(leaving.Select(StopAsync).ToArray());
        }
        else if (leaving.Count > 0)
        {
            var incoming = fleet.Carrier;
            var now = Environment.TickCount64;
            live.ExpireDeparture(now, PromotionLimit);
            var departing = live.Departing(incoming);
            var replacement = departing is not null && leaving.Contains(departing) ? incoming : null;
            if (replacement is not null)
            {
                selected.SignalStatus();
                var prepared = await PrepareCarrierAsync(replacement, ct, change).ConfigureAwait(false);
                if (!prepared || change.IsCancellationRequested || live.Departing(replacement) != departing)
                {
                    _retryRules = true;
                    return;
                }
            }

            var ready = await ProtectHandoffAsync(leaving, ct, replacement).ConfigureAwait(false);
            if (!ready || change.IsCancellationRequested)
            {
                _retryRules = true;
                return;
            }

            var remaining = Receivers(wanted);
            if (remaining.Length > 0 && !await ReaddressAsync(remaining, ct, change).ConfigureAwait(false))
            {
                _retryRules = true;
                return;
            }

            if (!await StopMembersAsync(leaving, departing, replacement, change).ConfigureAwait(false))
            {
                _retryRules = true;
                return;
            }
        }

        if (change.IsCancellationRequested)
        {
            return;
        }

        var next = fleet.Carrier;
        var keepLastRoute = !fleet.HoldingWithdrawal;
        var superseded = live.SupersededCandidate(next, keepLastRoute);
        if (superseded is not null)
        {
            var protectedRoutes = await ProtectHandoffAsync([superseded], ct).ConfigureAwait(false);
            if (!protectedRoutes || change.IsCancellationRequested || fleet.Carrier != next)
            {
                _retryRules = true;
                return;
            }

            await StopAsync(superseded).ConfigureAwait(false);
            moved = true;
        }

        var retained = fleet.HoldingWithdrawal ? null : live.RetainCarrier(next, wanted);
        if (next is not null && !fleet.HoldingWithdrawal && _members.TryGetValue(next, out var standby)
            && standby.Duties == TunnelDuties.None && standby.Control.CanCarry)
        {
            var available = await StageStandbyAsync(standby, change).ConfigureAwait(false);
            if (!available)
            {
                _retryRules = true;
                return;
            }

            if (change.IsCancellationRequested || fleet.Carrier != next)
            {
                return;
            }
        }

        if (next is not null && (retained is not null || live.Pending(next)))
        {
            selected.SignalStatus();
            var prepared = await PrepareCarrierAsync(next, ct, change).ConfigureAwait(false);
            if (!prepared)
            {
                _retryRules = true;
                return;
            }

            if (retained is null)
            {
                live.ReleaseCarrier();
                live.Stirred();
            }

            moved = true;
        }

        var ordered = Ordered(fleet, wanted);
        var (stopping, starting) = PlanChange(ordered, RunningDuties, fleet.For);
        if (stopping.Count > 0)
        {
            var replacement = retained is null ? null : next;
            var ready = await ProtectHandoffAsync(stopping, ct, replacement).ConfigureAwait(false);
            if (!ready || change.IsCancellationRequested)
            {
                _retryRules = true;
                return;
            }

            if (!await StopMembersAsync(stopping, retained, replacement, change).ConfigureAwait(false))
            {
                _retryRules = true;
                return;
            }

            moved = true;
        }

        var settling = StartAndRouteAsync(wanted, stopping, starting, moved, ct, change);
        if (_carrierGuard is not null)
        {
            try
            {
                await FollowTransportAsync(settling, UpdateTransportAsync, change).ConfigureAwait(false);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                logger.LogWarning(ex, "Unable to update VPN transports during handoff");
                _awaitingTransport = true;
            }
        }

        var readdressed = await settling.ConfigureAwait(false);
        if (change.IsCancellationRequested || _retryRules)
        {
            return;
        }

        if ((_handoff is not null || _carrierGuard is not null || fleet.HoldingWithdrawal) && !change.IsCancellationRequested)
        {
            var carrier = fleet.Carrier;
            var connected = carrier is not null && live.ConnectedCarrier(carrier) is not null;
            var needsResolver = _carrierGuard is not null;
            var guarded = connected && await GuardedAsync(carrier!, ct, needsResolver).ConfigureAwait(false);
            if (!change.IsCancellationRequested && CanReleaseHandoff(fleet, live, carrier, guarded))
            {
                fleet.ReplacementReady();
                ReleaseHandoff();
                selected.SignalStatus();
            }
            else if (connected)
            {
                _retryRules = true;
            }
            else if (_carrierGuard is not null && carrier is not null)
            {
                try
                {
                    await UpdateTransportAsync(ct).ConfigureAwait(false);
                    _awaitingTransport = true;
                }
                catch (Exception ex) when (ex is not OperationCanceledException)
                {
                    logger.LogWarning(ex, "Unable to update the replacement VPN transport");
                    _awaitingTransport = true;
                }
            }
        }

        // The tunnel that holds the lookups of the machine reads again which names the others carry.
        foreach (var name in LentAudience(readdressed, _members.Keys))
        {
            _ = Task.Run(() => RuntimeSnapshotPipe.Send(name, RuntimeSnapshotPipe.OpLent, logger), CancellationToken.None);
        }
    }

    private async Task<bool> StartAndRouteAsync(
        IReadOnlyList<string> wanted,
        IReadOnlyList<string> stopping,
        IReadOnlyList<string> starting,
        bool moved,
        CancellationToken ct,
        CancellationToken change)
    {
        foreach (var name in starting)
        {
            if (change.IsCancellationRequested)
            {
                break;
            }

            if (_members.ContainsKey(name))
            {
                continue;
            }

            await StartAsync(name, ct).ConfigureAwait(false);
            moved = true;
            var member = _members[name];
            var changingDuties = stopping.Contains(name) || _carrierGuard is not null && member.Duties.CarriesDefault;
            await SettleAsync(member, live, changingDuties, change).ConfigureAwait(false);
        }

        if (moved)
        {
            await SquarePeersAsync(ct).ConfigureAwait(false);
        }

        if (change.IsCancellationRequested)
        {
            return false;
        }

        _changedApps.RemoveWhere(name => !_members.ContainsKey(name));
        var receivers = Receivers(wanted);
        var recipients = receivers.Select(member => member.Name);
        var readdressed = _retryRules || moved
            || !_appliedMembers.SetEquals(recipients)
            || receivers.Any(member => fleet.StampOf(member.Name) != member.Stamp);
        if (readdressed)
        {
            _retryRules = !await ReaddressAsync(receivers, ct, change).ConfigureAwait(false);
            if (_retryRules)
            {
                return false;
            }
        }

        return readdressed;
    }

    internal static bool CanReleaseHandoff(
        FleetControl fleet,
        FleetLive live,
        string? carrier,
        bool guarded)
    {
        if (fleet.Carrier != carrier)
        {
            return false;
        }

        if (carrier is null)
        {
            return !fleet.HoldingWithdrawal;
        }

        return guarded && live.ConnectedCarrier(carrier) is not null;
    }

    private async Task<bool> StopMembersAsync(
        IReadOnlyList<string> names,
        string? outgoing,
        string? incoming,
        CancellationToken change)
    {
        foreach (var name in names)
        {
            if (change.IsCancellationRequested)
            {
                return false;
            }

            if (name == outgoing && incoming is not null)
            {
                var transferred = await FinishTransferAsync(name, incoming, change).ConfigureAwait(false);
                if (!transferred)
                {
                    return false;
                }
            }
            else
            {
                await StopAsync(name).ConfigureAwait(false);
            }
        }

        return true;
    }

    private async Task<bool> FinishTransferAsync(
        string outgoing,
        string incoming,
        CancellationToken change)
    {
        var candidate = live.ConnectedCarrier(incoming);
        if (candidate is null || fleet.Carrier != incoming || fleet.HoldingWithdrawal || live.Handoff)
        {
            return false;
        }

        try
        {
            using var lease = await RouteManager.DrainCarrierAsync(outgoing, incoming, logger, change).ConfigureAwait(false);
            var ready = await GuardedAsync(incoming, change, requireResolver: true).ConfigureAwait(false);
            if (change.IsCancellationRequested || candidate != live.ConnectedCarrier(incoming)
                || !CanTransfer(fleet, live, incoming, ready))
            {
                return false;
            }

            var kept = false;
            if (fleet.Wanted.Contains(outgoing) && _members.TryGetValue(outgoing, out var member)
                && member.PromotedPid != 0)
            {
                var demoted = await DemoteCarrierAsync(member, change).ConfigureAwait(false);
                if (demoted is null)
                {
                    return false;
                }

                kept = demoted.Value;
            }

            live.ReleaseCarrier();
            live.Stirred();
            selected.SignalStatus();
            if (!kept)
            {
                await StopAsync(outgoing).ConfigureAwait(false);
            }

            return true;
        }
        catch (OperationCanceledException ex) when (change.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Cancelled carrier transfer from {Outgoing} to {Incoming}", outgoing, incoming);
            return false;
        }
    }

    private async Task<bool?> DemoteCarrierAsync(
        FleetMember outgoing,
        CancellationToken change)
    {
        var name = outgoing.Name;
        var serviceName = TunnelPaths.ServiceName(name);
        using var service = new ServiceStatusWatch(serviceName);
        var pid = outgoing.PromotedPid;
        if (service.Read()?.RunningPid != pid)
        {
            return false;
        }

        var reply = await RuntimeSnapshotPipe.DemoteCarrierAsync(name, pid, logger, change).ConfigureAwait(false);
        if (service.Read()?.RunningPid != pid || reply is { Supported: false })
        {
            return false;
        }

        if (reply is not { Completed: true } || !live.DemoteCarrier(outgoing, pid))
        {
            return null;
        }

        logger.LogInformation("{Name}: keeping the VPN process {Pid} as a standby", name, pid);
        return true;
    }

    private async Task<bool> StageStandbyAsync(
        FleetMember member,
        CancellationToken change)
    {
        var name = member.Name;
        var serviceName = TunnelPaths.ServiceName(name);
        using var service = new ServiceStatusWatch(serviceName);
        var pid = service.Read()?.RunningPid ?? 0;
        if (pid == 0 || change.IsCancellationRequested)
        {
            return false;
        }

        var peer = default(RuntimeSnapshotPipe.VpnPeer);
        try
        {
            peer = await RuntimeSnapshotPipe.CheckStandbyAsync(name, pid, logger, change).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (change.IsCancellationRequested)
        {
            logger.LogDebug(ex, "{Name}: standby check cancelled", name);
            return false;
        }

        var current = service.Read()?.RunningPid;
        if (change.IsCancellationRequested || peer is null || current != pid || !member.Control.CanCarry)
        {
            return false;
        }

        if (peer.Stalled)
        {
            var now = Environment.TickCount64;
            fleet.DeferStandby(name, member.Control, now);
            return false;
        }

        if (!peer.CanPromote)
        {
            return true;
        }

        if (!fleet.StageStandby(member, pid, current, peer, change))
        {
            return false;
        }

        logger.LogInformation("{Name}: preparing the connected VPN process {Pid} to own the routes and DNS", name, pid);
        return true;
    }

    private async Task<bool> PrepareCarrierAsync(
        string next,
        CancellationToken ct,
        CancellationToken change)
    {
        if (change.IsCancellationRequested || fleet.Carrier != next)
        {
            return false;
        }

        if (_members.TryGetValue(next, out var candidate) && !candidate.Duties.CarriesDefault)
        {
            var protectedRoutes = await ProtectHandoffAsync([next], ct).ConfigureAwait(false);
            if (!protectedRoutes || change.IsCancellationRequested || fleet.Carrier != next)
            {
                return false;
            }

            await StopAsync(next).ConfigureAwait(false);
        }

        if (change.IsCancellationRequested || fleet.Carrier != next)
        {
            return false;
        }

        if (!_members.ContainsKey(next))
        {
            await StartAsync(next, ct).ConfigureAwait(false);
            var member = _members[next];
            await SettleAsync(member, live, true, change).ConfigureAwait(false);
            await SquarePeersAsync(ct).ConfigureAwait(false);
        }

        if (change.IsCancellationRequested || fleet.Carrier != next || live.ConnectedCarrier(next) is null)
        {
            return false;
        }

        var ready = await GuardedAsync(next, ct, requireResolver: true).ConfigureAwait(false);
        if (change.IsCancellationRequested || fleet.Carrier != next)
        {
            return false;
        }

        if (CanReleaseHandoff(fleet, live, next, ready))
        {
            _members[next].ConfirmPromotion();
            return true;
        }

        var now = Environment.TickCount64;
        if (live.PreparationExpired(next, now, WintunPromotionLimit))
        {
            var held = await ProtectHandoffAsync([next], ct).ConfigureAwait(false);
            if (held && !change.IsCancellationRequested && fleet.Carrier == next)
            {
                logger.LogWarning("{Name}: retrying the pending carrier after a route or DNS timeout", next);
                await StopAsync(next).ConfigureAwait(false);
            }
        }

        return false;
    }

    internal static bool CanTransfer(
        FleetControl fleet,
        FleetLive live,
        string replacement,
        bool ready)
    {
        return !fleet.HoldingWithdrawal && !live.Handoff && CanReleaseHandoff(fleet, live, replacement, ready);
    }

    private async Task<bool> GuardedAsync(
        string name,
        CancellationToken ct,
        bool requireResolver = false)
    {
        var serviceName = TunnelPaths.ServiceName(name);
        using var service = new ServiceStatusWatch(serviceName);
        var pid = service.Read()?.RunningPid ?? 0;
        if (pid == 0)
        {
            return false;
        }

        var candidate = live.ConnectedCarrier(name);
        if (candidate is null || fleet.Carrier != name || !_members.TryGetValue(name, out var member)
            || member.Control != candidate || member.PromotionPid != 0 && member.PromotionPid != pid)
        {
            return false;
        }

        var peer = await RuntimeSnapshotPipe.ActivateCarrierAsync(name, pid, logger, ct).ConfigureAwait(false);
        var current = service.Read()?.RunningPid;
        return !ct.IsCancellationRequested && fleet.Carrier == name && live.ConnectedCarrier(name) == candidate
            && CarrierLaunch.Ready(peer, pid, current, requireResolver)
            && (member.PromotionPid == 0 || candidate.Promotion.Request(pid));
    }

    private TunnelDuties? RunningDuties(string name) => _members.GetValueOrDefault(name)?.Duties;

    internal static (IReadOnlyList<string> Stop, IReadOnlyList<string> Start) PlanChange(
        IReadOnlyList<string> ordered,
        Func<string, TunnelDuties?> running,
        Func<string, TunnelDuties> requested)
    {
        var stopping = new List<string>();
        var starting = new List<string>();
        foreach (var name in ordered)
        {
            var duties = running(name);
            if (duties is null)
            {
                starting.Add(name);
            }
            else if (duties != requested(name))
            {
                stopping.Add(name);
                starting.Add(name);
            }
        }

        return (stopping, starting);
    }

    /// <summary>
    /// The tunnels told to read again which names the others carry: every standing one once a share of the rules
    /// was taken up without reconnecting, none otherwise.
    /// </summary>
    internal static IReadOnlyList<string> LentAudience(bool readdressed, IEnumerable<string> standing)
    {
        return readdressed ? [.. standing] : [];
    }

    // The servers in the order of the chain: the carrier first, the reserve by place, and one the chain does
    // not list behind them.
    internal static List<string> Ordered(FleetControl fleet, IReadOnlyList<string> names)
    {
        var place = new Dictionary<string, int>(StringComparer.Ordinal);
        var order = fleet.Order;
        for (var at = 0; at < order.Count; at++)
        {
            place[order[at]] = at;
        }

        var carrier = fleet.Carrier;
        return [.. names.OrderBy(name => name != carrier)
            .ThenBy(name => place.TryGetValue(name, out var at) ? at : int.MaxValue)];
    }

    internal static async Task SettleAsync(
        FleetMember member,
        FleetLive live,
        bool changingDuties,
        CancellationToken change,
        TimeProvider? clock = null)
    {
        var budget = StartBudget(member.Duties, changingDuties);
        var control = member.Control;
        if (budget > TimeSpan.Zero)
        {
            var wintunLimit = changingDuties ? WintunPromotionLimit : budget;
            var time = clock ?? TimeProvider.System;
            await control.WaitForConnectOutcomeAsync(budget, wintunLimit, time, change).ConfigureAwait(false);
        }

        if (member.Duties.CarriesDefault && !control.CanCarry && !change.IsCancellationRequested)
        {
            live.Stirred();
        }
    }

    internal static TimeSpan StartBudget(TunnelDuties duties, bool changingDuties)
    {
        if (!changingDuties)
        {
            return RaiseLimit;
        }

        return duties.CarriesDefault ? PromotionLimit : TimeSpan.Zero;
    }

    // Hands every tunnel of the set the ones standing alongside it and has them square their leak protection with
    // the new list. A tunnel that came up after the one carrying the machine was armed is let through it here.
    private async Task SquarePeersAsync(CancellationToken ct)
    {
        var standing = _members.Keys.ToArray();
        await WritePeersAsync(standing, ct).ConfigureAwait(false);
        foreach (var name in standing)
        {
            _ = Task.Run(() => RuntimeSnapshotPipe.Send(name, RuntimeSnapshotPipe.OpPeers, logger), CancellationToken.None);
        }
    }

    private Task WritePeersAsync(IReadOnlyList<string> standing, CancellationToken ct)
    {
        return PublishPeersAsync(store, standing, includeAdapters: true, ct);
    }

    internal static async Task PublishPeersAsync(
        IStateStore store,
        IReadOnlyList<string> standing,
        bool includeAdapters,
        CancellationToken ct)
    {
        foreach (var name in standing)
        {
            var others = standing.Where(peer => !string.Equals(peer, name, StringComparison.Ordinal));
            var peers = string.Join('\n', others);
            if (includeAdapters)
            {
                var adapterKey = TunnelPaths.AdapterPeersKey(name);
                await store.SetSettingAsync(adapterKey, peers, ct).ConfigureAwait(false);
            }

            var key = TunnelPaths.PeersKey(name);
            await store.SetSettingAsync(key, peers, ct).ConfigureAwait(false);
        }
    }

    private FleetMember[] Receivers(IReadOnlyList<string> wanted)
    {
        return _members.Values.Where(member => member.Control.Connected && wanted.Contains(member.Name)).ToArray();
    }

    private async Task<bool> ReaddressAsync(
        FleetMember[] receivers,
        CancellationToken ct,
        CancellationToken change)
    {
        try
        {
            var names = receivers.Select(member => member.Name).ToArray();
            var stamps = names.ToDictionary(name => name, fleet.StampOf, StringComparer.Ordinal);
            var active = live.ChangeToken;
            foreach (var name in names)
            {
                var before = await AppsOfAsync(name, ct).ConfigureAwait(false);
                await RoutingProjection.ProjectAsync(store, geo, fleet, name, logger, ct).ConfigureAwait(false);
                var after = await AppsOfAsync(name, ct).ConfigureAwait(false);
                if (!before.SetEquals(after))
                {
                    _changedApps.Add(name);
                }
            }

            if (_changedApps.Overlaps(names))
            {
                var protectedApps = await ProtectHandoffAsync(_changedApps, ct).ConfigureAwait(false);
                if (!protectedApps)
                {
                    return false;
                }
            }

            await PublishPeersAsync(store, names, includeAdapters: false, ct).ConfigureAwait(false);
            using var batch = CancellationTokenSource.CreateLinkedTokenSource(change, active);
            var ready = await HandoffAsync(names, SendAsync, batch.Token).ConfigureAwait(false);
            if (!ready)
            {
                return false;
            }

            _appliedMembers = names.ToHashSet(StringComparer.Ordinal);
            foreach (var member in receivers)
            {
                var name = member.Name;
                if (_changedApps.Remove(name))
                {
                    await StopAsync(name).ConfigureAwait(false);
                    await StartAsync(name, ct).ConfigureAwait(false);
                    var replacement = _members[name];
                    await SettleAsync(replacement, live, false, change).ConfigureAwait(false);
                    continue;
                }

                member.Took(stamps[name]);
            }

            return true;
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested || change.IsCancellationRequested)
        {
            return false;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Unable to apply the routing list to the running tunnels. Retrying.");
            return false;
        }

        async Task<string?> SendAsync(string name, string operation)
        {
            var response = await Task.Run(() => RuntimeSnapshotPipe.Send(name, operation, logger), ct).ConfigureAwait(false);
            if (response != "ok")
            {
                logger.LogWarning("{Name}: operation {Operation} was not acknowledged. Retrying.", name, operation);
            }

            return response;
        }
    }

    internal static async Task<bool> HandoffAsync(
        IReadOnlyList<string> names,
        Func<string, string, Task<string?>> send,
        CancellationToken change)
    {
        foreach (var operation in new[] { RuntimeSnapshotPipe.OpPrepareRules, RuntimeSnapshotPipe.OpRules })
        {
            foreach (var name in names)
            {
                if (change.IsCancellationRequested || await send(name, operation).ConfigureAwait(false) != "ok")
                {
                    return false;
                }
            }
        }

        return !change.IsCancellationRequested;
    }

    // The applications the tunnel's share names.
    private async Task<HashSet<string>> AppsOfAsync(string name, CancellationToken ct)
    {
        var projected = await store.GetActiveTunnelGeoAsync(name, ct);
        return projected is null ? [] : new HashSet<string>(projected.Apps, StringComparer.OrdinalIgnoreCase);
    }

    // The mode's own state is written once a request has moved the set: a start that did not raise what it
    // remembered must leave that memory where it is.
    private async Task PersistAsync(CancellationToken ct)
    {
        if (!fleet.Moved)
        {
            return;
        }

        try
        {
            await fleetStore.SaveAsync(fleet.Snapshot(), ct);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the set could not be written down; it stands as asked and is written again on the next request");
        }
    }

    private async Task StartAsync(string name, CancellationToken ct)
    {
        var standing = _members.Keys.Append(name).ToArray();
        await WritePeersAsync(standing, ct).ConfigureAwait(false);
        var duties = fleet.For(name);
        var staging = duties.CarriesDefault && fleet.Staging(name);
        var stamp = fleet.StampOf(name);
        var member = factory.Start(name, duties, stamp, ct);
        _members[name] = member;
        live.Publish(name, member.Control, member.Duties, staging);
        _ = WatchAsync(member, member.Stop.Token);
        logger.LogInformation("{Name}: connecting as one of {Count} tunnel(s); it {Carries} what no rule sends elsewhere",
            name, _members.Count, duties.CarriesDefault ? "carries" : "does not carry");
    }

    // Wakes the loop when a tunnel of the set stands up or gives up, so the rules addressed to it move with it.
    private async Task WatchAsync(FleetMember member, CancellationToken ct)
    {
        var stood = false;
        var gaveUp = false;
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var status = member.Control.StatusToken;
                var connected = member.Control.CanCarry;
                var failed = member.Control.ConnectFailed || member.Control.ServiceLost;
                if (connected != stood || failed != gaveUp)
                {
                    stood = connected;
                    gaveUp = failed;
                    live.Stirred();
                }

                await member.Control.WaitForStatusAsync(status, ct).ConfigureAwait(false);
                selected.SignalStatus();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    // Carries a renamed tunnel over and dials it again under the new name.
    private void Follow(string oldName, string newName)
    {
        if (!_members.Remove(oldName, out var member))
        {
            return;
        }

        member.Control.RetargetName(oldName, newName);
        _members[newName] = new FleetMember(newName, member.Duties, member.Stamp, member.Control, member.Stop, member.Run);
        live.Retarget(oldName, newName);
        logger.LogInformation("{Old} is called '{New}' from now on; it is dialled again under that name", oldName, newName);
    }

    private async Task StopAsync(string name)
    {
        if (!_members.Remove(name, out var member))
        {
            return;
        }

        logger.LogInformation("{Name}: disconnecting; {Count} tunnel(s) left up", name, _members.Count);
        member.Control.SetRunning(false);
        await member.Stop.CancelAsync();
        try
        {
            await member.Run;
        }
        catch (OperationCanceledException)
        {
        }

        // Taken off the list once it is down: while it tears itself down its card shows the disconnect.
        live.Drop(name);
        member.Stop.Dispose();
    }

    private async Task StopAllAsync()
    {
        foreach (var name in _members.Keys.ToArray())
        {
            await StopAsync(name);
        }

        live.Clear();
    }

    // Looks the balancer over on a timer, so a rule riding the quickest server follows the readings and goes
    // back to the primary the moment it answers again.
    private async Task BalanceAsync(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                await selected.WaitUntilRunningAsync(ct).ConfigureAwait(false);
                var settings = await settingsStore.LoadAsync(ct).ConfigureAwait(false);
                var policy = settings.Balance();
                fleet.SetPolicy(policy);
                var interval = TimeSpan.FromSeconds(policy.IntervalSeconds);
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }

            if (fleet.Rebalance(live.RoundTrips()))
            {
                selected.SignalStatus();
                logger.LogInformation("the balancer holds '{Name}' from now on; the tunnels take the rules riding it over again", fleet.Best);
            }

            // The wait a fallen tunnel keeps its rules for runs out between requests, so the look ends it.
            var fallen = live.Fallen();
            if (!fallen.SetEquals(_fallen))
            {
                _fallen = fallen;
                live.Stirred();
            }
        }
    }

    private bool WantsATunnel()
    {
        return fleet.Wanted.Count > 0;
    }

    private static async Task IdleAsync(CancellationToken token)
    {
        try
        {
            await Task.Delay(Timeout.InfiniteTimeSpan, token);
        }
        catch (OperationCanceledException)
        {
        }
    }
}
