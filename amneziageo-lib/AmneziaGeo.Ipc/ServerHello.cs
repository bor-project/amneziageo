using System.Globalization;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography.X509Certificates;
using System.Security.Authentication;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

/// <summary>
/// What the services of a server answered the hello.
/// </summary>
/// <param name="Offer">The offer of a server of ours, null when none answered.</param>
/// <param name="Heard">Whether the services told what the server is: they answered, or their port refused the
/// connection; a timeout, a name or TLS that failed and an error of the server tell nothing.</param>
public sealed record HelloReply(ServerOffer? Offer, bool Heard, string Fault = "")
{
    public XrayVerifiedAnswer? SignedAnswer { get; init; }
}

/// <summary>
/// Asks the services of a server what it offers the client holding a config.
/// </summary>
public static class ServerHello
{
    /// <summary>
    /// The path the hello sits at.
    /// </summary>
    public const string Path = "/api/hello";

    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(3);

    /// <summary>
    /// Asks the services of a config what they offer it; a clock the server holds too far off is taken from its
    /// answer and the hello is asked once more.
    /// </summary>
    public static Task<HelloReply> AskAsync(ServiceTarget point, CancellationToken ct) => AskAsync(point, null, ct);

    /// <summary>
    /// Asks the services of a config what they offer it, over connections opened the way given.
    /// </summary>
    public static Task<HelloReply> AskAsync(
        ServiceTarget point,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect,
        CancellationToken ct) =>
        AskAsync(point, connect, _timeout, ct);

    /// <summary>
    /// Asks the services of a config what they offer it, over connections opened the way given, each step waited
    /// for as long as given.
    /// </summary>
    public static Task<HelloReply> AskAsync(
        ServiceTarget point,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect,
        TimeSpan timeout,
        CancellationToken ct) => AskAsync(point, connect, timeout, null, ct);

    /// <summary>
    /// Запрашивает параметры соединения у выбранного VPN-узла.
    /// </summary>
    public static async Task<JsonElement?> AskVpnAsync(
        ServiceTarget point,
        JsonElement claim,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect,
        CancellationToken ct,
        TimeSpan? timeout = null)
    {
        ArgumentNullException.ThrowIfNull(point);
        if (point.InsideTunnel || point.Origin.Length > 0 || claim.ValueKind != JsonValueKind.Object)
        {
            return null;
        }

        var wait = timeout ?? _timeout;
        var reply = await AskAsync(point, connect, wait, claim, ct).ConfigureAwait(false);
        return reply.Offer is { Ours: true, Features.Count: 1 } offer ? offer.Arguments("vpnTransport") : null;
    }

    private static async Task<HelloReply> AskAsync(ServiceTarget point,
        Func<SocketsHttpConnectionContext, CancellationToken, ValueTask<Stream>>? connect,
        TimeSpan timeout, JsonElement? claim, CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(point);

        if (!Curve25519.IsKey(point.PrivateKey) || !Curve25519.IsKey(point.ServerKey))
        {
            return new HelloReply(null, false, "hello-auth");
        }

        var origin = new Uri(Origin(point));
        if (origin.Scheme != "https" && !(point.InsideTunnel && origin.Scheme == "http")
            || origin.UserInfo.Length > 0 || origin.Query.Length > 0 || origin.Fragment.Length > 0)
        {
            throw new TransportProxyFault("proxy-service-unavailable");
        }

        var tlsOptions = ProxyTls.Options(point.TlsName.Length > 0 ? point.TlsName : origin.IdnHost, point.TlsPin);
        var address = new UriBuilder("http", origin.IdnHost, origin.Port, Path).Uri;
        using var handler = new SocketsHttpHandler
        {
            ConnectTimeout = timeout, UseProxy = false, AllowAutoRedirect = false,
            ConnectCallback = async (context, token) =>
            {
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(token, ct);
                var connection = connect is null
                    ? await ConnectAsync(context.DnsEndPoint, pending.Token).ConfigureAwait(false)
                    : await connect(context, pending.Token).ConfigureAwait(false);
                if (origin.Scheme == "http")
                {
                    return connection;
                }

                var tls = new SslStream(connection, leaveInnerStreamOpen: false);
                try
                {
                    await tls.AuthenticateAsClientAsync(tlsOptions, pending.Token).ConfigureAwait(false);
                    return tls;
                }
                catch
                {
                    await tls.DisposeAsync().ConfigureAwait(false);
                    throw;
                }
            },
        };
        using var client = new HttpClient(handler) { Timeout = timeout };
        if (claim is not null)
        {
            client.MaxResponseContentBufferSize = 128 * 1024;
        }
        else
        {
            client.MaxResponseContentBufferSize = 2 * OfferedRoutes.Limit;
            client.DefaultRequestHeaders.Add(ProfilePolicy.Header, "v1");
            client.DefaultRequestHeaders.Add(OfferedRoutes.Header, point.RouteRevision);
            if (point.Connecting || point.SubscriptionSync is not null && origin.Scheme == Uri.UriSchemeHttps)
            {
                client.DefaultRequestHeaders.Add("X-AmneziaGeo-Client", "1");
            }
            if (point.Connecting)
            {
                client.DefaultRequestHeaders.Add("X-AmneziaGeo-Connect", "1");
            }
            if (point.SubscriptionAccess is { } access && point.TlsPin.Length == 0 && access.Accepts(origin)
                && (point.TlsName.Length == 0 || origin.IdnHost.Equals(point.TlsName, StringComparison.OrdinalIgnoreCase)))
            {
                var authorization = new System.Net.Http.Headers.AuthenticationHeaderValue("Bearer", access.Token);
                client.DefaultRequestHeaders.Authorization = authorization;
                client.DefaultRequestHeaders.Add("X-Hwid", access.Hardware);
                client.DefaultRequestHeaders.Add("X-AmneziaGeo-Installation", access.Installation);
            }
            else if (point.SubscriptionDevice is { } device && origin.Scheme == Uri.UriSchemeHttps)
            {
                client.DefaultRequestHeaders.Add("X-Hwid", device);
            }
        }

        var heard = false;
        try
        {
            var time = DateTimeOffset.UtcNow.ToUnixTimeSeconds();
            for (var attempt = 0; attempt < 2; attempt++)
            {
                var token = ServiceToken.Make(point.PrivateKey, point.ServerKey, time);
                using var body = new StringContent(ServiceToken.Hello(token, point, claim), Encoding.UTF8, "application/json");
                using var response = await client.PostAsync(address, body, ct).ConfigureAwait(false);
                if ((int)response.StatusCode >= 500)
                {
                    return new HelloReply(null, false, "hello-unavailable");
                }

                heard = true;
                var bytes = await response.Content.ReadAsByteArrayAsync(ct).ConfigureAwait(false);
                if (response.IsSuccessStatusCode)
                {
                    var offer = Opened(point, token, bytes);
                    if (claim is null && offer?.Features.ContainsKey("vpnTransport") == true)
                    {
                        return new HelloReply(null, true, "hello-bad-answer");
                    }

                    return new HelloReply(offer, true, offer is { Ours: true } ? "" : "hello-bad-answer");
                }

                if (ClockOrNone(response.StatusCode, bytes) is not { } server)
                {
                    return new HelloReply(null, true, response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden
                        ? "hello-auth" : "hello-bad-answer");
                }

                time = server;
            }

            return new HelloReply(null, true, "hello-auth");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception ex) when (Refused(ex))
        {
            return new HelloReply(null, heard || Closed(ex), Failure(ex));
        }
    }

    /// <summary>
    /// Returns the address of the services of a point: where they answer plain inside the tunnel, when it names that.
    /// </summary>
    public static string Origin(ServiceTarget point)
    {
        ArgumentNullException.ThrowIfNull(point);

        if (point.Origin.Length > 0)
        {
            return point.Origin;
        }

        var host = point.Host.Contains(':', StringComparison.Ordinal) ? $"[{point.Host}]" : point.Host;

        return string.Create(CultureInfo.InvariantCulture, $"https://{host}:{point.Port}");
    }

    private static async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, CancellationToken ct)
    {
        var socket = new Socket(SocketType.Stream, ProtocolType.Tcp);
        try
        {
            await socket.ConnectAsync(endpoint, ct).ConfigureAwait(false);
            return new NetworkStream(socket, ownsSocket: true);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    // Opens a sealed answer and reads the offer in it.
    private static ServerOffer? Opened(ServiceTarget point, ServiceProof token, byte[] bytes)
    {
        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;
        if (root.ValueKind != JsonValueKind.Object
            || !root.TryGetProperty("iv", out var iv)
            || !root.TryGetProperty("data", out var data)
            || iv.ValueKind != JsonValueKind.String
            || data.ValueKind != JsonValueKind.String)
        {
            return null;
        }

        var body = ServiceToken.Open(point.PrivateKey, point.ServerKey, token.Nonce, iv.GetString()!, data.GetString()!);

        return body is null ? null : ServerOffer.Read(body);
    }

    // Reads the clock of a server that refused a token for its time.
    private static long? ClockOrNone(HttpStatusCode status, byte[] bytes)
    {
        try
        {
            return Clock(status, bytes);
        }
        catch (JsonException ex)
        {
            System.Diagnostics.Trace.TraceError("{0}", ex);
            return null;
        }
    }

    private static long? Clock(HttpStatusCode status, byte[] bytes)
    {
        if (status != HttpStatusCode.Forbidden)
        {
            return null;
        }

        using var json = JsonDocument.Parse(bytes);
        var root = json.RootElement;

        return root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("error", out var error)
            && string.Equals(error.GetString(), "stale-time", StringComparison.Ordinal)
            && root.TryGetProperty("time", out var time)
            && time.TryGetInt64(out var seconds)
                ? seconds
                : null;
    }

    // Tells whether the services refused the connection: a closed port tells a server of another kind.
    private static bool Closed(Exception ex)
    {
        for (var inner = ex; inner is not null; inner = inner.InnerException)
        {
            if (inner is SocketException { SocketErrorCode: SocketError.ConnectionRefused })
            {
                return true;
            }
        }

        return false;
    }

    // Tells whether a failure means the services answered nothing of ours.
    private static bool Refused(Exception ex) =>
        ex is HttpRequestException or IOException or SocketException or OperationCanceledException
            or JsonException or FormatException or ArgumentException or InvalidOperationException or NotSupportedException or UriFormatException or AuthenticationException;

    // Names a failed hello stage.
    private static string Failure(Exception ex)
    {
        for (var inner = ex; inner is not null; inner = inner.InnerException)
        {
            if (inner is AuthenticationException)
            {
                return "hello-tls";
            }
        }

        return ex switch
        {
            OperationCanceledException => "hello-timeout",
            JsonException or FormatException or ArgumentException or InvalidOperationException => "hello-bad-answer",
            _ => "hello-no-answer",
        };
    }
}

/// <summary>
/// The answer to the question what the server of the selected config offers: the config and its offer.
/// </summary>
public static class OfferReply
{
    /// <summary>
    /// Renders the answer as the ack message.
    /// </summary>
    public static string Render(string config, ServerOffer offer)
    {
        ArgumentNullException.ThrowIfNull(offer);

        using var buffer = new MemoryStream();
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteString("config", config);
            if (offer.Routes is { } routes && (!offer.Ours || routes.State is "pending" or "failed"))
            {
                writer.WritePropertyName(OfferedRoutes.Feature);
                JsonSerializer.Serialize(writer, routes, JsonSerializerOptions.Web);
            }

            writer.WritePropertyName("offer");
            if (offer.Ours)
            {
                using var json = JsonDocument.Parse(offer.ToPayload());
                json.RootElement.WriteTo(writer);
            }
            else
            {
                writer.WriteNullValue();
            }

            writer.WriteEndObject();
        }

        return Encoding.UTF8.GetString(buffer.ToArray());
    }

    /// <summary>
    /// Reads the answer back from the ack message.
    /// </summary>
    public static (string Config, ServerOffer Offer) Parse(string? message)
    {
        try
        {
            using var json = JsonDocument.Parse(message ?? string.Empty);
            var root = json.RootElement;
            var config = root.TryGetProperty("config", out var name) && name.ValueKind == JsonValueKind.String ? name.GetString() ?? string.Empty : string.Empty;
            var offer = root.TryGetProperty("offer", out var body) && body.ValueKind == JsonValueKind.Object
                ? ServerOffer.Parse(body.GetRawText())
                : ServerOffer.None;

            if (root.TryGetProperty(OfferedRoutes.Feature, out var routes))
            {
                var data = routes.Deserialize<OfferedRoutes>(JsonSerializerOptions.Web);
                if (data is { State: "pending" or "failed" } || OfferedRoutes.Read(routes) is not null)
                {
                    offer = offer.WithRoutes(data);
                }
            }

            return (config, offer);
        }
        catch (JsonException)
        {
            return (string.Empty, ServerOffer.None);
        }
    }
}
