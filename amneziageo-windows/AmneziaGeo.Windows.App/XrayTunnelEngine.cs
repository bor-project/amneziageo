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
    private static readonly IPAddress _primaryProbe = IPAddress.Parse("1.0.0.1");
    private static readonly IPAddress _fallbackProbe = IPAddress.Parse("1.1.1.1");
    private static readonly IPEndPoint[] _probeEndpoints = [new(_primaryProbe, 443), new(_fallbackProbe, 443)];
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly XrayTunConfiguration _builder;
    private readonly XrayClientProfile _profile;
    private readonly XrayTunOptions _options;
    private readonly XrayDnsRelay? _dns;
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
        foreach (var endpoint in _probeEndpoints)
        {
            if (endpoint.Address.Equals(address))
            {
                return (ushort)endpoint.Port;
            }
        }

        return null;
    }
    public IReadOnlyList<string> Addresses => _builder.Addresses;
    public IReadOnlyList<string> DefaultRoutes => _builder.DefaultRoutes;
    public bool Ready => _ready.Task.IsCompletedSuccessfully;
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
        var configuration = _builder.Build(_profile, servers, routes, _options, dns);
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
        await using var core = await XrayProcess.StartAsync(configuration, logger, ct).ConfigureAwait(false);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var token = lifetime.Token;
        var verify = ConfirmAsync(name, routes, waitForAdapter, waitForAddresses, logger, token);
        try
        {
            var first = await Task.WhenAny(verify, core.Exited).ConfigureAwait(false);
            if (first == verify)
            {
                await verify.ConfigureAwait(false);
                _ready.TrySetResult();
                await core.Exited.WaitAsync(ct).ConfigureAwait(false);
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
                logger.LogDebug(ex, "{Name}: Xray startup verification ended", name);
            }
        }
    }

    public void Dispose() => _dns?.Dispose();

    private async Task ConfirmAsync(
        string name,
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
            endpoint => ProbeAsync(local, adapter, endpoint, logger, ct),
            ct).ConfigureAwait(false);
    }

    internal static async Task ConfirmRoutesAsync(
        Func<IPAddress, (bool Available, Action? Release)> acquire,
        Func<IPEndPoint, Task<bool>> probe,
        CancellationToken ct)
    {
        var attempted = false;
        foreach (var endpoint in _probeEndpoints)
        {
            ct.ThrowIfCancellationRequested();
            var route = acquire(endpoint.Address);
            if (!route.Available)
            {
                continue;
            }

            try
            {
                attempted = true;
                if (await probe(endpoint).ConfigureAwait(false))
                {
                    return;
                }
            }
            finally
            {
                route.Release?.Invoke();
            }
        }

        if (!attempted)
        {
            throw new ConnectFailureException(ConnectFailureReason.TunnelSetupFailed, "The Xray adapter has no route for its connection check.");
        }

        throw new ConnectFailureException(ConnectFailureReason.NoHandshake, "The Xray tunnel did not pass its connection check.");
    }

    private static async Task<bool> ProbeAsync(
        IPAddress local,
        uint index,
        IPEndPoint endpoint,
        ILogger logger,
        CancellationToken ct)
    {
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(_probeTimeout);
        var token = limit.Token;
        try
        {
            using var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp);
            UnicastInterface.Pin(socket, index);
            var source = new IPEndPoint(local, 0);
            socket.Bind(source);
            await socket.ConnectAsync(endpoint, token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket);
            using var tls = new SslStream(stream);
            var options = new SslClientAuthenticationOptions { TargetHost = "cloudflare-dns.com" };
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
