using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Reverts leftover network mutations from a previous tunnel session.
/// </summary>
internal sealed class NetworkReconciler(DnsConfigurator dns, RouteManager routes, ILogger<NetworkReconciler> logger)
{
    internal async Task RetryBootAsync(Func<bool> requested, CancellationToken ct)
    {
        var interval = TimeSpan.FromSeconds(6);
        for (var attempt = 0; attempt < 10; attempt++)
        {
            try
            {
                await Task.Delay(interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }

            if (requested() || !HasPendingRestore())
            {
                return;
            }

            Reconcile(requested);
        }
    }

    private bool HasPendingRestore()
    {
        try
        {
            var doh = TunnelPaths.LocalDohDirectory();
            return TunnelPaths.DnsStateFiles().Any()
                || TunnelPaths.RouteStateFiles().Any()
                || TunnelPaths.LanStateFiles().Any()
                || TunnelPaths.HostRouteDirectories().Any()
                || (Directory.Exists(doh) && Directory.EnumerateFiles(doh, "*.json").Any());
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "Could not enumerate pending network restores");
            return true;
        }
    }

    /// <summary>
    /// Restores persisted DNS and removes persisted exclusion routes. <paramref name="abortIf"/> (the boot path
    /// only) stands the cleanup down the moment a tunnel bring-up is requested, so it never reverts a live tunnel.
    /// <paramref name="keep"/> names the tunnels whose records are left in place.
    /// </summary>
    public void Reconcile(Func<bool>? abortIf = null, IEnumerable<string>? keep = null)
    {
        Step(() => dns.RestoreSaved(abortIf, keep), "dns restore");
        Step(() => LocalDohOwnership.Reconcile(TunnelPaths.LocalDohDirectory(), new LocalDohResources(logger), logger,
            keep: keep, abortIf: abortIf), "encrypted names restore");
        Step(() => routes.RestoreSavedExclusions(abortIf, keep), "route exclusion restore");
        Step(() => routes.RestoreSavedLanExclusions(abortIf, keep), "lan exclusion restore");
        Step(() => routes.ReconcileHostRoutes(abortIf, keep), "host route restore");
        logger.LogDebug("network state reconciled");
    }

    /// <summary>
    /// Reverts what the named tunnel left behind and leaves every other tunnel's records in place.
    /// </summary>
    public void Reconcile(string tunnel)
    {
        Step(() => dns.Restore(tunnel), "dns restore");
        Step(() => LocalDohOwnership.Reconcile(TunnelPaths.LocalDohDirectory(), new LocalDohResources(logger), logger,
            tunnel: tunnel), "encrypted names restore");
        Step(() => routes.RemoveEndpointExclusions(tunnel), "route exclusion restore");
        Step(() => routes.RemoveLanExclusions(tunnel), "lan exclusion restore");
        Step(() => routes.ReconcileHostRoutes(tunnel), "host route restore");
        logger.LogDebug("network state of {Tunnel} reconciled", tunnel);
    }

    // Fault-isolate each step: a WMI/IP-helper hiccup must not fault boot startup or skip the later restores.
    private void Step(Action action, string what)
    {
        try
        {
            action();
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "cleaning up after an earlier session failed at the step '{What}'; leftover routes or DNS settings may remain until the next start", what);
        }
    }
}
