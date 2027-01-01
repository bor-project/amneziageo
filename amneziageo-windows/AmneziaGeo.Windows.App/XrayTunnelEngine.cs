using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayTunnelEngine : IDisposable
{
    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(4);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly XrayLinkHealth _health = new();
    private readonly XrayTunConfiguration _builder;
    private readonly XrayClientProfile _profile;
    private readonly XrayTunOptions _options;
    private readonly XrayDnsRelay? _dns;
    private XrayTlsProbeRelay? _probeRelay;
    private string? _configuration;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayTunnelEngine(
        string name,
        XrayClientProfile profile,
        XrayTunSettings settings,
        XrayTunOptions? options = null)
    {
        _profile = profile;
        Settings = settings;
        _builder = new XrayTunConfiguration(name, settings);
        _options = options ?? XrayTunOptions.Default;
        if (_options.UsesCoreDns || profile.Json?.HasDns == true)
        {
            _dns = new XrayDnsRelay(_options.FakeDns == XrayFakeDnsMode.Client);
        }
    }

    public Uri Endpoint => _profile.Endpoint;
    public IReadOnlyList<Uri> Servers => _profile.Servers;
    public XrayTunSettings Settings { get; }

    internal static ushort? ProbePort(IPAddress address)
    {
        var ip = address.ToString();
        return XrayTlsProbe.Targets.Any(target => target.Address == ip) ? XrayTlsProbe.Port : null;
    }
    public IReadOnlyList<string> Addresses => _builder.Addresses;
    public IReadOnlyList<string> DefaultRoutes => _builder.DefaultRoutes;
    public bool Ready => _ready.Task.IsCompletedSuccessfully;
    internal string State => !Ready ? "starting" : _health.Stalled ? "stalled" : "ready";
    public NameUpstream? DnsResolver => _dns?.Upstream;
    public string? FakeDnsRange => _dns?.FakeRange;
    public IPAddress? DirectDns => _dns?.DirectAddress;
    public NameUpstream? DirectDnsResolver => _dns?.DirectUpstream;

    public Task WaitForPeerAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);

    public async Task PrepareAsync(
        IReadOnlyDictionary<Uri, string> servers,
        IReadOnlyList<string> routes,
        IReadOnlyList<string> resolvers,
        RouteManager routeManager,
        ILogger logger,
        CancellationToken ct)
    {
        var dns = _dns is null ? null : await _dns.CreateInputAsync(_options, resolvers, routeManager, ct).ConfigureAwait(false);
        var relay = _probeRelay ??= new XrayTlsProbeRelay();
        var configuration = _builder.Build(_profile, servers, routes, _options, dns, relay.Ports);
        await XrayProcess.ValidateAsync(configuration, logger, ct).ConfigureAwait(false);
        _configuration = configuration;
    }

    public async Task RunAsync(
        string name,
        RouteManager routes,
        Func<CancellationToken, Task<uint?>> waitForAdapter,
        Func<CancellationToken, Task> waitForAddresses,
        ILogger logger,
        CancellationToken ct)
    {
        var configuration = _configuration ?? throw new InvalidOperationException("Xray configuration has not been prepared.");
        _dns?.ReleasePort();
        _probeRelay?.ReleasePorts();
        await using var core = await XrayProcess.StartAsync(configuration, logger, ct).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        var verify = WatchPathAsync(routes, waitForAdapter, waitForAddresses, logger, token);
        try
        {
            var first = await Task.WhenAny(verify, core.Exited).ConfigureAwait(false);
            if (first == verify)
            {
                await verify.ConfigureAwait(false);
            }

            var reason = Ready ? ConnectFailureReason.EngineStopped : ConnectFailureReason.EngineStartFailed;
            throw new ConnectFailureException(reason, $"Xray exited with code {core.ExitCode}.");
        }
        finally
        {
            lifetime.Cancel();
            try
            {
                await verify.ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                logger.LogDebug(ex, "{Name}: Xray path verification ended", name);
            }
        }
    }

    public void Dispose()
    {
        _probeRelay?.Dispose();
        _dns?.Dispose();
    }

    private async Task WatchPathAsync(
        RouteManager routes,
        Func<CancellationToken, Task<uint?>> waitForAdapter,
        Func<CancellationToken, Task> waitForAddresses,
        ILogger logger,
        CancellationToken ct)
    {
        var index = await waitForAdapter(ct).ConfigureAwait(false);
        if (index is null)
        {
            throw new ConnectFailureException(ConnectFailureReason.AdapterStartFailed, "The Xray adapter did not appear.");
        }

        await waitForAddresses(ct).ConfigureAwait(false);
        var source = Addresses[0].Split('/')[0];
        var local = IPAddress.Parse(source);
        var adapter = index.Value;
        await ConfirmRoutesAsync(
            address => routes.AcquireProbeRoute(address, adapter),
            target => ProbeAsync(local, adapter, target, logger, ct),
            ct).ConfigureAwait(false);
        _ready.TrySetResult();
        await _health.MonitorAsync(CheckAsync, CheckRelayAsync, logger, ct).ConfigureAwait(false);

        Task<bool> CheckRelayAsync(CancellationToken token)
        {
            return _probeRelay?.CheckAsync(logger, token) ?? Task.FromResult(false);
        }

        Task<bool?> CheckAsync(CancellationToken token) =>
            TryRoutesAsync(
                address => (RouteManager.ReachesOn(adapter, address), null),
                target => ProbeAsync(local, adapter, target, logger, token),
                token);
    }

    internal async Task<bool> CheckStandbyAsync(
        string name,
        RouteManager routes,
        ILogger logger,
        CancellationToken ct)
    {
        if (!Ready || routes.FindTunnelIndex(name) is not { } adapter)
        {
            return false;
        }

        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var budget = TimeSpan.FromSeconds(6);
        limit.CancelAfter(budget);
        var token = limit.Token;
        var source = Addresses[0].Split('/')[0];
        var local = IPAddress.Parse(source);
        try
        {
            var result = await TryRoutesAsync(
                address => routes.AcquireProbeRoute(address, adapter),
                target => ProbeAsync(local, adapter, target, logger, token),
                token).ConfigureAwait(false);
            return result == true;
        }
        catch (OperationCanceledException ex) when (limit.IsCancellationRequested && !ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "{Name}: the standby Xray path did not answer", name);
            return false;
        }
    }

    internal static async Task ConfirmRoutesAsync(
        Func<IPAddress, (bool Available, Action? Release)> acquire,
        Func<XrayTlsProbe, Task<bool>> probe,
        CancellationToken ct)
    {
        var result = await TryRoutesAsync(acquire, probe, ct).ConfigureAwait(false);
        if (!result.HasValue)
        {
            throw new ConnectFailureException(ConnectFailureReason.TunnelSetupFailed, "The Xray adapter has no route for its connection check.");
        }

        if (!result.Value)
        {
            throw new ConnectFailureException(ConnectFailureReason.NoHandshake, "The Xray tunnel did not pass its connection check.");
        }
    }

    internal static async Task<bool?> TryRoutesAsync(
        Func<IPAddress, (bool Available, Action? Release)> acquire,
        Func<XrayTlsProbe, Task<bool>> probe,
        CancellationToken ct)
    {
        var attempted = false;
        foreach (var target in XrayTlsProbe.Targets)
        {
            ct.ThrowIfCancellationRequested();
            var address = IPAddress.Parse(target.Address);
            var route = acquire(address);
            if (!route.Available)
            {
                continue;
            }

            try
            {
                attempted = true;
                if (await probe(target).ConfigureAwait(false))
                {
                    return true;
                }
            }
            finally
            {
                route.Release?.Invoke();
            }
        }

        return attempted ? false : null;
    }

    private static Task<bool> ProbeAsync(
        IPAddress local,
        uint index,
        XrayTlsProbe target,
        ILogger logger,
        CancellationToken ct)
    {
        var endpoint = target.Endpoint();
        return ProbeTlsAsync(endpoint, target.ServerName, logger, ct, local, index);
    }

    internal static async Task<bool> ProbeTlsAsync(
        IPEndPoint endpoint,
        string serverName,
        ILogger logger,
        CancellationToken ct,
        IPAddress? local = null,
        uint index = 0)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_probeTimeout);
        var token = limit.Token;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            if (local is not null)
            {
                UnicastInterface.Pin(socket, index);
                var source = new IPEndPoint(local, 0);
                socket.Bind(source);
            }

            await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket);
            using var tls = new SslStream(stream);
            var options = new SslClientAuthenticationOptions { TargetHost = serverName };
            await tls.AuthenticateAsClientAsync(options, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Xray connection check failed on {Endpoint} through adapter {Index}", endpoint, index);
            return false;
        }
    }
}
