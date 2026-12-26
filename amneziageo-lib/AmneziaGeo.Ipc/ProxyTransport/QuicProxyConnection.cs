using System.Runtime.Versioning;
using System.Net;
using System.Net.Quic;
using System.Net.Security;
using System.Security.Authentication;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("windows")]
internal sealed class QuicProxyConnection : IAsyncDisposable
{
    private readonly QuicConnection _connection;
    private readonly List<QuicStream> _streams = [];
    private long _session;

    /// <summary>
    /// ctor
    /// </summary>
    private QuicProxyConnection(QuicConnection connection)
    {
        _connection = connection;
    }

    internal static async Task<QuicProxyConnection> OpenAsync(OfferedProxy proxy, IPAddress address, CancellationToken ct)
    {
        if (!OfferedProxyCatalog.Valid(proxy) || proxy.Transport != "quic")
        {
            throw new TransportProxyFault("bad-proxy");
        }

        if (!QuicProxyRuntime.IsAvailable)
        {
            throw new TransportProxyFault("proxy-platform-unsupported");
        }

        var tls = ProxyTls.Options(proxy.Tls.ServerName, proxy.Tls.Pin);
        tls.EnabledSslProtocols = SslProtocols.Tls13;
        tls.ApplicationProtocols = [new SslApplicationProtocol("h3")];
        var tlsFault = string.Empty;
        tls.RemoteCertificateValidationCallback = (_, certificate, chain, errors) =>
        {
            tlsFault = ProxyTls.Failure(certificate, chain, errors, proxy.Tls.Pin, proxy.Tls.ServerName);
            return tlsFault.Length == 0;
        };
        var options = new QuicClientConnectionOptions
        {
            RemoteEndPoint = new IPEndPoint(address, proxy.Port),
            DefaultStreamErrorCode = 0x102,
            DefaultCloseErrorCode = 0x100,
            MaxInboundBidirectionalStreams = 0,
            MaxInboundUnidirectionalStreams = 3,
            IdleTimeout = TimeSpan.FromSeconds(45),
            KeepAliveInterval = TimeSpan.FromSeconds(10),
            ClientAuthenticationOptions = tls,
        };

        var connection = await DialAsync(ct).ConfigureAwait(false);
        var session = new QuicProxyConnection(connection);
        try
        {
            await session.OpenSessionAsync(proxy, ct).ConfigureAwait(false);
            return session;
        }
        catch
        {
            await session.DisposeAsync().ConfigureAwait(false);
            throw;
        }

        async Task<QuicConnection> DialAsync(CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var pending = QuicConnection.ConnectAsync(options, token).AsTask();
            try
            {
                return await pending.WaitAsync(token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (token.IsCancellationRequested)
            {
                _ = CloseCancelledDialAsync(pending);
                throw;
            }
            catch (AuthenticationException ex)
            {
                var reason = tlsFault.Length == 0 ? "handshake" : tlsFault;
                throw new TransportProxyFault("proxy-tls", new("tls", reason), ex);
            }
        }
    }

    private static async Task CloseCancelledDialAsync(Task<QuicConnection> pending)
    {
        try
        {
            var connection = await pending.ConfigureAwait(false);
            await connection.DisposeAsync().ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (Exception ex)
        {
            System.Diagnostics.Trace.TraceWarning("Cancelled QUIC handshake ended with an error: {0}", ex);
        }
    }

    internal async Task<QuicStream> OpenDatagramsAsync(string host, int port, CancellationToken ct)
    {
        var stream = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
        _streams.Add(stream);
        var request = QuicProxyProtocol.OpenDatagrams(_session, host, port);
        await stream.WriteAsync(request, ct).ConfigureAwait(false);
        return stream;
    }

    private async Task OpenSessionAsync(OfferedProxy proxy, CancellationToken ct)
    {
        var control = await _connection.OpenOutboundStreamAsync(QuicStreamType.Unidirectional, ct).ConfigureAwait(false);
        _streams.Add(control);
        var preface = QuicProxyProtocol.ControlStream();
        await control.WriteAsync(preface, ct).ConfigureAwait(false);

        await ReadServerSettingsAsync(ct).ConfigureAwait(false);
        var connect = await _connection.OpenOutboundStreamAsync(QuicStreamType.Bidirectional, ct).ConfigureAwait(false);
        _streams.Add(connect);
        var request = QuicProxyProtocol.ConnectRequest(proxy);
        try
        {
            await connect.WriteAsync(request, ct).ConfigureAwait(false);
            await QuicProxyProtocol.ReadConnectResponseAsync(connect, ct).ConfigureAwait(false);
        }
        catch (QuicException ex) when (ex.QuicError == QuicError.ConnectionAborted && ex.ApplicationErrorCode == 0)
        {
            throw new TransportProxyFault("proxy-rejected", inner: ex);
        }

        _session = connect.Id;
    }

    private async Task ReadServerSettingsAsync(CancellationToken ct)
    {
        for (var index = 0; index < 3; index++)
        {
            var stream = await _connection.AcceptInboundStreamAsync(ct).ConfigureAwait(false);
            _streams.Add(stream);
            var type = await QuicProxyProtocol.ReadIntegerAsync(stream, ct).ConfigureAwait(false);
            if (type == 0)
            {
                await QuicProxyProtocol.ReadSettingsAsync(stream, ct).ConfigureAwait(false);
                return;
            }
        }

        throw new TransportProxyFault("proxy-bad-answer", new("settings", "missing-control-stream"));
    }

    internal static string FailureCode(Exception error)
    {
        if (error is TransportProxyFault fault)
        {
            return fault.Code;
        }

        if (error is QuicException { QuicError: QuicError.StreamAborted, ApplicationErrorCode: >= 0x52e4a40fa8db } reset)
        {
            var code = reset.ApplicationErrorCode.Value - 0x52e4a40fa8db;
            if (code - code / 31 is 400 or 403)
            {
                return "proxy-target-denied";
            }
        }

        return "proxy-no-answer";
    }

    public async ValueTask DisposeAsync()
    {
        await _connection.DisposeAsync().ConfigureAwait(false);
        foreach (var stream in _streams)
        {
            await stream.DisposeAsync().ConfigureAwait(false);
        }
    }
}
