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
        var windows = AcceptLoopAsync(IpcContract.PipeName, (pipe, ct) => broker.HandleClientAsync(pipe, false, ct), stoppingToken);
        var tray = AcceptLoopAsync(TrayPipe, (pipe, ct) => broker.HandleClientAsync(pipe, true, ct), stoppingToken);
        var journal = AcceptLoopAsync(IpcContract.LogFollowPipe, broker.HandleLogFollowAsync, stoppingToken);
        return Task.WhenAll(updates, windows, tray, journal);
    }

    private async Task AcceptLoopAsync(
        string name,
        Func<NamedPipeServerStream, CancellationToken, Task> handle,
        CancellationToken ct)
    {
        var retry = new StatusPipeRetryDelay();
        try
        {
            while (!ct.IsCancellationRequested)
            {
                var opening = true;
                try
                {
                    var pipe = CreatePipe(name);
                    opening = false;
                    try
                    {
                        await pipe.WaitForConnectionAsync(ct).ConfigureAwait(false);
                    }
                    catch
                    {
                        await pipe.DisposeAsync().ConfigureAwait(false);
                        throw;
                    }

                    retry.Reset();
                    _ = handle(pipe, ct);
                }
                catch (Exception ex) when (ex is not OperationCanceledException || !ct.IsCancellationRequested)
                {
                    var taken = opening && ex is (UnauthorizedAccessException or IOException);
                    var delay = retry.Next(taken ? 5 : 1);
                    var seconds = delay.TotalSeconds;
                    if (taken || !opening && ex is IOException)
                    {
                        logger.LogWarning(ex, "the app status channel is temporarily unavailable; retrying in {Seconds} s", seconds);
                    }
                    else
                    {
                        logger.LogError(ex, "the app status channel could not be opened; retrying in {Seconds} s", seconds);
                    }

                    await Task.Delay(delay, ct).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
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
