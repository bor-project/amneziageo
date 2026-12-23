using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class ConfigRunner
{
    private async Task CheckProtectionAsync(
        string target,
        DateTime attempt,
        int serviceCode,
        bool silent,
        CancellationToken ct)
    {
        try
        {
            var key = TunnelPaths.ProtectionKey(target);
            var stored = await store.GetSettingAsync(key, ct).ConfigureAwait(false);
            var signal = ProtectionSignal.Read(stored, attempt, logger);
            if (signal is null && silent)
            {
                var current = await RuntimeSnapshotPipe.ReadProtectionAsync(target, logger, ct).ConfigureAwait(false);
                var carrier = current?.Component ?? ProtectedComponent.Tunnel;
                signal = current is { Pending: true }
                    ? current
                    : new ProtectionSignal(carrier, ProtectionIssue.None, 0, attempt);
            }

            if (signal is null)
            {
                var issue = WindowsProtection.Classify(serviceCode);
                if (issue != ProtectionIssue.None || serviceCode == 2)
                {
                    signal = new ProtectionSignal(ProtectedComponent.Tunnel, issue, serviceCode, attempt, CheckLaunch: true);
                }
            }

            await ApplyProtectionAsync(target, signal, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "Could not check the cause of the failed VPN start");
        }
    }

    private async Task MonitorProtectionAsync(string target, CancellationToken ct)
    {
        var previous = default(ProtectionSignal);
        using var timer = new PeriodicTimer(_livenessPoll);
        try
        {
            do
            {
                var signal = await RuntimeSnapshotPipe.ReadProtectionAsync(target, logger, ct).ConfigureAwait(false);
                if (signal is null || signal == previous)
                {
                    continue;
                }

                var active = signal.Pending ? signal : null;
                await ApplyProtectionAsync(target, active, ct).ConfigureAwait(false);
                previous = signal;
            }
            while (await timer.WaitForNextTickAsync(ct).ConfigureAwait(false));
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return;
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "Could not monitor the protection status of the VPN components");
        }
    }

    private async Task ApplyProtectionAsync(
        string target,
        ProtectionSignal? signal,
        CancellationToken ct)
    {
        var warning = default(ProtectionWarning);
        var evidence = default(WindowsProtectionEvents.Block);
        if (signal is not null)
        {
            if (signal.Issue is not (ProtectionIssue.GatewayOverload or ProtectionIssue.GatewayLoop))
            {
                var path = WindowsProtection.Executable(signal.Component);
                var operation = WindowsProtection.Operation(signal);
                var lookup = Task.Run(() => WindowsProtectionEvents.FindBlocker(path, signal.SinceUtc, logger, operation), ct);
                evidence = await lookup.WaitAsync(ct).ConfigureAwait(false);
            }

            warning = WindowsProtection.Resolve(target, signal, evidence?.Product);
        }

        if (!control.SetProtection(target, warning, ct))
        {
            return;
        }

        if (warning is not null && signal is not null)
        {
            if (warning.Issue == ProtectionIssue.GatewayLoop)
            {
                logger.LogWarning("Traffic from live gateway sockets repeatedly returned to the gateway");
                return;
            }

            var source = warning.Product ?? "unknown";
            var operation = WindowsProtection.Operation(signal);
            var reason = evidence is not null ? "block event" : signal.Issue switch
            {
                ProtectionIssue.GatewayOverload => "sustained CPU and UDP load",
                ProtectionIssue.InterferenceSuspected => "unconfirmed interference",
                _ => "Windows denial"
            };
            var executable = WindowsProtection.Executable(signal.Component);
            var component = Path.GetFileName(executable);
            logger.LogError("VPN component {Component} reported {Issue}, operation {Operation}, code {Code}, evidence {Evidence}, protection provider {Provider}, event {EventId} at {EventTimeUtc:O}",
                component, warning.Issue, operation, signal.Code, reason, source, evidence?.EventId, evidence?.TimeUtc);
        }
    }
}
