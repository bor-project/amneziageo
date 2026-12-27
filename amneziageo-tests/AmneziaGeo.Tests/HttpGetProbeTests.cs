using System.Buffers.Binary;
using System.Net;
using System.Net.Security;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text;
using System.Text.Json;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Xunit;

#pragma warning disable xUnit1030

namespace AmneziaGeo.Tests;

public sealed class HttpGetProbeTests
{
    [Theory]
    [InlineData("GET", 200, "")]
    [InlineData("POST", 200, "")]
    [InlineData("GET", 403, "proxy-target-denied")]
    [InlineData("GET", 502, "proxy-unavailable")]
    public async Task ScopedCheckRequiresAnAuthenticatedSessionForTheDestination(string method, int status, string fault)
    {
        await using var server = new Front(false, method: method, openStatus: status);
        var record = server.Proxy();
        var target = new ProxyDestination("vpn.example", 51820);
        var result = await TransportProxyProbes.CheckAsync(
            record, CancellationToken.None, connect: server.ConnectAsync, target: target).ConfigureAwait(false);

        await server.Completion.ConfigureAwait(false);
        var availability = status == 200 ? TransportProxyAvailability.Available : TransportProxyAvailability.Unavailable;
        Assert.Equal(availability, result.Availability);
        Assert.Equal(fault, result.Fault);
        Assert.True(server.TargetRequested);
        Assert.Equal(status == 200 ? 3 : 2, server.Requests.Count);
    }

    [Theory]
    [InlineData(true, false)]
    [InlineData(true, true)]
    [InlineData(false, false)]
    [InlineData(false, true)]
    public async Task AProbeUsesSignedBodylessHttp11WithoutSendingItsCredential(bool plain, bool target)
    {
        await using var server = new Front(plain);
        var record = server.Proxy();
        var result = target
            ? await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(record, "vpn", "vpn.example", 51820),
                CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false)
            : await TransportProxyProbes.CheckAsync(record, CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);

        if (plain)
        {
            Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
            Assert.Empty(server.Requests);
            return;
        }

        Assert.Equal(TransportProxyAvailability.Available, result.Availability);
        await server.Completion.ConfigureAwait(false);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.DoesNotContain(Front.User, request, StringComparison.Ordinal));
        Assert.Equal(target, server.TargetRequested);
        Assert.Equal(plain ? "" : "tls.example.net", server.ServerName);
    }

    [Theory]
    [InlineData("GET", false)]
    [InlineData("POST", false)]
    [InlineData("GET", true)]
    [InlineData("POST", true)]
    public async Task ManualBearerIsSentOnBothChallengeAndProbeUnlessExplicitlyAnonymous(string method, bool anonymous)
    {
        await using var server = new Front(false, method: method, authorization: !anonymous);
        var record = server.Proxy();
        record = record with { Proxy = record.Proxy with { Auth = record.Proxy.Auth with { Header = "Authorization" }, Anonymous = anonymous } };
        var result = await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(record, "vpn", "vpn.example", 51820),
            CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
        Assert.Equal(TransportProxyAvailability.Available, result.Availability);
        await server.Completion.ConfigureAwait(false);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, request =>
        {
            if (anonymous)
            {
                Assert.DoesNotContain("Authorization:", request, StringComparison.Ordinal);
            }
            else
            {
                Assert.Contains("Authorization: Bearer " + Front.User, request, StringComparison.Ordinal);
            }
        });
    }

    [Theory]
    [InlineData(401, true)]
    [InlineData(401, false)]
    [InlineData(403, true)]
    [InlineData(403, false)]
    public async Task ARejectedBearerStopsBeforeTheSignedProbe(int status, bool target)
    {
        await using var server = new Front(false, challengeStatus: status, authorization: true);
        var record = server.Proxy();
        record = record with { Proxy = record.Proxy with { Auth = record.Proxy.Auth with { Header = "Authorization" } } };
        var result = target
            ? await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(record, "vpn", "vpn.example", 51820),
                CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false)
            : await TransportProxyProbes.CheckAsync(record, CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);

        Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
        Assert.Equal("proxy-auth", result.Fault);
        await server.Completion.ConfigureAwait(false);
        Assert.Single(server.Requests);
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task AnAlteredResponseOrNonceCannotConfirmAvailability(bool alterBody)
    {
        await using var server = new Front(false, alterBody: alterBody, wrongNonce: !alterBody);
        var result = alterBody
            ? await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(server.Proxy(), "vpn", "vpn.example", 51820),
                CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false)
            : await TransportProxyProbes.CheckAsync(server.Proxy(), CancellationToken.None,
                connect: server.ConnectAsync).ConfigureAwait(false);

        Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
        Assert.Equal("proxy-bad-answer", result.Fault);
        Assert.Equal(new TransportProxyDiagnostic("probe", alterBody ? "signature" : "nonce", Field: alterBody ? "X-WG-Auth" : ""), result.Diagnostic);
        await server.Completion.ConfigureAwait(false);
    }

    [Fact]
    public async Task ASignedDestinationRefusalRetainsItsReason()
    {
        await using var server = new Front(false, denied: true);
        var result = await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(server.Proxy(), "vpn", "vpn.example", 51820),
            CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);

        Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
        Assert.Equal("proxy-target-denied", result.Fault);
        await server.Completion.ConfigureAwait(false);
    }

    [Theory]
    [InlineData(401, TransportProxyAvailability.Unavailable, "proxy-auth")]
    [InlineData(404, TransportProxyAvailability.Unknown, "proxy-probe-unsupported")]
    [InlineData(503, TransportProxyAvailability.Unavailable, "proxy-unavailable")]
    public async Task ASignedStatusCannotBecomeAnAvailableProxy(int status, TransportProxyAvailability availability, string fault)
    {
        await using var server = new Front(false, responseStatus: status);
        var result = await TransportProxyProbes.CheckAsync(server.Proxy(), CancellationToken.None,
            connect: server.ConnectAsync).ConfigureAwait(false);

        Assert.Equal(availability, result.Availability);
        Assert.Equal(fault, result.Fault);
        await server.Completion.ConfigureAwait(false);
    }

    [Fact]
    public async Task APostProbeUsesTheSelectedMethodAndSignedResponses()
    {
        await using var server = new Front(false, method: "POST");
        var record = server.Proxy();
        var result = await TransportProxyProbes.CheckAsync(record, CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
        Assert.Equal(TransportProxyAvailability.Available, result.Availability);
        Assert.Equal(2, result.ProtocolVersion);
        await server.Completion.ConfigureAwait(false);
        Assert.Equal(2, server.Requests.Count);
        Assert.All(server.Requests, request => Assert.StartsWith("POST ", request, StringComparison.Ordinal));
        Assert.All(server.Requests, request => Assert.DoesNotContain(Front.User, request, StringComparison.Ordinal));
    }

    [Theory]
    [InlineData(408)]
    [InlineData(429)]
    [InlineData(500)]
    [InlineData(502)]
    [InlineData(503)]
    [InlineData(504)]
    public async Task AnUnsignedBusyChallengeRemainsUnavailableAndRetryable(int status)
    {
        foreach (var target in new[] { false, true })
        {
            await using var server = new Front(false, challengeStatus: status);
            var result = target ? await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(server.Proxy(), "qa", "vpn.example", 51820),
                CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false)
                : await TransportProxyProbes.CheckAsync(server.Proxy(), CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
            Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
            Assert.Equal("proxy-unavailable", result.Fault);
            Assert.True(ConnectRetry.IsTransient(TransportProxyProbes.FailureReason(result.Fault)));
            await server.Completion.ConfigureAwait(false);
            Assert.Single(server.Requests);
        }
    }

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task ABusyProtocolEnvelopeCannotHideAnInvalidProof(bool challenge)
    {
        await using var server = challenge ? new Front(false, challengeStatus: 503, partialChallenge: true)
            : new Front(false, responseStatus: 503, alterBody: true);
        var result = await TransportProxyProbes.CheckAsync(server.Proxy(), CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
        Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
        Assert.Equal("proxy-bad-answer", result.Fault);
        Assert.False(ConnectRetry.IsTransient(TransportProxyProbes.FailureReason(result.Fault)));
        await server.Completion.ConfigureAwait(false);
    }

    [Theory]
    [InlineData("GET")]
    [InlineData("POST")]
    public async Task RepeatedTlsProbesAuthenticateTheSelectedMethod(string method)
    {
        for (var attempt = 0; attempt < 3; attempt++)
        {
            await using var server = new Front(false, method: method);
            var result = await TransportProxyProbes.CheckTargetAsync(new ResolvedTransportProxy(server.Proxy(), "vpn", "vpn.example", 51820),
                CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
            Assert.Equal(TransportProxyAvailability.Available, result.Availability);
            await server.Completion.ConfigureAwait(false);
            Assert.Equal(["tcp:accepted", "tls:tls.example.net", "http:challenge-key-id", "http:signed-probe"], server.Trace);
            TestContext.Current.TestOutputHelper?.WriteLine($"{method} attempt {attempt + 1}: {string.Join(" -> ", server.Trace)}; signed response verified");
        }
    }

    [Theory]
    [InlineData(404, "proxy-bad-answer", false)]
    [InlineData(404, "proxy-bad-answer", true)]
    [InlineData(426, "proxy-bad-answer", true)]
    [InlineData(401, "proxy-auth", true)]
    [InlineData(403, "proxy-auth", false)]
    [InlineData(503, "proxy-unavailable", true)]
    public async Task AChallengeRefusalReportsItsStatusAndStage(int status, string code, bool target)
    {
        await using var server = new Front(false, challengeStatus: status);
        var result = target ? await TransportProxyProbes.CheckTargetAsync(new(server.Proxy(), "vpn", "vpn.example", 51820),
            CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false)
            : await TransportProxyProbes.CheckAsync(server.Proxy(), CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
        Assert.Equal(code, result.Fault);
        Assert.Equal(new TransportProxyDiagnostic("challenge", "http-status", status), result.Diagnostic);
        Assert.Equal(TransportProxyAvailability.Unavailable, result.Availability);
        await server.Completion.ConfigureAwait(false);
        Assert.Single(server.Requests);
    }

    [Fact]
    public async Task AConnectionRefusalRetainsTheDiagnosticWithoutChangingClassification()
    {
        await using var server = new Front(false, challengeStatus: 404);
        var selected = new ResolvedTransportProxy(server.Proxy(), "vpn", "vpn.example", 51820);
        var error = await Assert.ThrowsAsync<TransportProxyFault>(() =>
            TransportProxyProbes.EnsureTargetAsync(selected, IPAddress.Loopback, CancellationToken.None)).ConfigureAwait(false);
        Assert.Equal("proxy-bad-answer", error.Code);
        Assert.Equal(new TransportProxyDiagnostic("challenge", "http-status", 404), error.Diagnostic);
        Assert.Equal((error.Code, error.Diagnostic), TransportProxyDiagnostic.Decode(error.Message));
        Assert.Equal(ConnectFailureReason.TransportRejected, TransportProxyProbes.FailureReason(error.Code));
        Assert.DoesNotContain(Front.User, error.Message, StringComparison.Ordinal);
        await server.Completion.ConfigureAwait(false);
    }

    [Theory]
    [InlineData("missing-header", "X-WG-Version")]
    [InlineData("duplicate-header", "X-WG-Version")]
    [InlineData("version", "X-WG-Version")]
    [InlineData("signature", "X-WG-Auth")]
    [InlineData("invalid-field", "epoch")]
    [InlineData("invalid-json", "")]
    [InlineData("body-limit", "")]
    public async Task AnInvalidChallengeReportsTheRejectedPart(string reason, string field)
    {
        await using var server = new Front(false, challengeFault: reason);
        var result = await TransportProxyProbes.CheckTargetAsync(new(server.Proxy(), "vpn", "vpn.example", 51820),
            CancellationToken.None, connect: server.ConnectAsync).ConfigureAwait(false);
        Assert.Equal("proxy-bad-answer", result.Fault);
        Assert.Equal(new TransportProxyDiagnostic("challenge", reason, Field: field), result.Diagnostic);
        await server.Completion.ConfigureAwait(false);
        Assert.Single(server.Requests);
        Assert.DoesNotContain(Front.User, JsonSerializer.Serialize(result), StringComparison.Ordinal);
    }

    private sealed class Front : IAsyncDisposable
    {
        internal const string User = "ab8e048e-fc1c-4d43-8f5b-82d3d28ea9c3";
        private readonly TcpListener _listener = new(IPAddress.Loopback, 0);
        private readonly CancellationTokenSource _stop = new(TimeSpan.FromSeconds(10));
        private readonly X509Certificate2 _certificate;
        private readonly bool _plain;
        private readonly bool _authorization;
        private readonly string _method;
        private readonly int _port;
        internal Task Completion { get; }
        internal List<string> Requests { get; } = [];
        internal List<string> Trace { get; } = [];
        internal string ServerName { get; private set; } = "";
        internal bool TargetRequested { get; private set; }

        /// <summary>
        /// ctor
        /// </summary>
        internal Front(
            bool plain,
            bool alterBody = false,
            bool wrongNonce = false,
            bool denied = false,
            int responseStatus = 200,
            string method = "GET",
            int challengeStatus = 200,
            bool partialChallenge = false,
            bool authorization = false,
            string challengeFault = "",
            int? openStatus = null)
        {
            _plain = plain;
            _authorization = authorization;
            _method = method;
            using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
            var request = new CertificateRequest("CN=tls.example.net", key, HashAlgorithmName.SHA256);
            var names = new SubjectAlternativeNameBuilder();
            names.AddDnsName("tls.example.net");
            request.CertificateExtensions.Add(names.Build());
            using var made = request.CreateSelfSigned(DateTimeOffset.UtcNow.AddDays(-1), DateTimeOffset.UtcNow.AddDays(1));
            _certificate = X509CertificateLoader.LoadPkcs12(made.Export(X509ContentType.Pfx), null);
            _listener.Start();
            _port = ((IPEndPoint)_listener.LocalEndpoint).Port;
            Completion = ServeAsync(alterBody, wrongNonce, denied, responseStatus, challengeStatus, partialChallenge, challengeFault, openStatus);
        }

        internal CatalogTransportProxy Proxy()
        {
            var proxy = new OfferedProxy("probe", "Probe", "xhttp", "cdn.example.net", _port, "relay",
                new OfferedProxyTls("tls.example.net", _plain ? "" : Convert.ToHexString(SHA256.HashData(_certificate.RawData))),
                new OfferedProxyAuth("vless", User), DateTimeOffset.MinValue,
                new OfferedXHttp("packet-up", "GET", "header") { Scheme = _plain ? "http" : "https" });
            if (_method == "POST")
            {
                proxy = ProxyTransportModes.ConfirmGet(proxy) with { Http = new OfferedProxyHttp(2, "POST", "body") };
            }

            return new CatalogTransportProxy(new ProxyReference(Guid.NewGuid().ToString("D"), "probe"), proxy);
        }

        internal async ValueTask<Stream> ConnectAsync(DnsEndPoint endpoint, CancellationToken ct)
        {
            Assert.Equal("cdn.example.net", endpoint.Host);
            Assert.Equal(_port, endpoint.Port);
            var client = new TcpClient();
            await client.ConnectAsync(IPAddress.Loopback, _port, ct).ConfigureAwait(false);
            return client.GetStream();
        }

        private async Task ServeAsync(
            bool alterBody,
            bool wrongNonce,
            bool denied,
            int responseStatus,
            int challengeStatus,
            bool partialChallenge,
            string challengeFault,
            int? openStatus)
        {
            var ct = _stop.Token;
            using var client = await _listener.AcceptTcpClientAsync(ct).ConfigureAwait(false);
            Trace.Add("tcp:accepted");
            using var tls = new SslStream(client.GetStream(), leaveInnerStreamOpen: true);
            if (!_plain)
            {
                await tls.AuthenticateAsServerAsync(new SslServerAuthenticationOptions
                {
                    ApplicationProtocols = [SslApplicationProtocol.Http11],
                    ServerCertificateSelectionCallback = (_, name) =>
                    {
                        ServerName = name ?? "";
                        return _certificate;
                    },
                }, ct).ConfigureAwait(false);
                Trace.Add("tls:" + ServerName);
            }

            var stream = _plain ? client.GetStream() : (Stream)tls;
            using var reader = new StreamReader(stream, Encoding.ASCII, false, 1024, leaveOpen: true);
            var epoch = new byte[16];
            var identity = Convert.FromHexString(new HttpGetAuthentication(User).KeyId);
            var challenge = await ReadAsync(reader, ct).ConfigureAwait(false);
            var challengeQuery = Query(challenge.Path);
            Assert.Equal("challenge", challengeQuery["op"]);
            if (challengeStatus != 200)
            {
                var protocol = partialChallenge ? "X-WG-Version: 2\r\n" : "";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 {challengeStatus} Busy\r\n{protocol}Content-Length: 4\r\nConnection: close\r\n\r\nbusy"), ct).ConfigureAwait(false);
                return;
            }

            if (challengeFault.Length > 0)
            {
                var data = challengeFault == "invalid-json" ? "not-json" : challengeFault == "body-limit" ? new string('x', 4097)
                    : challengeFault == "invalid-field" ? "{\"epoch\":\"not-hex\",\"time\":1000}" : "{\"epoch\":\"00000000000000000000000000000000\",\"time\":1000}";
                var version = challengeFault == "missing-header" ? "" : challengeFault == "duplicate-header" ? "X-WG-Version: 2\r\nX-WG-Version: 2\r\n"
                    : challengeFault == "version" ? "X-WG-Version: 1\r\n" : "X-WG-Version: 2\r\n";
                await stream.WriteAsync(Encoding.ASCII.GetBytes($"HTTP/1.1 200 OK\r\n{version}X-WG-Auth: invalid\r\nContent-Length: {data.Length}\r\nConnection: close\r\n\r\n{data}"), ct).ConfigureAwait(false);
                return;
            }

            var challengeBody = JsonSerializer.SerializeToUtf8Bytes(new { epoch = Convert.ToHexStringLower(epoch), time = 1000 });
            using var proof = new MemoryStream();
            Put(proof, "amneziageo.http-get.challenge.v2"u8.ToArray());
            Put(proof, "/relay/"u8.ToArray());
            Put(proof, identity);
            Put(proof, Convert.FromHexString(challengeQuery["n"]));
            Put(proof, epoch);
            Number(proof, 1000);
            await WriteAsync(stream, 200, challengeBody, Signature("challenge", proof.ToArray()), epoch, ct).ConfigureAwait(false);

            var probe = await ReadAsync(reader, ct).ConfigureAwait(false);
            var query = Query(probe.Path);
            if (openStatus is { } transportStatus)
            {
                Assert.Equal("/relay/", probe.Path.Split('?')[0]);
                Assert.Equal("open", query["op"]);
                Assert.Equal("vpn.example", query["host"]);
                Assert.Equal("51820", query["port"]);
                TargetRequested = true;
                var session = query["s"];
                var digest = VerifyRequest(probe, epoch);
                await ReplyAsync(stream, transportStatus, [], digest, epoch, false, ct).ConfigureAwait(false);
                if (transportStatus == 200)
                {
                    var close = await ReadAsync(reader, ct).ConfigureAwait(false);
                    var closeQuery = Query(close.Path);
                    Assert.Equal("close", closeQuery["op"]);
                    Assert.Equal(session, closeQuery["s"]);
                    var closeDigest = VerifyRequest(close, epoch);
                    await ReplyAsync(stream, 200, [], closeDigest, epoch, false, ct).ConfigureAwait(false);
                }
                return;
            }

            var path = probe.Path.Split('?')[0];
            Assert.StartsWith("/relay/_amneziageo/probe/", path, StringComparison.Ordinal);
            TargetRequested = query.ContainsKey("host");
            if (TargetRequested)
            {
                Assert.Equal("vpn.example", query["host"]);
                Assert.Equal("51820", query["port"]);
            }

            var probeDigest = VerifyRequest(probe, epoch);
            var nonce = path.Split('/')[^1];
            var body = denied ? JsonSerializer.SerializeToUtf8Bytes(new { error = "proxy-target-denied" })
                : TargetRequested ? JsonSerializer.SerializeToUtf8Bytes(new { nonce, transport = "xhttp", running = true, target = new { host = "vpn.example", port = 51820 }, allowed = true })
                : JsonSerializer.SerializeToUtf8Bytes(new { nonce = wrongNonce ? "wrong" : nonce, transport = "xhttp", running = true });
            var status = denied ? 403 : responseStatus;
            await ReplyAsync(stream, status, body, probeDigest, epoch, alterBody, ct).ConfigureAwait(false);
        }

        private byte[] VerifyRequest((string Path, Dictionary<string, string> Headers) request, byte[] epoch)
        {
            var auth = new HttpGetAuthentication(User);
            Assert.Equal(auth.KeyId, request.Headers["X-WG-Key"]);
            var path = request.Path.Split('?')[0];
            var query = Query(request.Path);
            var time = ulong.Parse(request.Headers["X-WG-Time"], System.Globalization.CultureInfo.InvariantCulture);
            var nonce = Convert.FromHexString(request.Headers["X-WG-Nonce"]);
            var signed = auth.SignRequest(path, query, [], epoch, time, nonce, _method);
            Assert.Equal(signed.Signature, request.Headers["X-WG-Auth"]);
            return signed.Digest;
        }

        private static async Task ReplyAsync(
            Stream stream,
            int status,
            byte[] body,
            byte[] digest,
            byte[] epoch,
            bool alterBody,
            CancellationToken ct)
        {
            using var response = new MemoryStream();
            Put(response, "amneziageo.http-get.response.v2"u8.ToArray());
            Put(response, digest);
            var statusBytes = new byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(statusBytes, (ushort)status);
            response.Write(statusBytes);
            Put(response, epoch);
            Number(response, 1000);
            foreach (var text in new[] { "2", "0", "", "" })
            {
                Put(response, Encoding.UTF8.GetBytes(text));
            }
            Put(response, SHA256.HashData(body));
            var signature = Signature("response", response.ToArray());
            await WriteAsync(stream, status, alterBody ? "{}"u8.ToArray() : body, signature, epoch, ct).ConfigureAwait(false);
        }

        private async Task<(string Path, Dictionary<string, string> Headers)> ReadAsync(StreamReader reader, CancellationToken ct)
        {
            var line = await reader.ReadLineAsync(ct).ConfigureAwait(false) ?? throw new EndOfStreamException();
            var parts = line.Split(' ');
            Assert.Equal(_method, parts[0]);
            Assert.Equal("HTTP/1.1", parts[2]);
            var headers = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            var text = new StringBuilder(line);
            while (await reader.ReadLineAsync(ct).ConfigureAwait(false) is { Length: > 0 } header)
            {
                text.AppendLine(header);
                var pair = header.Split(':', 2);
                headers.Add(pair[0], pair[1].Trim());
            }
            if (_authorization)
            {
                Assert.Equal("Bearer " + User, headers["Authorization"]);
            }
            else
            {
                Assert.False(headers.ContainsKey("Authorization"));
            }
            Assert.False(headers.ContainsKey("Upgrade"));
            Assert.False(headers.ContainsKey("Transfer-Encoding"));
            Assert.True(!headers.TryGetValue("Content-Length", out var length) || length == "0");
            Assert.Equal("cdn.example.net:" + _port, headers["Host"]);
            Trace.Add(Requests.Count == 0 ? "http:challenge-key-id" : "http:signed-probe");
            Requests.Add(text.ToString());
            return (parts[1], headers);
        }

        private static Dictionary<string, string> Query(string path) => path.Split('?')[1].Split('&')
            .Select(part => part.Split('=', 2)).ToDictionary(pair => Uri.UnescapeDataString(pair[0]), pair => Uri.UnescapeDataString(pair[1]));

        private static string Signature(string role, byte[] message)
        {
            var key = HKDF.DeriveKey(HashAlgorithmName.SHA256, Encoding.UTF8.GetBytes(User), 32,
                "amneziageo.http-get.v2"u8.ToArray(), Encoding.UTF8.GetBytes(role));
            return Convert.ToBase64String(HMACSHA256.HashData(key, message));
        }

        private static void Put(Stream stream, byte[] value)
        {
            var length = new byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(length, (uint)value.Length);
            stream.Write(length);
            stream.Write(value);
        }

        private static void Number(Stream stream, ulong value)
        {
            var bytes = new byte[8];
            BinaryPrimitives.WriteUInt64BigEndian(bytes, value);
            stream.Write(bytes);
        }

        private static async Task WriteAsync(Stream stream, int status, byte[] body, string signature, byte[] epoch, CancellationToken ct)
        {
            var header = $"HTTP/1.1 {status} OK\r\nContent-Length: {body.Length}\r\nX-WG-Version: 2\r\nX-WG-Epoch: {Convert.ToHexStringLower(epoch)}\r\nX-WG-Time: 1000\r\nX-WG-Seq: 0\r\nX-WG-Auth: {signature}\r\n\r\n";
            await stream.WriteAsync(Encoding.ASCII.GetBytes(header), ct).ConfigureAwait(false);
            await stream.WriteAsync(body, ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }

        public async ValueTask DisposeAsync()
        {
            _stop.Cancel();
            _listener.Stop();
            var error = await Xunit.Record.ExceptionAsync(() => Completion).ConfigureAwait(false);
            _certificate.Dispose();
            _stop.Dispose();
            if (error is not null && error is not OperationCanceledException)
            {
                System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(error).Throw();
            }
        }
    }
}
