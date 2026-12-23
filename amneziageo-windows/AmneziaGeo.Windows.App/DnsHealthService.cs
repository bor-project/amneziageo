using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using Microsoft.Extensions.Hosting;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Watches whether this machine resolves names through the running tunnel's own proxy and hands the verdict to
/// the snapshot.
/// </summary>
internal sealed class DnsHealthService(
    AgentControl control,
    ResolverHolder resolver,
    AgentStatusBroker broker,
    ILogger<DnsHealthService> logger) : BackgroundService
{
    private static readonly TimeSpan _initialDelay = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan _interval = TimeSpan.FromSeconds(20);
    // Silent answers in a row before the verdict turns; one lost datagram is not a broken resolver.
    private const int Strikes = 2;

    private const int ProbeTimeoutMs = 1800;

    private AgentControl? _holder;
    private string? _target;
    private int _misses;

    protected override async Task ExecuteAsync(CancellationToken ct)
    {
        try
        {
            await Task.Delay(_initialDelay, ct).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            return;
        }

        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (!control.Running)
                {
                    _holder = null;
                    _target = null;
                    _misses = 0;
                    await ReportAsync(null, ct).ConfigureAwait(false);
                    await control.WaitUntilRunningAsync(ct).ConfigureAwait(false);
                }

                await CheckOnceAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                return;
            }
            catch (Exception ex)
            {
                // Only the stop token ends this watch: an inner cancellation is one failed check, not a reason
                // to leave the machine unwatched for the rest of the session.
                logger.LogDebug(ex, "the resolver check could not run");
            }

            try
            {
                await Task.Delay(_interval, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                return;
            }
        }
    }

    private async Task CheckOnceAsync(CancellationToken ct)
    {
        var holder = resolver.Current;
        var target = holder?.RunningTarget;
        if (!ReferenceEquals(holder, _holder) || !string.Equals(target, _target, StringComparison.Ordinal))
        {
            _holder = holder;
            _target = target;
            _misses = 0;
            await ReportAsync(null, ct).ConfigureAwait(false);
        }

        if (holder is not { Connected: true } || string.IsNullOrEmpty(target))
        {
            _misses = 0;
            await ReportAsync(null, ct).ConfigureAwait(false);
            return;
        }

        var system = await DnsHealthProbe.CheckSystemAsync(ct, logger).ConfigureAwait(false);
        if (!Current(holder, target))
        {
            return;
        }

        logger.LogDebug("Windows DNS check: {System}; consecutive failures: {Misses}", system, _misses);
        if (system.Served)
        {
            if (control.DnsFailure is not null)
            {
                logger.LogInformation("names are resolved through the tunnel again");
            }

            _misses = 0;
            await ReportAsync(null, ct).ConfigureAwait(false);
            return;
        }

        if (++_misses < Strikes || control.DnsFailure is not null)
        {
            return;
        }

        var listener = await RuntimeSnapshotPipe.ReadDnsListenerAsync(target, logger, ct).ConfigureAwait(false);
        var v4 = IPAddress.TryParse(listener?.Ipv4, out var ipv4) ? ipv4 : null;
        var v6 = IPAddress.TryParse(listener?.Ipv6, out var ipv6) ? ipv6 : null;
        var local4 = CheckLocalAsync(v4, ct);
        var local6 = CheckLocalAsync(v6, ct);
        var service = listener?.Encrypted == true ? Task.FromResult<DnsHealthResult?>(null) : CheckServiceAsync(v4, ct);
        await Task.WhenAll(local4, local6, service).ConfigureAwait(false);
        if (!Current(holder, target))
        {
            return;
        }

        var first = await local4.ConfigureAwait(false);
        var second = await local6.ConfigureAwait(false);
        var directed = await service.ConfigureAwait(false);
        var failure = RecordFailure(logger, target, listener, system, first, second, directed, AdapterDns(listener?.PortInUse == true));
        await ReportAsync(failure, ct).ConfigureAwait(false);
    }

    internal static DnsFailure RecordFailure(ILogger<DnsHealthService> logger, string target, DnsListenerStatus? listener,
        DnsHealthResult system, DnsHealthResult? local4, DnsHealthResult? local6, DnsHealthResult? directed,
        (string Adapters, string Loopback) dns)
    {
        var failure = DnsFailure.From(listener, local4?.Served == true || local6?.Served == true || directed?.Served == true);
        logger.LogError("DNS check failed for {Tunnel}: reason {Reason}; Windows resolver {System}; local IPv4 {Ipv4} result {Local4}; local IPv6 {Ipv6} result {Local6}; directed Windows DNS Client {Service}; local DoH {Encrypted}; conflict owner {Owner}; active adapter DNS servers {Adapters}; observed loopback UDP 53 owners {Observed}",
            target, failure.Reason, system, listener?.Ipv4, local4, listener?.Ipv6, local6, directed, listener?.Encrypted,
            failure.Process ?? "(unidentified)", dns.Adapters, dns.Loopback);
        return failure;
    }

    private bool Current(AgentControl holder, string target) =>
        ReferenceEquals(resolver.Current, holder) && holder.Connected
        && string.Equals(holder.RunningTarget, target, StringComparison.Ordinal);

    private async Task<DnsHealthResult?> CheckLocalAsync(IPAddress? address, CancellationToken ct) =>
        address is null ? null : await DnsHealthProbe.CheckLocalAsync(address, ProbeTimeoutMs, ct, logger).ConfigureAwait(false);

    private async Task<DnsHealthResult?> CheckServiceAsync(IPAddress? address, CancellationToken ct) =>
        address is null ? null : await DnsHealthProbe.CheckServiceAsync(address, ProbeTimeoutMs, ct, logger).ConfigureAwait(false);

    private (string Adapters, string Loopback) AdapterDns(bool portInUse)
    {
        try
        {
            var interfaces = NetworkInterface.GetAllNetworkInterfaces()
                .Where(adapter => adapter.OperationalStatus == OperationalStatus.Up)
                .Take(16);
            var adapters = new List<string>();
            var loopback = portInUse ? new HashSet<IPAddress>(DnsProxy.V4Candidates) : new HashSet<IPAddress>();
            foreach (var adapter in interfaces)
            {
                try
                {
                    var info = adapter.GetIPProperties();
                    var servers = info.DnsAddresses.Take(8).ToArray();
                    loopback.UnionWith(servers.Where(IPAddress.IsLoopback));
                    adapters.Add($"{adapter.NetworkInterfaceType} #{info.GetIPv4Properties()?.Index}: [{string.Join(", ", servers.Select(server => server.ToString()))}]");
                }
                catch (NetworkInformationException ex)
                {
                    logger.LogDebug(ex, "DNS settings could not be read for an active adapter");
                }
            }

            var owners = loopback.Take(8)
                .SelectMany(address => DnsPortOwners.Find(new IPEndPoint(address, 53), ProtocolType.Udp, logger))
                .Distinct().Take(8).Select(owner => owner.Diagnostic).ToArray();
            return (adapters.Count == 0 ? "(none observed)" : string.Join("; ", adapters),
                owners.Length == 0 ? "(none observed)" : string.Join(", ", owners));
        }
        catch (NetworkInformationException ex)
        {
            logger.LogDebug(ex, "active adapter DNS settings could not be read");
            return ("(unavailable)", "(unavailable)");
        }
    }

    private async Task ReportAsync(DnsFailure? failure, CancellationToken ct)
    {
        if (control.SetDnsFailure(failure))
        {
            await broker.BroadcastIfChangedAsync(ct).ConfigureAwait(false);
        }
    }
}
