using System.IO;
using System.IO.Pipes;
using System.Security.AccessControl;
using System.Security.Principal;
using System.Text;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// The agent's line to a running tunnel. The tunnel runs in its own service process, so neither its caches nor a
/// rule change reach it in-process: state is read and changes are announced over this pipe.
/// </summary>
internal static class RuntimeSnapshotPipe
{
    public const string OpCancelStartup = "cancel-start";
    public const string OpXrayState = "xray-state";
    public const string OpGateway = "gateway";
    public const string OpPrepareHotspot = "prepare-hotspot";
    public const string OpProtection = "protection";
    public const string OpDnsListener = "dns-listener";
    public const string OpLogSettings = "log-settings";
    internal const string OpPeerTransports = "peer-transports";
    public const string OpVpnPeer = "vpn-peer";
    internal const string OpProtectCarrier = "protect-carrier";
    internal const string OpActivateCarrier = "activate-carrier";
    internal const string OpDemoteCarrier = "demote-carrier";
    internal const string OpCheckStandby = "check-standby";
    public const string OpGuardedVpnPeer = "guarded-vpn-peer";

    internal sealed record VpnPeer(string Id, string? Endpoint, string? PublicKey, IReadOnlyList<string> Addresses,
        IReadOnlyList<string> Dns, int RekeySeconds, bool Guarded, bool Split = false, bool RoutesReady = false)
    {
        public ulong StandbyAdapterLuid { get; init; }
        public bool ResolverReady { get; init; }
        public bool CanPromote { get; init; }
        public bool Stalled { get; init; }
        public bool ServiceProtected { get; init; }
    }

    internal sealed record CarrierDemotion(bool Supported, bool Completed)
    {
        internal static readonly CarrierDemotion Unsupported = new(false, false);
        internal static readonly CarrierDemotion Pending = new(true, false);
        internal static readonly CarrierDemotion Done = new(true, true);
    }

    private const int ConnectTimeoutMs = 1500;
    // More than one instance, so a caller never meets the gap between one connection closing and the next opening.
    private const int MaxInstances = 4;
    private const int Attempts = 2;
    private const int RetryDelayMs = 250;

    /// <summary>
    /// Announces that the routing rules changed and the cache must be re-decided.
    /// </summary>
    public const string OpRules = "rules";
    public const string OpPrepareRules = "prepare-rules";
    public const string OpKnownNames = "known-names";
    internal const string OpHandoff = "handoff-destinations";
    public const string OpOffer = "offer";

    /// <summary>
    /// Asks only for the live counts, without serialising every held destination.
    /// </summary>
    public const string OpCounts = "counts";

    /// <summary>
    /// Announces that the route lifetime changed and applies to what is already held.
    /// </summary>
    public const string OpTtl = "ttl";

    /// <summary>
    /// Asks what the tunnel carries right now, as one session report.
    /// </summary>
    public const string OpSessions = "sessions";

    /// <summary>
    /// Asks for the journal rows the process of the tunnel keeps in memory.
    /// </summary>
    public const string OpRecent = "recent";

    /// <summary>
    /// Asks the tunnel to measure one destination. Only the process holding the cache can put an address on a
    /// path and take it off again, so the whole run happens there.
    /// </summary>
    public const string OpProbe = "probe";

    /// <summary>
    /// The mark a probe request carries when its send leg uploads to the server of the config.
    /// </summary>
    public const string OwnUpload = "own";

    /// <summary>
    /// Announces that a tunnel standing alongside carries names of its own, so who owns what is read again.
    /// </summary>
    public const string OpLent = "lent";

    /// <summary>
    /// Announces that the tunnels standing alongside changed, so the leak protection is squared with them.
    /// </summary>
    public const string OpPeers = "peers";

    /// <summary>
    /// Asks the tunnel to look one name up and carry its addresses. Only the tunnel a rule names can put a
    /// prefix on its own path, so the lookup and the route both happen there.
    /// </summary>
    public const string OpCarry = "carry";

    /// <summary>
    /// Composes a carry request: the op and the name.
    /// </summary>
    public static string Carry(string name)
    {
        return string.Join('\t', OpCarry, name);
    }

    /// <summary>
    /// Composes a probe request: the op, the target, the path, the speed service and whether that service is
    /// the server of the config.
    /// </summary>
    public static string Probe(string target, string path, string uploadUrl, bool own)
    {
        return string.Join('\t', OpProbe, target, path, uploadUrl, own ? OwnUpload : string.Empty);
    }

    /// <summary>
    /// Pipe a tunnel's service process serves on.
    /// </summary>
    public static string Name(string tunnel)
    {
        return "ageo-runtime-" + TunnelDevice.NameOf(tunnel);
    }

    /// <summary>
    /// Serves one request per connection until cancelled.
    /// </summary>
    public static async Task ServeAsync(string tunnel, Func<string, CancellationToken, Task<string>> handler, ILogger logger, CancellationToken ct)
    {
        var path = Name(tunnel);
        var user = ReadUser() ?? throw new InvalidOperationException("The tunnel account has no user SID.");
        var security = new PipeSecurity();
        security.SetOwner(user);
        var access = new PipeAccessRule(user, PipeAccessRights.FullControl, AccessControlType.Allow);
        security.AddAccessRule(access);

        while (!ct.IsCancellationRequested)
        {
            var server = default(NamedPipeServerStream);
            try
            {
                server = NamedPipeServerStreamAcl.Create(
                    path, PipeDirection.InOut, MaxInstances, PipeTransmissionMode.Byte, PipeOptions.Asynchronous,
                    inBufferSize: 0, outBufferSize: 0, security);
                await server.WaitForConnectionAsync(ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                server?.Dispose();
                break;
            }
            catch (Exception ex)
            {
                server?.Dispose();
                logger.LogDebug(ex, "runtime pipe: listening on {Tunnel} failed", tunnel);
                await Task.Delay(RetryDelayMs, ct).ConfigureAwait(false);
                continue;
            }

            // Answer off the accept loop, so the next instance is listening before this one has replied.
            _ = Task.Run(() => AnswerAsync(server, tunnel, user, handler, logger, ct), CancellationToken.None);
        }
    }

    private static SecurityIdentifier? ReadUser()
    {
        using var identity = WindowsIdentity.GetCurrent();
        return identity.User;
    }

    private static bool IsServiceOperation(string operation) =>
        operation is OpKnownNames or OpHandoff or OpGateway or OpPrepareHotspot or OpLogSettings or OpGuardedVpnPeer or OpActivateCarrier or OpDemoteCarrier or OpCheckStandby or OpProtectCarrier or OpPeerTransports;

    private static async Task AnswerAsync(
        NamedPipeServerStream server,
        string tunnel,
        SecurityIdentifier user,
        Func<string, CancellationToken, Task<string>> handler,
        ILogger logger,
        CancellationToken ct)
    {
        try
        {
            using (server)
            {
                using var reader = new StreamReader(server, Encoding.UTF8, false, 1024, true);
                var op = (await reader.ReadLineAsync(ct).ConfigureAwait(false))?.Trim() ?? string.Empty;
                if (IsServiceOperation(op))
                {
                    var allowed = false;
                    server.RunAsClient(() =>
                    {
                        using var caller = WindowsIdentity.GetCurrent(true);
                        allowed = user == caller?.User;
                    });
                    if (!allowed)
                    {
                        return;
                    }
                }

                var reply = await handler(op, ct).ConfigureAwait(false);
                var payload = Encoding.UTF8.GetBytes(reply);
                await server.WriteAsync(payload, ct).ConfigureAwait(false);
                await server.FlushAsync(ct).ConfigureAwait(false);
                server.WaitForPipeDrain();
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            logger.LogDebug(ex, "runtime pipe: answering {Tunnel} failed", tunnel);
        }
    }

    /// <summary>
    /// Sends one request to a tunnel's service process; null when it serves none.
    /// </summary>
    public static string? Send(string tunnel, string op, ILogger logger)
    {
        for (var attempt = 1; attempt <= Attempts; attempt++)
        {
            try
            {
                var reply = Exchange(tunnel, op);
                if (reply.Length > 0)
                {
                    return reply;
                }

                logger.LogWarning("the running tunnel {Tunnel} returned nothing for '{Op}' (attempt {Attempt}); the app may show empty or stale routing data", tunnel, op, attempt);
            }
            catch (Exception ex) when (attempt < Attempts)
            {
                logger.LogDebug(ex, "'{Op}' did not reach the running tunnel {Tunnel}; retrying", op, tunnel);
            }
            catch (Exception ex)
            {
                logger.LogWarning(ex, "'{Op}' never reached the running tunnel {Tunnel}; the app shows what this process knows, which is not the live routing data", op, tunnel);
                return null;
            }
        }

        return null;
    }

    /// <summary>
    /// Cancels a tunnel's pending startup.
    /// </summary>
    public static async Task CancelStartupAsync(string tunnel, ILogger logger)
    {
        using var deadline = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
        try
        {
            using var client = new NamedPipeClientStream(".", Name(tunnel), PipeDirection.InOut, PipeOptions.Asynchronous);
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            await client.WriteAsync(Encoding.UTF8.GetBytes(OpCancelStartup + "\n"), deadline.Token).ConfigureAwait(false);
            await client.FlushAsync(deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException)
        {
            logger.LogDebug(ex, "startup cancellation did not reach {Tunnel}", tunnel);
        }
    }

    internal static Task<ProtectionSignal?> ReadProtectionAsync(
        string tunnel,
        ILogger logger,
        CancellationToken ct) =>
        ReadAsync<ProtectionSignal>(tunnel, OpProtection, logger, ct);

    internal static Task<PeerTransports?> ReadPeerTransportsAsync(
        string tunnel,
        ILogger logger,
        CancellationToken ct)
    {
        var name = TunnelPaths.ServiceName(tunnel);
        using var watch = new ServiceStatusWatch(name);
        var service = watch.Read();
        if (service?.RunningPid is not > 0)
        {
            return Task.FromResult<PeerTransports?>(null);
        }

        return ReadAsync<PeerTransports>(tunnel, OpPeerTransports, logger, ct, service.Value.RunningPid);
    }

    internal static async Task<VpnPeer?> ReadStandbyAsync(
        string tunnel,
        ILogger logger,
        CancellationToken ct)
    {
        var name = TunnelPaths.ServiceName(tunnel);
        using var watch = new ServiceStatusWatch(name);
        var pid = watch.Read()?.RunningPid ?? 0;
        if (pid == 0)
        {
            return null;
        }

        var peer = await ReadAsync<VpnPeer>(tunnel, OpVpnPeer, logger, ct, pid).ConfigureAwait(false);
        return watch.Read()?.RunningPid == pid ? peer : null;
    }

    internal static Task<string?> RefreshPeerAdaptersAsync(string tunnel, ILogger logger, CancellationToken ct) =>
        ReadAsync<string>(tunnel, OpPeers, logger, ct, parse: static reply => reply);

    internal static Task<string?> RefreshLogSettingsAsync(string tunnel, ILogger logger)
    {
        return ReadAsync<string>(tunnel, OpLogSettings, logger, CancellationToken.None);
    }

    public static Task<DnsListenerStatus?> ReadDnsListenerAsync(string tunnel, ILogger logger, CancellationToken ct) =>
        ReadAsync<DnsListenerStatus>(tunnel, OpDnsListener, logger, ct);

    internal static Task<VpnPeer?> ActivateCarrierAsync(
        string tunnel,
        uint pid,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAsync<VpnPeer>(tunnel, OpActivateCarrier, logger, ct, pid, timeoutMs: 10_000);
    }

    internal static Task<CarrierDemotion?> DemoteCarrierAsync(
        string tunnel,
        uint pid,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAsync<CarrierDemotion>(tunnel, OpDemoteCarrier, logger, ct, pid, timeoutMs: 15_000);
    }

    internal static Task<VpnPeer?> CheckStandbyAsync(
        string tunnel,
        uint pid,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAsync<VpnPeer>(tunnel, OpCheckStandby, logger, ct, pid, timeoutMs: 8_000);
    }

    internal static Task<VpnPeer?> ProtectCarrierAsync(
        string tunnel,
        uint pid,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAsync<VpnPeer>(tunnel, OpProtectCarrier, logger, ct, pid, timeoutMs: 15_000);
    }

    public static Task<VpnPeer?> ReadVpnPeerAsync(
        string tunnel,
        uint pid,
        bool requireGuard,
        ILogger logger,
        CancellationToken ct)
    {
        var operation = requireGuard ? OpGuardedVpnPeer : OpVpnPeer;
        return ReadAsync<VpnPeer>(tunnel, operation, logger, ct, pid, timeoutMs: 10_000);
    }

    internal static Task<string[]?> ReadHandoffAsync(
        string tunnel,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAsync<string[]>(tunnel, OpHandoff, logger, ct);
    }

    internal static Task<Fleet.KnownNames?> ReadKnownNamesAsync(string tunnel, ILogger logger, CancellationToken ct)
    {
        return ReadAsync<Fleet.KnownNames>(tunnel, OpKnownNames, logger, ct);
    }

    internal sealed record HotspotPreparation(bool RequiresGateway);

    internal static async Task<bool> PrepareHotspotAsync(
        string tunnel,
        ILogger logger,
        CancellationToken ct)
    {
        var result = await ReadAsync<HotspotPreparation>(tunnel, OpPrepareHotspot, logger, ct).ConfigureAwait(false);
        return result?.RequiresGateway ?? true;
    }

    internal static Task<GatewaySession?> ReadGatewayAsync(
        string tunnel,
        ILogger logger,
        CancellationToken ct)
    {
        return ReadAsync<GatewaySession>(tunnel, OpGateway, logger, ct);
    }

    internal static Task<string?> ReadXrayStateAsync(string name, uint pid, int timeoutMs, ILogger logger, CancellationToken ct)
    {
        return ReadAsync<string>(name, OpXrayState, logger, ct, pid, timeoutMs);
    }

    private static async Task<T?> ReadAsync<T>(
        string tunnel,
        string operation,
        ILogger logger,
        CancellationToken ct,
        uint? expectedPid = null,
        int timeoutMs = ConnectTimeoutMs,
        Func<string, T?>? parse = null) where T : class
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(timeoutMs);
        try
        {
            var path = Name(tunnel);
            using var client = new NamedPipeClientStream(
                ".", path, PipeDirection.InOut, PipeOptions.Asynchronous, TokenImpersonationLevel.Identification);
            await client.ConnectAsync(deadline.Token).ConfigureAwait(false);
            if (IsServiceOperation(operation))
            {
                var security = client.GetAccessControl();
                var owner = (SecurityIdentifier?)security.GetOwner(typeof(SecurityIdentifier));
                if (owner is null || owner != ReadUser())
                {
                    throw new UnauthorizedAccessException("The runtime pipe is not owned by the service account.");
                }
            }

            if (expectedPid is { } pid && !ServiceStatusWatch.OwnsPipe(client.SafePipeHandle, pid))
            {
                return null;
            }

            var payload = Encoding.UTF8.GetBytes(operation + "\n");
            await client.WriteAsync(payload, deadline.Token).ConfigureAwait(false);
            await client.FlushAsync(deadline.Token).ConfigureAwait(false);
            using var reader = new StreamReader(client, Encoding.UTF8);
            var reply = await reader.ReadToEndAsync(deadline.Token).ConfigureAwait(false);
            return parse is null ? System.Text.Json.JsonSerializer.Deserialize<T>(reply) : parse(reply);
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (ex is IOException or OperationCanceledException or UnauthorizedAccessException or System.Text.Json.JsonException)
        {
            logger.LogDebug(ex, "{Operation} could not be read for {Tunnel}", operation, tunnel);
            return null;
        }
    }

    // Raw bytes, no StreamWriter: the answer ends when the server closes its side, and a writer disposed after that
    // flushes into a broken pipe and throws over an answer already in hand.
    private static string Exchange(string tunnel, string op)
    {
        using var client = new NamedPipeClientStream(".", Name(tunnel), PipeDirection.InOut);
        client.Connect(ConnectTimeoutMs);
        client.Write(Encoding.UTF8.GetBytes(op + "\n"));
        client.Flush();

        using var answer = new MemoryStream();
        client.CopyTo(answer);
        return Encoding.UTF8.GetString(answer.GetBuffer(), 0, (int)answer.Length);
    }
}
