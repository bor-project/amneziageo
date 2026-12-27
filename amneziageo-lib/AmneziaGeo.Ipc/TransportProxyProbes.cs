using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Security.Authentication;
using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// Checks the authenticated front independently of a WireGuard peer.
/// </summary>
public static class TransportProxyProbes
{
    internal static bool TransientStatus(int status) => status is 408 or 429 or 500 or 502 or 503 or 504;

    /// <summary>
    /// Classifies a transport proxy refusal.
    /// </summary>
    public static ConnectFailureReason FailureReason(string code) => code is "bad-proxy" or "bad-proxy-target" or "bad-proxy-targets"
        or "bad-endpoint" or "unknown-config" or "proxy-catalog-invalid" or "proxy-missing" or "proxy-legacy-target"
        or "proxy-platform-unsupported" or "proxy-auth" or "proxy-auth-failed" or "proxy-tls" or "proxy-bad-answer"
        or "proxy-target-denied" or "proxy-version-unconfirmed" or "proxy-datagram-limit" or "proxy-rejected"
        or "xhttp-runtime-version" or "xhttp-runtime-missing"
        ? ConnectFailureReason.TransportRejected : ConnectFailureReason.UnderlayUnreachable;

    /// <summary>
    /// Checks the selected UDP destination at the authenticated front.
    /// </summary>
    public static async Task<TransportProxyProbeResult> CheckTargetAsync(ResolvedTransportProxy selected, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress?>>? resolve = null, Func<Socket, bool>? bypass = null,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect = null)
    {
        if (!selected.Record.Legacy && !OfferedProxyCatalog.Valid(selected.Record.Proxy))
        {
            return Failed("bad-proxy");
        }

        if (selected.Record.Legacy || selected.Record.Proxy.Transport == "quic")
        {
            return Unsupported();
        }

        if (ProxyTargetRules.NormalizeHost(selected.TargetHost) is not { } host || selected.TargetPort is < 1 or > 65535)
        {
            return selected.Record.Proxy.Targets?.Restricted == true ? Failed("bad-proxy-target") : Unsupported();
        }

        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            var nonce = Guid.NewGuid().ToString("N");
            var target = new ProxyDestination(host, selected.TargetPort);
            var response = await XHttpProbeClient.SendAsync(selected.Record.Proxy, nonce,
                connect ?? ((endpoint, token) => ConnectAsync(endpoint, resolve, bypass, token)), deadline.Token, target).ConfigureAwait(false);
            if (response.StatusCode == 404)
            {
                return Unsupported();
            }

            if (TransientStatus(response.StatusCode))
            {
                return Failed("proxy-unavailable", new("probe", "http-status", response.StatusCode));
            }

            if (response.StatusCode is 401 or 403 && response.Body.Length == 0)
            {
                return Failed("proxy-auth", new("probe", "http-status", response.StatusCode));
            }

            using var document = JsonDocument.Parse(response.Body);
            var root = document.RootElement;
            if (response.StatusCode != 200)
            {
                var error = root.TryGetProperty("error", out var code) && code.ValueKind == JsonValueKind.String ? code.GetString() : null;
                return Failed(response.StatusCode == 403 && error == "proxy-target-denied" ? error
                    : response.StatusCode == 400 && error == "bad-proxy-target" ? error
                    : response.StatusCode is 401 or 403 ? "proxy-auth" : "proxy-unavailable", new("probe", "http-status", response.StatusCode));
            }

            if (root.ValueKind != JsonValueKind.Object || !root.TryGetProperty("nonce", out var echoed) || echoed.ValueKind != JsonValueKind.String || echoed.GetString() != nonce
                || !root.TryGetProperty("transport", out var transport) || transport.ValueKind != JsonValueKind.String || !SameTransport(transport.GetString(), selected.Record.Proxy)
                || !root.TryGetProperty("running", out var running) || running.ValueKind != JsonValueKind.True)
            {
                return ProbeMismatch(root, nonce, selected.Record.Proxy);
            }

            if (!root.TryGetProperty("target", out var answer) || !root.TryGetProperty("allowed", out var allowed))
            {
                return Unsupported();
            }

            return allowed.ValueKind == JsonValueKind.True && answer.ValueKind == JsonValueKind.Object
                && answer.TryGetProperty("host", out var echoedHost) && echoedHost.ValueKind == JsonValueKind.String
                && ProxyTargetRules.NormalizeHost(echoedHost.GetString()) == host
                && answer.TryGetProperty("port", out var echoedPort) && echoedPort.TryGetInt32(out var port) && port == target.Port
                ? new TransportProxyProbeResult(TransportProxyAvailability.Available, ProtocolVersion: ProxyTransportModes.IsHttp(selected.Record.Proxy) ? 2 : 0) : Failed("proxy-bad-answer", new("probe", "target"));
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or SocketException
            or AuthenticationException or OperationCanceledException or JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return ExceptionResult(ex);
        }
    }

    /// <summary>
    /// Rejects a destination refused by the front.
    /// </summary>
    public static async Task EnsureTargetAsync(ResolvedTransportProxy selected, IPAddress address, CancellationToken ct,
        Func<Socket, bool>? bypass = null)
    {
        var result = await CheckTargetAsync(selected, ct, (_, _) => Task.FromResult<IPAddress?>(address), bypass).ConfigureAwait(false);
        if (result.Availability == TransportProxyAvailability.Unavailable)
        {
            throw new TransportProxyFault(result.Fault, result.Diagnostic);
        }

        if (ProxyTransportModes.Unconfirmed(selected.Record.Proxy) && result.Availability != TransportProxyAvailability.Available)
        {
            throw new TransportProxyFault("proxy-version-unconfirmed");
        }
    }

    /// <summary>
    /// Checks the selected transport protocol and authorization.
    /// </summary>
    public static async Task<TransportProxyProbeResult> CheckAsync(CatalogTransportProxy record, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress?>>? resolve = null, Func<Socket, bool>? bypass = null,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect = null, string? legacyConfig = null, ProxyDestination? target = null,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>>? resolveAddresses = null)
    {
        if (resolveAddresses is null && (resolve is not null || connect is not null)
            || !record.Legacy && !OfferedProxyCatalog.Valid(record.Proxy))
        {
            return await CheckAddressAsync(record, ct, resolve, bypass, connect, legacyConfig, target, 10).ConfigureAwait(false);
        }

        var addresses = await ResolveAddressesAsync(record.Proxy.Host, resolveAddresses, ct).ConfigureAwait(false);
        var candidates = addresses.OrderBy(address => address.AddressFamily == AddressFamily.InterNetwork ? 0 : 1)
            .DistinctBy(address => address.AddressFamily).ToArray();
        var result = Failed("proxy-no-address");
        for (var index = 0; index < candidates.Length; index++)
        {
            var address = candidates[index];
            var budget = index + 1 < candidates.Length ? 4 : 10;
            result = await CheckAddressAsync(record, ct, (_, _) => Task.FromResult<IPAddress?>(address), bypass,
                connect is null ? null : (endpoint, token) => connect(new DnsEndPoint(address.ToString(), endpoint.Port, address.AddressFamily), token),
                legacyConfig, target, budget).ConfigureAwait(false);
            if (result.Fault is not ("proxy-no-answer" or "proxy-unavailable"))
            {
                return result;
            }
        }

        return result;
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveAddressesAsync(string host,
        Func<string, CancellationToken, Task<IReadOnlyList<IPAddress>>>? resolve, CancellationToken ct)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(10));
        try
        {
            return resolve is null
                ? await Dns.GetHostAddressesAsync(host, deadline.Token).ConfigureAwait(false)
                : await resolve(host, deadline.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is IOException or SocketException or OperationCanceledException or ArgumentException)
        {
            return [];
        }
    }

    private static async Task<TransportProxyProbeResult> CheckAddressAsync(CatalogTransportProxy record, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress?>>? resolve, Func<Socket, bool>? bypass,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect, string? legacyConfig, ProxyDestination? target, int seconds)
    {
        using var deadline = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadline.CancelAfter(TimeSpan.FromSeconds(seconds));
        try
        {
            var proxy = record.Proxy;
            if (!record.Legacy && !OfferedProxyCatalog.Valid(proxy))
            {
                return Failed("bad-proxy");
            }
            if (!record.Legacy && target is not null)
            {
                if (ProxyTransportModes.IsHttp(proxy))
                {
                    var connector = connect ?? ((endpoint, token) => ConnectAsync(endpoint, resolve, bypass, token));
                    return await CheckHttpDestinationAsync(proxy, target, connector, deadline.Token).ConfigureAwait(false);
                }

                if (proxy.Transport == "websocket")
                {
                    var selected = new ResolvedTransportProxy(record, "", target.Host, target.Port);
                    var permission = await CheckTargetAsync(selected, deadline.Token, resolve, bypass, connect).ConfigureAwait(false);
                    if (permission.Availability == TransportProxyAvailability.Unavailable)
                    {
                        return permission;
                    }
                }
            }

            if (proxy.Transport == "websocket")
            {
                if (!record.Legacy && target is null)
                {
                    var frontResult = await CheckOptionalHttpFrontAsync(proxy, deadline.Token, resolve, bypass, connect).ConfigureAwait(false);
                    if (frontResult.Availability != TransportProxyAvailability.Unknown)
                    {
                        return frontResult;
                    }
                }

                if (record.LegacyOffered && legacyConfig is null)
                {
                    return new TransportProxyProbeResult(TransportProxyAvailability.Unknown, "proxy-probe-unsupported");
                }

                var address = resolve is null
                    ? (await Dns.GetHostAddressesAsync(proxy.Host, deadline.Token).ConfigureAwait(false)).FirstOrDefault()
                    : await resolve(proxy.Host, deadline.Token).ConfigureAwait(false);
                if (address is null)
                {
                    return Failed("proxy-no-address");
                }

                var destination = target ?? proxy.Targets?.Destinations.FirstOrDefault(one => one.Port is > 0 and <= 65535);
                var targetPort = record.Legacy ? record.LegacyPort : destination?.Port ?? 9;
                var front = WsEndpoint.From(new ResolvedTransportProxy(record, "", record.Legacy ? "127.0.0.1" : destination?.Host ?? "127.0.0.1", targetPort));
                var (outcome, detail) = await WsCarrier.ProbeAsync(front, address, targetPort,
                    record.LegacyOffered ? ServiceToken.HeaderOf(legacyConfig) : null, bypass, deadline.Token).ConfigureAwait(false);
                if (!record.Legacy && outcome == WsFrontOutcome.Refused)
                {
                    var fault = WsCarrier.RefusalFault(detail);
                    return fault == "proxy-rejected" && destination is null ? Unsupported() : Failed(fault);
                }

                if (outcome == WsFrontOutcome.AccessDenied)
                {
                    return Failed("proxy-no-answer", new("connect", "access-denied"));
                }

                return outcome == WsFrontOutcome.Ok ? new TransportProxyProbeResult(TransportProxyAvailability.Available)
                    : Failed(outcome switch
                    {
                        WsFrontOutcome.Tls => "proxy-tls", WsFrontOutcome.NoAddress => "proxy-no-address",
                        WsFrontOutcome.Refused => WsCarrier.RefusalFault(detail), _ => "proxy-no-answer",
                    });
            }

            if (proxy.Transport == "quic")
            {
                var address = resolve is null
                    ? (await Dns.GetHostAddressesAsync(proxy.Host, deadline.Token).ConfigureAwait(false)).FirstOrDefault()
                    : await resolve(proxy.Host, deadline.Token).ConfigureAwait(false);
                if (address is null)
                {
                    return Failed("proxy-no-address");
                }

                if (OperatingSystem.IsLinux() || OperatingSystem.IsWindows())
                {
                    return await DatagramProxyTransport.ProbeQuicAsync(proxy, address, deadline.Token, target).ConfigureAwait(false);
                }

                return Unsupported();
            }

            if (!ProxyTransportModes.IsHttp(proxy))
            {
                return new TransportProxyProbeResult(TransportProxyAvailability.Unknown, "proxy-probe-unsupported");
            }

            return await CheckHttpFrontAsync(proxy, deadline.Token, resolve, bypass, connect).ConfigureAwait(false);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or SocketException
            or AuthenticationException or OperationCanceledException or JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return ExceptionResult(ex);
        }
    }

    private static async Task<TransportProxyProbeResult> CheckHttpDestinationAsync(
        OfferedProxy proxy,
        ProxyDestination target,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>> connect,
        CancellationToken ct)
    {
        if (ProxyTargetRules.NormalizeHost(target.Host) is not { } host || target.Port is < 1 or > 65535)
        {
            return Failed("bad-proxy-target");
        }

        using var connection = new HttpGetConnection(proxy, connect);
        await connection.AuthenticateAsync(ct).ConfigureAwait(false);
        var session = Guid.NewGuid().ToString("N");
        var query = new Dictionary<string, string>
        {
            ["op"] = "open",
            ["s"] = session,
            ["host"] = host,
            ["port"] = target.Port.ToString(CultureInfo.InvariantCulture),
        };
        var closeSession = true;
        try
        {
            var reply = await connection.SendAsync(connection.BasePath, query, [], "open", ct).ConfigureAwait(false);
            closeSession = reply.Status == 200;
            if (!closeSession || reply.Fault.Length != 0)
            {
                var fault = reply.Status switch
                {
                    401 => "proxy-auth",
                    403 => "proxy-target-denied",
                    _ when TransientStatus(reply.Status) => "proxy-unavailable",
                    _ => "proxy-bad-answer",
                };
                var diagnostic = new TransportProxyDiagnostic("connect", "http-status", reply.Status);
                return Failed(fault, diagnostic);
            }
        }
        finally
        {
            if (closeSession)
            {
                await CloseHttpCheckAsync(connection, session).ConfigureAwait(false);
            }
        }

        ct.ThrowIfCancellationRequested();
        return new TransportProxyProbeResult(TransportProxyAvailability.Available, ProtocolVersion: 2);
    }

    private static async Task CloseHttpCheckAsync(HttpGetConnection connection, string session)
    {
        using var cleanup = new CancellationTokenSource(TimeSpan.FromSeconds(2));
        var close = new Dictionary<string, string> { ["op"] = "close", ["s"] = session };
        try
        {
            await connection.SendAsync(connection.BasePath, close, [], "close", cleanup.Token).ConfigureAwait(false);
        }
        catch (Exception ex) when (ex is HttpRequestException or IOException or TransportProxyFault or OperationCanceledException)
        {
            System.Diagnostics.Trace.TraceWarning("HTTP proxy check did not close its session: {0}", ex);
        }
    }

    private static bool TlsFailure(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is AuthenticationException)
            {
                return true;
            }
        }

        return false;
    }

    private static bool SameTransport(string? actual, OfferedProxy expected) => actual == expected.Transport
        || ProxyTransportModes.IsHttp(expected) && actual is "http" or "xhttp";

    private static async Task<TransportProxyProbeResult> CheckOptionalHttpFrontAsync(OfferedProxy proxy, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress?>>? resolve, Func<Socket, bool>? bypass,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(TimeSpan.FromSeconds(2));
        try
        {
            return await CheckHttpFrontAsync(proxy, budget.Token, resolve, bypass, connect).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            return Unsupported();
        }
    }

    private static async Task<TransportProxyProbeResult> CheckHttpFrontAsync(OfferedProxy proxy, CancellationToken ct,
        Func<string, CancellationToken, Task<IPAddress?>>? resolve, Func<Socket, bool>? bypass,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>>? connect)
    {
        try
        {
            var nonce = Guid.NewGuid().ToString("N");
            var response = await XHttpProbeClient.SendAsync(proxy, nonce,
                connect ?? ((endpoint, token) => ConnectAsync(endpoint, resolve, bypass, token)), ct).ConfigureAwait(false);
            if (response.StatusCode == 404)
            {
                return new TransportProxyProbeResult(TransportProxyAvailability.Unknown, "proxy-probe-unsupported");
            }

            if (response.StatusCode != 200)
            {
                return Failed(response.StatusCode is 401 or 403 ? "proxy-auth" : "proxy-unavailable", new("probe", "http-status", response.StatusCode));
            }

            using var result = JsonDocument.Parse(response.Body);
            return result.RootElement.ValueKind == JsonValueKind.Object && result.RootElement.TryGetProperty("nonce", out var echoed) && echoed.ValueKind == JsonValueKind.String && echoed.GetString() == nonce
                && result.RootElement.TryGetProperty("transport", out var transport) && transport.ValueKind == JsonValueKind.String && SameTransport(transport.GetString(), proxy)
                && result.RootElement.TryGetProperty("running", out var running) && running.ValueKind == JsonValueKind.True
                ? new TransportProxyProbeResult(TransportProxyAvailability.Available, ProtocolVersion: ProxyTransportModes.IsHttp(proxy) ? 2 : 0) : ProbeMismatch(result.RootElement, nonce, proxy);
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is HttpRequestException or IOException or InvalidDataException or SocketException
            or AuthenticationException or OperationCanceledException or JsonException or FormatException or InvalidOperationException or ArgumentException)
        {
            return ExceptionResult(ex);
        }
    }

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint,
        Func<string, CancellationToken, Task<IPAddress?>>? resolve, Func<Socket, bool>? bypass, CancellationToken ct)
    {
        var address = resolve is null
            ? (await Dns.GetHostAddressesAsync(endpoint.Host, ct).ConfigureAwait(false)).FirstOrDefault()
            : await resolve(endpoint.Host, ct).ConfigureAwait(false);
        if (address is null)
        {
            throw new SocketException((int)SocketError.HostNotFound);
        }

        var socket = new Socket(address.AddressFamily, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            if (bypass?.Invoke(socket) == false)
            {
                throw new SocketException((int)SocketError.AccessDenied);
            }

            await socket.ConnectAsync(new IPEndPoint(address, endpoint.Port), ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static TransportProxyProbeResult Failed(string fault, TransportProxyDiagnostic? diagnostic = null) =>
        new(TransportProxyAvailability.Unavailable, fault, Diagnostic: diagnostic);

    private static TransportProxyProbeResult ProbeMismatch(JsonElement root, string nonce, OfferedProxy proxy) =>
        Failed("proxy-bad-answer", new("probe", root.ValueKind != JsonValueKind.Object ? "invalid-json"
            : !root.TryGetProperty("nonce", out var echoed) || echoed.ValueKind != JsonValueKind.String || echoed.GetString() != nonce ? "nonce"
            : !root.TryGetProperty("transport", out var transport) || transport.ValueKind != JsonValueKind.String || !SameTransport(transport.GetString(), proxy) ? "transport"
            : "not-running"));

    private static TransportProxyProbeResult ExceptionResult(Exception error)
    {
        for (var current = error; current is not null; current = current.InnerException)
        {
            if (current is TransportProxyFault fault)
            {
                return Failed(fault.Code, fault.Diagnostic);
            }

            if (current is SocketException socket)
            {
                var reason = socket.SocketErrorCode is SocketError.HostNotFound or SocketError.NoData or SocketError.TryAgain ? "dns"
                    : socket.SocketErrorCode switch
                    {
                        SocketError.ConnectionRefused => "connection-refused",
                        SocketError.AccessDenied => "access-denied",
                        _ => "network"
                    };
                return Failed("proxy-no-answer", new("connect", reason));
            }
        }

        return TlsFailure(error) ? Failed("proxy-tls", new("tls", "handshake"))
            : error is OperationCanceledException ? Failed("proxy-no-answer", new("connect", "timeout"))
            : error is InvalidDataException or JsonException ? Failed("proxy-bad-answer", new("probe", "invalid-json"))
            : Failed("proxy-no-answer");
    }

    private static TransportProxyProbeResult Unsupported() => new(TransportProxyAvailability.Unknown, "proxy-probe-unsupported");
}
