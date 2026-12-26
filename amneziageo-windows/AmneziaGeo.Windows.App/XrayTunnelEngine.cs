using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayTunnelEngine
{
    private static readonly TimeSpan _probeTimeout = TimeSpan.FromSeconds(4);
    private static readonly IPEndPoint _probeEndpoint = new(IPAddress.Parse("1.0.0.1"), 443);
    private readonly TaskCompletionSource _ready = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly XrayTunConfiguration _builder;
    private readonly XrayClientProfile _profile;
    private string? _configuration;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayTunnelEngine(string name, XrayClientProfile profile, XrayTunSettings settings)
    {
        _profile = profile;
        Settings = settings;
        _builder = new XrayTunConfiguration(name, settings);
    }

    public Uri Endpoint => _profile.Endpoint;
    public XrayTunSettings Settings { get; }
    public IReadOnlyList<string> Addresses => _builder.Addresses;
    public IReadOnlyList<string> DefaultRoutes => _builder.DefaultRoutes;
    public bool Ready => _ready.Task.IsCompletedSuccessfully;

    public Task WaitForPeerAsync(CancellationToken ct) => _ready.Task.WaitAsync(ct);

    public async Task PrepareAsync(
        IPAddress address,
        IReadOnlyList<string> routes,
        ILogger logger,
        CancellationToken ct)
    {
        var host = address.ToString();
        var outbound = _profile.Outbound(host);
        var configuration = _builder.Build(outbound, routes);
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
        var prefix = $"{_probeEndpoint.Address}/32";
        var probeRoute = routes.AddTunnelCidr(prefix, index.Value);
        if (!probeRoute)
        {
            throw new ConnectFailureException(ConnectFailureReason.TunnelSetupFailed, "The Xray adapter has no route for its connection check.");
        }

        try
        {
            for (var attempt = 0; attempt < 2; attempt++)
            {
                if (await ProbeAsync(local, index.Value, logger, ct).ConfigureAwait(false))
                {
                    return;
                }
            }

            throw new ConnectFailureException(ConnectFailureReason.NoHandshake, "The Xray tunnel did not pass its connection check.");
        }
        finally
        {
            routes.RemoveTunnelCidr(prefix, index.Value);
        }
    }

    private static async Task<bool> ProbeAsync(IPAddress local, uint index, ILogger logger, CancellationToken ct)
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
            await socket.ConnectAsync(_probeEndpoint, token).ConfigureAwait(false);
            using var stream = new NetworkStream(socket);
            using var tls = new SslStream(stream);
            var options = new SslClientAuthenticationOptions { TargetHost = "cloudflare-dns.com" };
            await tls.AuthenticateAsClientAsync(options, token).ConfigureAwait(false);
            return true;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested)
        {
            logger.LogDebug(ex, "Xray connection check failed");
            return false;
        }
    }
}
