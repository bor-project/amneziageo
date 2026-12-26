using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Http.Headers;
using System.Net.Security;
using System.Security.Authentication;
using System.Security.Cryptography;
using System.Text.Json;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

internal sealed class HttpGetConnection : IDisposable
{
    private static readonly HttpRequestOptionsKey<CancellationToken> RequestCancellation = new("amneziageo.http.cancellation");
    private readonly OfferedProxy _proxy;
    private readonly HttpGetAuthentication _auth;
    private readonly HttpClient _client;
    private Stamp? _stamp;

    internal string BasePath { get; }
    internal bool Post { get; }

    internal sealed record Reply(int Status, byte[] Body, string Sequence, string Dropped, string Fault);
    private sealed record Stamp(byte[] Epoch, ulong Tick, long Received);

    /// <summary>
    /// ctor
    /// </summary>
    internal HttpGetConnection(
        OfferedProxy proxy,
        Func<DnsEndPoint, CancellationToken, ValueTask<Stream>> connect)
    {
        if (!OfferedProxyCatalog.Valid(proxy) || !ProxyTransportModes.IsHttp(proxy))
        {
            throw new InvalidDataException("The HTTP proxy protocol is invalid.");
        }

        _proxy = proxy;
        _auth = new HttpGetAuthentication(proxy.Auth.Credential);
        BasePath = "/" + proxy.Path + "/";
        Post = ProxyTransportModes.Method(proxy) == "POST";
        _client = new HttpClient(new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            UseCookies = false,
            AutomaticDecompression = DecompressionMethods.None,
            MaxResponseHeadersLength = 16,
            MaxConnectionsPerServer = 5,
            PooledConnectionIdleTimeout = TimeSpan.FromSeconds(30),
            ConnectTimeout = TimeSpan.FromSeconds(10),
            ConnectCallback = ConnectAsync,
        })
        {
            Timeout = Timeout.InfiniteTimeSpan,
        };

        async ValueTask<Stream> ConnectAsync(SocketsHttpConnectionContext context, CancellationToken ct)
        {
            context.InitialRequestMessage.Options.TryGetValue(RequestCancellation, out var request);
            using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct, request);
            var endpoint = new DnsEndPoint(proxy.Host, proxy.Port);
            var connection = await connect(endpoint, pending.Token).ConfigureAwait(false);
            var tls = new SslStream(connection, leaveInnerStreamOpen: false);
            var tlsFailure = "";
            try
            {
                var options = XHttpProbeClient.TlsOptions(proxy);
                options.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
                {
                    tlsFailure = ProxyTls.Failure(certificate, chain, errors, proxy.Tls.Pin, proxy.Tls.ServerName);
                    return tlsFailure.Length == 0;
                };
                options.ApplicationProtocols = [SslApplicationProtocol.Http11];
                await tls.AuthenticateAsClientAsync(options, pending.Token).ConfigureAwait(false);
                return tls;
            }
            catch (AuthenticationException ex)
            {
                await tls.DisposeAsync().ConfigureAwait(false);
                var diagnostic = new TransportProxyDiagnostic("tls", tlsFailure.Length > 0 ? tlsFailure : "handshake");
                throw new TransportProxyFault("proxy-tls", diagnostic, ex);
            }
            catch
            {
                await tls.DisposeAsync().ConfigureAwait(false);
                throw;
            }
        }
    }

    internal async Task AuthenticateAsync(CancellationToken ct)
    {
        if (Volatile.Read(ref _stamp) is not null)
        {
            return;
        }

        const string stage = "challenge";
        var nonce = RandomNumberGenerator.GetBytes(16);
        var query = new Dictionary<string, string> { ["op"] = stage, ["n"] = Convert.ToHexStringLower(nonce) };
        using var request = Request(BasePath, query, [], ct);
        using var proof = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var received = Stopwatch.GetTimestamp();
        if (InfrastructureStatus(proof) || (int)proof.StatusCode != 200 && !HasProtocolHeaders(proof))
        {
            throw StatusFailure(proof, stage);
        }

        var body = await BodyAsync(proof, stage, 4096, ct).ConfigureAwait(false);
        if ((int)proof.StatusCode != 200)
        {
            throw Failure(stage, "http-status", status: (int)proof.StatusCode);
        }

        if (Header(proof, "X-WG-Version", stage) != HttpGetAuthentication.Version)
        {
            throw Failure(stage, "version", "X-WG-Version");
        }

        using var json = Parse(body, stage);
        var root = json.RootElement;
        var epoch = root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("epoch", out var value) && value.ValueKind == JsonValueKind.String
            ? Epoch(value.GetString() ?? "", stage, "epoch") : throw Failure(stage, "invalid-field", "epoch");
        var tick = root.TryGetProperty("time", out var time) && time.ValueKind == JsonValueKind.Number && time.TryGetUInt64(out var number)
            ? number : throw Failure(stage, "invalid-field", "time");
        var signature = Header(proof, "X-WG-Auth", stage);
        try
        {
            _auth.VerifyChallenge(BasePath, nonce, epoch, tick, signature);
        }
        catch (InvalidDataException ex)
        {
            throw Failure(stage, "signature", "X-WG-Auth", inner: ex);
        }

        var stamp = new Stamp(epoch, tick, received);
        Volatile.Write(ref _stamp, stamp);
    }

    internal async Task<Reply> SendAsync(
        string path,
        Dictionary<string, string> query,
        byte[] payload,
        string stage,
        CancellationToken ct)
    {
        var stamp = Volatile.Read(ref _stamp) ?? throw new InvalidOperationException("The HTTP proxy has no challenge.");
        var sent = Stopwatch.GetElapsedTime(stamp.Received);
        var time = checked(stamp.Tick + (ulong)sent.TotalMilliseconds);
        var nonce = RandomNumberGenerator.GetBytes(16);
        query["r"] = Convert.ToHexStringLower(nonce);
        var method = Post ? "POST" : "GET";
        var (digest, signature) = _auth.SignRequest(path, query, payload, stamp.Epoch, time, nonce, method);
        using var request = Request(path, query, payload, ct);
        if (stage != "probe")
        {
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/octet-stream"));
        }

        request.Headers.Add("X-WG-Epoch", Convert.ToHexStringLower(stamp.Epoch));
        request.Headers.Add("X-WG-Time", time.ToString(CultureInfo.InvariantCulture));
        request.Headers.Add("X-WG-Nonce", Convert.ToHexStringLower(nonce));
        request.Headers.Add("X-WG-Auth", signature);
        using var response = await _client.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, ct).ConfigureAwait(false);
        var received = Stopwatch.GetTimestamp();
        if (InfrastructureStatus(response))
        {
            throw StatusFailure(response, stage);
        }

        var probe = stage == "probe";
        var limit = probe ? 4096 : 65536;
        var body = await BodyAsync(response, stage, limit, ct).ConfigureAwait(false);
        var epochText = Header(response, "X-WG-Epoch", stage);
        var epoch = Epoch(epochText, stage, "X-WG-Epoch");
        var timeText = Header(response, "X-WG-Time", stage);
        if (!ulong.TryParse(timeText, NumberStyles.None, CultureInfo.InvariantCulture, out var tick))
        {
            throw Failure(stage, "invalid-field", "X-WG-Time");
        }

        var version = Header(response, "X-WG-Version", stage);
        var sequence = Header(response, "X-WG-Seq", stage, optional: probe);
        var dropped = Header(response, "X-WG-Down-Dropped", stage, optional: true);
        var fault = Header(response, "X-WG-Auth-Error", stage, optional: true);
        var responseSignature = Header(response, "X-WG-Auth", stage);
        var status = (int)response.StatusCode;
        try
        {
            _auth.VerifyResponse(digest, status, epoch, tick, version, sequence, dropped, fault, body, responseSignature);
        }
        catch (InvalidDataException ex)
        {
            throw Failure(stage, "signature", "X-WG-Auth", inner: ex);
        }

        if (!stamp.Epoch.AsSpan().SequenceEqual(epoch) || fault == "epoch")
        {
            throw probe ? Failure(stage, "restarted") : new TransportProxyFault("proxy-restarted");
        }

        if (version != HttpGetAuthentication.Version)
        {
            throw Failure(stage, "version", "X-WG-Version");
        }

        if (!probe && fault == "clock" && status == 409)
        {
            var corrected = new Stamp(stamp.Epoch, tick, received);
            Interlocked.CompareExchange(ref _stamp, corrected, stamp);
        }

        return new Reply(status, body, sequence, dropped, fault);
    }

    private HttpRequestMessage Request(
        string path,
        Dictionary<string, string> query,
        byte[] payload,
        CancellationToken ct)
    {
        var address = new UriBuilder("http", _proxy.Host, _proxy.Port, path)
        {
            Query = string.Join("&", query.OrderBy(pair => pair.Key, StringComparer.Ordinal)
                .Select(pair => Uri.EscapeDataString(pair.Key) + "=" + Uri.EscapeDataString(pair.Value))),
        };
        var method = Post ? HttpMethod.Post : HttpMethod.Get;
        var request = new HttpRequestMessage(method, address.Uri)
        {
            Version = HttpVersion.Version11,
            VersionPolicy = HttpVersionPolicy.RequestVersionExact,
        };
        request.Options.Set(RequestCancellation, ct);
        if (Post)
        {
            request.Content = new ByteArrayContent(payload);
        }
        else if (payload.Length > 0)
        {
            request.Headers.Add("X-WG-Data", Convert.ToBase64String(payload));
        }

        request.Headers.Add("X-WG-Version", HttpGetAuthentication.Version);
        request.Headers.Add("X-WG-Key", _auth.KeyId);
        if (_proxy.Auth.Header == "Authorization" && !_proxy.Anonymous)
        {
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", _proxy.Auth.Credential);
        }

        request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true, NoStore = true };
        return request;
    }

    private static TransportProxyFault Failure(
        string stage,
        string reason,
        string field = "",
        int status = 0,
        Exception? inner = null) =>
        new("proxy-bad-answer", new(stage, reason, status, field), inner);

    private static bool HasProtocolHeaders(HttpResponseMessage response) =>
        response.Headers.Any(header => header.Key.StartsWith("X-WG-", StringComparison.OrdinalIgnoreCase));

    private static bool InfrastructureStatus(HttpResponseMessage response) => (TransportProxyProbes.TransientStatus((int)response.StatusCode)
        || response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden)
        && !HasProtocolHeaders(response);

    private static TransportProxyFault StatusFailure(HttpResponseMessage response, string stage) =>
        new(response.StatusCode is HttpStatusCode.Unauthorized or HttpStatusCode.Forbidden ? "proxy-auth"
            : TransportProxyProbes.TransientStatus((int)response.StatusCode) ? "proxy-unavailable" : "proxy-bad-answer",
            new(stage, "http-status", (int)response.StatusCode));

    private static JsonDocument Parse(byte[] body, string stage)
    {
        try
        {
            return JsonDocument.Parse(body);
        }
        catch (JsonException ex)
        {
            throw Failure(stage, "invalid-json", inner: ex);
        }
    }

    private static string Header(HttpResponseMessage response, string name, string stage, bool optional = false)
    {
        if (!response.Headers.TryGetValues(name, out var values))
        {
            return optional ? "" : throw Failure(stage, "missing-header", name);
        }

        using var items = values.GetEnumerator();
        if (!items.MoveNext())
        {
            throw Failure(stage, "missing-header", name);
        }

        var value = items.Current;
        return items.MoveNext() ? throw Failure(stage, "duplicate-header", name) : value;
    }

    private static byte[] Epoch(string value, string stage, string field)
    {
        if (value.Length != 32 || !value.All(char.IsAsciiHexDigit))
        {
            throw Failure(stage, "invalid-field", field);
        }

        return Convert.FromHexString(value);
    }

    private static async Task<byte[]> BodyAsync(
        HttpResponseMessage response,
        string stage,
        int limit,
        CancellationToken ct)
    {
        var declared = response.Content.Headers.ContentLength;
        if (declared > limit)
        {
            throw Failure(stage, "body-limit");
        }

        if (declared == 0)
        {
            return [];
        }

        var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        await using var owned = stream.ConfigureAwait(false);
        if (declared is { } known)
        {
            var data = new byte[checked((int)known)];
            await stream.ReadExactlyAsync(data, ct).ConfigureAwait(false);
            return data;
        }

        using var body = new MemoryStream();
        var buffer = new byte[4096];
        while (true)
        {
            var count = await stream.ReadAsync(buffer, ct).ConfigureAwait(false);
            if (count == 0)
            {
                return body.ToArray();
            }

            if (body.Length + count > limit)
            {
                throw Failure(stage, "body-limit");
            }

            body.Write(buffer, 0, count);
        }
    }

    public void Dispose() => _client.Dispose();
}
