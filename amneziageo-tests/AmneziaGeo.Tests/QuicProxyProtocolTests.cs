using System.Buffers.Binary;
using System.Buffers.Text;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Cryptography;
using System.Security.Cryptography.X509Certificates;
using System.Text.Json;
using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030

public sealed class QuicProxyProtocolTests
{
    [Theory]
    [InlineData(false, "")]
    [InlineData(true, "proxy-target-denied")]
    public async Task ScopedQuicCommandWaitsForTheRequestedStreamVerdict(bool denyTarget, string fault)
    {
        if (!QuicProxyRuntime.IsAvailable || !QuicListener.IsSupported)
        {
            Assert.Skip("App-local QUIC is unavailable.");
        }

        using var deadline = new CancellationTokenSource(TimeSpan.FromSeconds(15));
        var ct = deadline.Token;
        using var key = ECDsa.Create(ECCurve.NamedCurves.nistP256);
        var request = new CertificateRequest("CN=front.example", key, HashAlgorithmName.SHA256);
        var names = new SubjectAlternativeNameBuilder();
        names.AddDnsName("front.example");
        request.CertificateExtensions.Add(names.Build());
        var now = DateTimeOffset.UtcNow;
        using var certificate = request.CreateSelfSigned(now.AddDays(-1), now.AddDays(1));
        var application = new SslApplicationProtocol("h3");
        var options = new QuicListenerOptions
        {
            ListenEndPoint = new IPEndPoint(IPAddress.Loopback, 0),
            ApplicationProtocols = [application],
            ConnectionOptionsCallback = (_, _, _) => ValueTask.FromResult(new QuicServerConnectionOptions
            {
                DefaultCloseErrorCode = 0x100,
                DefaultStreamErrorCode = 0x102,
                MaxInboundBidirectionalStreams = 2,
                MaxInboundUnidirectionalStreams = 1,
                ServerAuthenticationOptions = new SslServerAuthenticationOptions
                {
                    ApplicationProtocols = [application],
                    ServerCertificate = certificate,
                },
            }),
        };
        var listener = await QuicListener.ListenAsync(options, ct).ConfigureAwait(false);
        await using (listener.ConfigureAwait(false))
        {
            var port = listener.LocalEndPoint.Port;
            var pin = Convert.ToHexString(SHA256.HashData(certificate.RawData));
            var tls = new OfferedProxyTls("front.example", pin);
            var auth = new OfferedProxyAuth("bearer", "fixture-bearer");
            var quic = new OfferedProxyQuic(1, "webtransport", "framed-stream");
            var proxy = new OfferedProxy("test", "QUIC", "quic", "127.0.0.1", port, "relay", tls, auth, DateTimeOffset.MinValue,
                Quic: quic);
            var path = Path.GetTempFileName();
            var store = new SqliteStateStore(path);
            try
            {
                await store.InitializeAsync(ct).ConfigureAwait(false);
                var catalog = TransportProxyCatalog.For(store);
                var reference = await catalog.SaveLocalAsync(null, proxy, ct).ConfigureAwait(false);
                var payload = JsonSerializer.Serialize(reference, IpcJson.Options);
                var keyBytes = new byte[32];
                var serverKey = Convert.ToBase64String(keyBytes);
                var command = new IpcCommand(IpcContract.OpProbeTransportProxy, [payload, "", "vpn.example", "51820", serverKey]);
                var completed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                var serving = ServeAsync(listener, denyTarget, completed.Task, ct);
                try
                {
                    var ack = await TransportProxyCommands.TryExecuteAsync(store, command, ct, probe: (_, _) =>
                        Task.FromResult(new TransportProxyProbeResult(TransportProxyAvailability.Available))).ConfigureAwait(false);
                    Assert.NotNull(ack);
                    Assert.True(ack.Ok, ack.Message);
                    var result = JsonSerializer.Deserialize<TransportProxyProbeResult>(ack.Message, IpcJson.Options);
                    Assert.NotNull(result);
                    var availability = denyTarget ? TransportProxyAvailability.Unavailable : TransportProxyAvailability.Available;
                    Assert.Equal(availability, result.Availability);
                    Assert.Equal(fault, result.Fault);
                }
                finally
                {
                    completed.SetResult();
                    await serving.ConfigureAwait(false);
                }
            }
            finally
            {
                store.ClearPool();
                File.Delete(path);
            }
        }
    }

    private static async Task ServeAsync(
        QuicListener listener,
        bool denyTarget,
        Task completed,
        CancellationToken ct)
    {
        var connection = await listener.AcceptConnectionAsync(ct).ConfigureAwait(false);
        await using (connection.ConfigureAwait(false))
        {
            var settings = QuicProxyProtocol.ControlStream();
            var settingsStream = await connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, ct).ConfigureAwait(false);
            await using (settingsStream.ConfigureAwait(false))
            {
                await settingsStream.WriteAsync(settings, ct).ConfigureAwait(false);
                var control = await connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);
                await using (control.ConfigureAwait(false))
                {
                    var connect = await connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);
                    await using (connect.ConfigureAwait(false))
                    {
                        var response = Convert.FromHexString("01030000D9");
                        await connect.WriteAsync(response, ct).ConfigureAwait(false);
                        var tunnel = await connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);
                        await using (tunnel.ConfigureAwait(false))
                        {
                            await ReplyToDatagramStreamAsync(tunnel, connect.Id, denyTarget, ct).ConfigureAwait(false);
                            await completed.WaitAsync(ct).ConfigureAwait(false);
                        }
                    }
                }
            }
        }
    }

    private static async Task ReplyToDatagramStreamAsync(
        QuicStream stream,
        long session,
        bool denyTarget,
        CancellationToken ct)
    {
        var type = await QuicProxyProtocol.ReadIntegerAsync(stream, ct).ConfigureAwait(false);
        var sessionId = await QuicProxyProtocol.ReadIntegerAsync(stream, ct).ConfigureAwait(false);
        Assert.Equal(0x41UL, type);
        Assert.Equal((ulong)session, sessionId);
        var header = new byte[2];
        await stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
        var length = BinaryPrimitives.ReadUInt16BigEndian(header);
        var bytes = new byte[length];
        await stream.ReadExactlyAsync(bytes, ct).ConfigureAwait(false);
        var token = System.Text.Encoding.ASCII.GetString(bytes);
        var metadata = token.Split('.')[1];
        var decoded = Base64Url.DecodeFromChars(metadata);
        using var document = JsonDocument.Parse(decoded);
        var host = document.RootElement.GetProperty("r").GetString();
        var port = document.RootElement.GetProperty("rp").GetInt32();
        Assert.Equal("vpn.example", host);
        Assert.Equal(51820, port);

        var confirmation = new byte[1];
        var end = await stream.ReadAsync(confirmation, ct).ConfigureAwait(false);
        Assert.Equal(0, end);
        if (denyTarget)
        {
            const long webTransportForbidden = 0x52e4a40fa8dbL + 403 + 403 / 30;
            stream.Abort(QuicAbortDirection.Write, webTransportForbidden);
        }
        else
        {
            stream.CompleteWrites();
        }
    }

    [Theory]
    [InlineData("01030000D9")]
    [InlineData("010800005F0A03323030")]
    [InlineData("010700005F0A821001")]
    public async Task ConnectAcceptsIndexedAndLiteralSuccessStatus(string response)
    {
        var bytes = Convert.FromHexString(response);
        using var stream = new MemoryStream(bytes);
        await QuicProxyProtocol.ReadConnectResponseAsync(stream, CancellationToken.None).ConfigureAwait(false);
    }

    [Theory]
    [InlineData("01030000FF", "proxy-bad-answer")]
    [InlineData("01040000FF05", "proxy-auth")]
    [InlineData("010800005F0A03343031", "proxy-auth")]
    [InlineData("01030100D9", "proxy-bad-answer")]
    public async Task ConnectRejectsInvalidOrUnauthorizedResponses(string response, string expected)
    {
        var bytes = Convert.FromHexString(response);
        using var stream = new MemoryStream(bytes);
        var fault = await Assert.ThrowsAsync<TransportProxyFault>(() =>
            QuicProxyProtocol.ReadConnectResponseAsync(stream, CancellationToken.None)).ConfigureAwait(false);
        Assert.Equal(expected, fault.Code);
    }

    [Theory]
    [InlineData("041208013301AB60374201C0000000C671706A01", true)]
    [InlineData("040908013301AB60374201", true)]
    [InlineData("04070801AB60374201", false)]
    [InlineData("040B080133013301AB60374201", false)]
    public async Task RequiresWebTransportSettingsAndRejectsDuplicateEntries(string settings, bool accepted)
    {
        var bytes = Convert.FromHexString(settings);
        using var stream = new MemoryStream(bytes);
        var result = QuicProxyProtocol.ReadSettingsAsync(stream, CancellationToken.None);
        if (accepted)
        {
            await result.ConfigureAwait(false);
        }
        else
        {
            var fault = await Assert.ThrowsAsync<TransportProxyFault>(() => result).ConfigureAwait(false);
            Assert.Equal("proxy-bad-answer", fault.Code);
        }
    }
}
