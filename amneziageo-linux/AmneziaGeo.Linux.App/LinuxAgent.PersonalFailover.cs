using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Linux.App;

internal sealed partial class LinuxAgent
{
    private Task? _sampledXrayConnection;
    private long _nextPersonalXrayCheck;
    private int _personalXrayFailures;

    private async Task<bool> CheckPersonalXrayAsync(CancellationToken ct)
    {
        var connection = _connectWork;
        var now = Environment.TickCount64;
        if (_sampledXrayConnection != connection)
        {
            _sampledXrayConnection = connection;
            _personalXrayFailures = 0;
            _nextPersonalXrayCheck = now + 15_000;
        }

        if (now < _nextPersonalXrayCheck || _boundTarget is not { } name || !_desiredConnected)
        {
            return false;
        }

        _nextPersonalXrayCheck = now + 15_000;
        var backups = await ReadBackupsAsync(name, ct).ConfigureAwait(false);
        if (backups.Count == 0 || !Current())
        {
            _personalXrayFailures = 0;
            return false;
        }

        var carrying = await _tunnel.CheckRunningXrayAsync(ct).ConfigureAwait(false);
        if (carrying != false || !Current())
        {
            _personalXrayFailures = 0;
            return false;
        }

        if (++_personalXrayFailures < 2)
        {
            return false;
        }

        return await GatedAsync(() => Current() ? QueuePersonalBackupAsync(name, ct) : Task.FromResult(false),
            ct).ConfigureAwait(false);

        bool Current() => ReferenceEquals(connection, _connectWork) && _boundTarget == name && _desiredConnected
            && connection.IsCompleted && _tunnel.XrayReady;
    }

    private async Task<IReadOnlyList<PersonalReconnect.Backup>> ReadBackupsAsync(
        string? name,
        CancellationToken ct)
    {
        if (name is null || VpnNodeSelections.For(_store).Get(name) is not null)
        {
            return [];
        }

        try
        {
            return await _personalReconnect.BackupsAsync(name, LinuxXrayProcess.Available, ct).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is not OperationCanceledException)
        {
            _log.Error("agent", "could not read personal subscription priorities", ex);
            return [];
        }
    }

    private async Task ConnectPersonalProfilesAsync(
        string? requested,
        string? failed,
        CancellationToken ct)
    {
        var selection = _selectedTarget;
        var backups = await ReadBackupsAsync(failed ?? requested, ct).ConfigureAwait(false);
        if (failed is null)
        {
            var first = await ChangeConnectionAsync("connect", ct, requested, hasBackup: backups.Count > 0).ConfigureAwait(false);
            if (first.Ok || backups.Count == 0 || !NetworkFailure())
            {
                return;
            }
        }
        else if (backups.Count == 0)
        {
            await ChangeConnectionAsync("connect", ct, failed).ConfigureAwait(false);
            return;
        }

        for (var index = 0; index < backups.Count; index++)
        {
            var backup = backups[index];
            ct.ThrowIfCancellationRequested();
            if (!_handoff.Active && !await LinuxStartGuard.EnsureAsync(_store, _offers, backup.Name,
                _handoff.BeginPreparationAsync, ct).ConfigureAwait(false))
            {
                await ProtectionUnavailableAsync().ConfigureAwait(false);
                return;
            }

            _failedVpn = null;
            var hasNext = index + 1 < backups.Count;
            var ack = await ChangeConnectionAsync("connect", ct, backup.Name, hasBackup: hasNext).ConfigureAwait(false);
            if (ack.Ok)
            {
                if (_boundStatus == ConnectionStatus.Connected && _selectedTarget == selection
                    && (selection == requested || selection == failed))
                {
                    await StoreSelectedTargetAsync(backup.Name, ct).ConfigureAwait(false);
                    _personalReconnect.Recovered(backup.Source, backup.Priority);
                    await PushAsync(ct).ConfigureAwait(false);
                }

                return;
            }

            if (!NetworkFailure())
            {
                return;
            }
        }

        bool NetworkFailure()
        {
            return Enum.TryParse<ConnectFailureReason>(_connectFailReason, out var reason)
                && DialPathProbe.IsNetworkFailure(reason);
        }
    }

    private async Task<bool> SwitchAfterLossAsync(
        LinkLossProbe? probe,
        CancellationToken ct)
    {
        if (await SwitchHeldVpnAsync(probe, ct).ConfigureAwait(false))
        {
            return true;
        }

        return ReferenceEquals(probe, _loss) && _desiredConnected && _tunnel.Running && _connectWork.IsCompleted
            && _boundTarget is { } failed && await QueuePersonalBackupAsync(failed, ct).ConfigureAwait(false);
    }

    private async Task<bool> QueuePersonalBackupAsync(
        string failed,
        CancellationToken ct)
    {
        var backups = await ReadBackupsAsync(failed, ct).ConfigureAwait(false);
        if (backups.Count == 0 || _hold.Active && !await _handoff.BeginAsync().ConfigureAwait(false))
        {
            return false;
        }

        var next = backups[0].Name;
        _log.Info("agent", $"switching from '{failed}' to personal subscription reserve '{next}'");
        var queued = await SetConnectionAsync("connect", ct, next, retry: true, failedProfile: failed).ConfigureAwait(false);
        return queued.Ok;
    }
}
