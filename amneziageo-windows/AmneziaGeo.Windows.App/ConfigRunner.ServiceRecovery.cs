using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class ConfigRunner
{
    private WindowsFirewall? _serviceHold;
    private uint _sessionPid;
    private bool _staging;

    private async Task StopRetryAsync(
        string name,
        ConnectFailureReason reason,
        string detail,
        CancellationToken ct)
    {
        Stop(name);
        await SetStateAsync(ConnectionStatus.Disconnected).ConfigureAwait(false);
        ct.ThrowIfCancellationRequested();
        if (_serviceHold is null)
        {
            control.FailConnect(reason, detail);
            return;
        }

        control.FailHeld(reason, detail);
        await IdleAsync(ct).ConfigureAwait(false);
    }

    private void ReleaseServiceHold()
    {
        _serviceHold?.Dispose();
        _serviceHold = null;
    }

    private async Task<bool> ProtectSessionAsync(
        string name,
        bool started,
        CancellationToken ct)
    {
        await GuardAsync(name, ct).ConfigureAwait(false);
        if (!_hold.Guard || !_duties.CarriesDefault)
        {
            ReleaseServiceHold();
            return true;
        }

        if (!started && _serviceHold is not null)
        {
            return true;
        }

        if (_serviceHold is null)
        {
            var peers = _isXray ? await ReadTransportsAsync(name, ct).ConfigureAwait(false) : [];
            _serviceHold = WindowsFirewall.HoldForService(guardLogger, peers);
            if (_serviceHold is null)
            {
                return false;
            }
        }
        else if (!_isXray)
        {
            _serviceHold.PermitHandoffTransports([]);
        }

        var pid = _sessionPid;
        var peer = await RuntimeSnapshotPipe.ProtectCarrierAsync(name, pid, logger, ct).ConfigureAwait(false);
        var serviceName = TunnelPaths.ServiceName(name);
        using var watch = new ServiceStatusWatch(serviceName);
        var current = watch.Read()?.RunningPid;
        return ProtectedCarrier(peer, pid, current, _staging);
    }

    internal static bool ProtectedCarrier(
        RuntimeSnapshotPipe.VpnPeer? peer,
        uint expected,
        uint? current,
        bool staging)
    {
        return expected > 0 && current == expected && peer is { Guarded: true }
            && (peer.RoutesReady ? peer.ServiceProtected : staging);
    }

    private async Task<bool> AllowXrayRetryAsync(
        string name,
        CancellationToken ct)
    {
        if (_serviceHold is null)
        {
            return true;
        }

        var peers = await ReadTransportsAsync(name, ct).ConfigureAwait(false);
        if (peers.Count == 0)
        {
            return false;
        }

        _serviceHold.PermitHandoffTransports(peers);
        return true;
    }

    private async Task PermitStandbyTransportsAsync(
        string name,
        WindowsFirewall guard,
        CancellationToken ct)
    {
        var peers = roster.Standing(name).Where(peer => peer != name).ToArray();
        if (peers.Length == 0)
        {
            return;
        }

        try
        {
            var endpoints = await PeerTransports.ReadAsync(peers, ReadAsync, ct).ConfigureAwait(false);
            guard.PermitHandoffTransports(endpoints);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            logger.LogWarning(ex, "{Name}: unable to permit the standby transports during service recovery", name);
        }

        Task<PeerTransports?> ReadAsync(string peer, CancellationToken token) =>
            RuntimeSnapshotPipe.ReadPeerTransportsAsync(peer, logger, token);
    }

    private Task<IReadOnlyCollection<PeerTransport>> ReadTransportsAsync(
        string name,
        CancellationToken ct)
    {
        return PeerTransports.ReadAsync([name], ReadAsync, ct);

        Task<PeerTransports?> ReadAsync(string peer, CancellationToken token) =>
            RuntimeSnapshotPipe.ReadPeerTransportsAsync(peer, logger, token);
    }

    private async Task<bool> WaitForServiceAsync(
        string name,
        Task changingNode,
        CancellationToken ct)
    {
        var serviceName = TunnelPaths.ServiceName(name);
        using var watch = new ServiceStatusWatch(serviceName);
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var deadline = Environment.TickCount64 + (long)_livenessPoll.TotalMilliseconds;
        while (!ct.IsCancellationRequested)
        {
            var snapshot = watch.Read();
            if (ServiceEnded(snapshot, _sessionPid)
                || snapshot is null && serviceManager.QueryState(name) is "STOPPED" or "ABSENT")
            {
                return true;
            }

            var remaining = deadline - Environment.TickCount64;
            if (remaining <= 0 || changingNode.IsCompleted)
            {
                break;
            }

            var timeout = TimeSpan.FromMilliseconds(remaining);
            var change = watch.WaitAsync(timeout, stop.Token);
            var promotion = control.Promotion.Signal;
            var completed = promotion is null
                ? await Task.WhenAny(changingNode, change).ConfigureAwait(false)
                : await Task.WhenAny(changingNode, change, promotion).ConfigureAwait(false);
            if (completed != change)
            {
                await stop.CancelAsync().ConfigureAwait(false);
            }

            try
            {
                await change.ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (stop.IsCancellationRequested)
            {
                break;
            }
        }

        return false;
    }

    internal static bool ServiceEnded(ServiceStatusWatch.Snapshot? observed, uint expected)
    {
        return expected != 0 && observed is { } current && current.RunningPid != expected;
    }
}
