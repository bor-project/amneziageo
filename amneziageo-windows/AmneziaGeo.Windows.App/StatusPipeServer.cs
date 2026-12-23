using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Hosts the agent's status pipe: accepts UI clients and periodically pushes status snapshots.
/// </summary>
internal sealed class StatusPipeServer(AgentStatusBroker broker, AgentControl control, ILogger<StatusPipeServer> logger) : BackgroundService
{
    internal static readonly string TrayPipe = IpcContract.PipeName + ".Tray";
    private static readonly TimeSpan _pushInterval = TimeSpan.FromSeconds(2);
    private static readonly TimeSpan _trayRecheck = TimeSpan.FromSeconds(30);

    /// <inheritdoc/>
    protected override Task ExecuteAsync(CancellationToken stoppingToken)
    {
        var updates = PushLoopAsync(stoppingToken);
        var windows = AcceptLoopAsync(false, stoppingToken);
        var tray = AcceptLoopAsync(true, stoppingToken);
        return Task.WhenAll(updates, windows, tray);
    }

    private async Task AcceptLoopAsync(bool trayOnly, CancellationToken ct)
    {
        var name = trayOnly ? TrayPipe : IpcContract.PipeName;
        while (!ct.IsCancellationRequested)
        {
            NamedPipeServerStream pipe;
            try
            {
                pipe = CreatePipe(name);
            }
            catch (Exception ex)
            {
                // Held pipe is expected and recoverable: back off without flooding the journal.
                var taken = ex is UnauthorizedAccessException or IOException;
                if (taken)
                {
                    logger.LogWarning("the channel the app talks over is still held by another copy ({Reason}); the window will not show a status until it is free, retrying every 5 s", ex.GetType().Name);
                }
                else
                {
                    logger.LogError(ex, "the channel the app talks over could not be opened; the window will show no status until this succeeds, retrying every second");
                }

                try
                {
                    await Task.Delay(taken ? TimeSpan.FromSeconds(5) : TimeSpan.FromSeconds(1), ct);
                }
                catch (OperationCanceledException)
                {
                    return;
                }

                continue;
            }

            try
            {
                await pipe.WaitForConnectionAsync(ct);
            }
            catch (OperationCanceledException)
            {
                await pipe.DisposeAsync();
                return;
            }
            catch (IOException ex)
            {
                logger.LogWarning(ex, "waiting for the app to connect failed; the channel is reopened, the window reconnects by itself");
                await pipe.DisposeAsync();
                continue;
            }

            _ = broker.HandleClientAsync(pipe, trayOnly, ct);
        }
    }

    internal static TimeSpan NextRefresh(bool running, bool hasWindow)
    {
        if (!running)
        {
            return Timeout.InfiniteTimeSpan;
        }

        return hasWindow ? _pushInterval : _trayRecheck;
    }

    private async Task PushLoopAsync(CancellationToken ct)
    {
        var changed = control.StatusToken;
        var lastTrayCheck = Environment.TickCount64;
        var retry = false;
        while (!ct.IsCancellationRequested)
        {
            var interval = retry ? _pushInterval : NextRefresh(control.Running, broker.HasFullSubscribers);
            using var wake = CancellationTokenSource.CreateLinkedTokenSource(changed, ct);
            try
            {
                await Task.Delay(interval, wake.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (changed.IsCancellationRequested)
            {
            }

            ct.ThrowIfCancellationRequested();
            var previous = changed;
            changed = control.StatusToken;
            var signalled = previous.IsCancellationRequested || previous != changed;
            var now = Environment.TickCount64;
            var includeTray = retry || signalled || interval == _trayRecheck || now - lastTrayCheck >= _trayRecheck.TotalMilliseconds;
            try
            {
                await broker.BroadcastIfChangedAsync(ct, includeTray).ConfigureAwait(false);
                retry = false;
                if (includeTray)
                {
                    lastTrayCheck = now;
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                retry = true;
                logger.LogWarning(ex, "the status could not be sent to the window; retrying");
            }
        }
    }

    private static NamedPipeServerStream CreatePipe(string name)
    {
        var security = new PipeSecurity();
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.AuthenticatedUserSid, null),
            PipeAccessRights.ReadWrite,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.LocalSystemSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));
        security.AddAccessRule(new PipeAccessRule(
            new SecurityIdentifier(WellKnownSidType.BuiltinAdministratorsSid, null),
            PipeAccessRights.FullControl,
            AccessControlType.Allow));

        return NamedPipeServerStreamAcl.Create(
            name,
            PipeDirection.InOut,
            NamedPipeServerStream.MaxAllowedServerInstances,
            PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous,
            inBufferSize: 4096,
            outBufferSize: 4096,
            security);
    }
}
