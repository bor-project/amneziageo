using System.Runtime.Versioning;
using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("windows")]
internal sealed class QuicProxySession : IProxyTransportSession
{
    private const int BatchLimit = 16 * 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly DatagramLoopback _udp;
    private readonly QuicProxyConnection _connection;
    private readonly QuicStream _stream;
    private readonly DatagramProxyStart _start;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private Task? _disposing;

    /// <summary>
    /// ctor
    /// </summary>
    private QuicProxySession(DatagramProxyStart start, QuicProxyConnection connection, QuicStream stream, DatagramLoopback udp)
    {
        _start = start;
        _connection = connection;
        _stream = stream;
        _udp = udp;
        LocalPort = udp.LocalPort;
        Exit = RunAsync();
    }

    public int LocalPort { get; }
    public Task<ProxyTransportExit> Exit { get; }

    internal static async Task<IProxyTransportSession> StartAsync(DatagramProxyStart start, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ConnectTimeout);
        var connection = default(QuicProxyConnection);
        var udp = default(DatagramLoopback);
        var ready = false;
        try
        {
            connection = await QuicProxyConnection.OpenAsync(start.Proxy.Record.Proxy, start.Address, budget.Token).ConfigureAwait(false);
            var stream = await connection.OpenDatagramsAsync(start.Proxy.TargetHost, start.Proxy.TargetPort, budget.Token).ConfigureAwait(false);
            udp = new DatagramLoopback();
            ct.ThrowIfCancellationRequested();
            var session = new QuicProxySession(start, connection, stream, udp);
            ready = true;
            return session;
        }
        catch (Exception ex) when (!ct.IsCancellationRequested && ex is QuicException or SocketException or OperationCanceledException)
        {
            var code = QuicProxyConnection.FailureCode(ex);
            throw new TransportProxyFault(code, inner: ex);
        }
        finally
        {
            if (!ready)
            {
                udp?.Dispose();
                if (connection is not null)
                {
                    await connection.DisposeAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task<ProxyTransportExit> RunAsync()
    {
        var ct = _stop.Token;
        var tasks = new[] { _udp.ReceiveAsync(BatchLimit, 1450, _start, "QUIC", ct), UploadAsync(ct), DownloadAsync(ct) };
        try
        {
            var first = await Task.WhenAny(tasks).ConfigureAwait(false);
            await first.ConfigureAwait(false);
            return new ProxyTransportExit(null, "proxy-no-answer");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProxyTransportExit(null, "");
        }
        catch (Exception ex)
        {
            _start.Warn("the QUIC proxy session stopped", ex);
            var code = QuicProxyConnection.FailureCode(ex);
            return new ProxyTransportExit(null, code);
        }
        finally
        {
            await _stop.CancelAsync().ConfigureAwait(false);
            _udp.Dispose();
            try
            {
                await Task.WhenAll(tasks).ConfigureAwait(false);
            }
            catch (Exception ex)
            {
                _start.Debug("QUIC proxy operations ended", ex);
            }

            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task UploadAsync(CancellationToken ct)
    {
        while (true)
        {
            var frames = await _udp.ReadAsync(ct).ConfigureAwait(false);
            await _stream.WriteAsync(frames, ct).ConfigureAwait(false);
        }
    }

    private async Task DownloadAsync(CancellationToken ct)
    {
        var buffer = new byte[BatchLimit];
        var buffered = 0;
        while (true)
        {
            var tail = buffer.AsMemory(buffered);
            var received = await _stream.ReadAsync(tail, ct).ConfigureAwait(false);
            if (received == 0)
            {
                throw new EndOfStreamException();
            }

            buffered += received;
            var consumed = 0;
            while (buffered - consumed >= sizeof(ushort))
            {
                var header = buffer.AsSpan(consumed);
                var length = BinaryPrimitives.ReadUInt16BigEndian(header);
                if (length is < 1 or > DatagramLoopback.MaxDatagram)
                {
                    throw new TransportProxyFault("proxy-bad-answer");
                }

                var frame = sizeof(ushort) + length;
                if (buffered - consumed < frame)
                {
                    break;
                }

                var packet = buffer.AsSpan(consumed + sizeof(ushort), length);
                _udp.Deliver(packet);
                consumed += frame;
            }

            buffered -= consumed;
            buffer.AsSpan(consumed, buffered).CopyTo(buffer);
        }
    }

    public ValueTask DisposeAsync()
    {
        lock (_disposeGate)
        {
            return new ValueTask(_disposing ??= StopAsync());
        }
    }

    private async Task StopAsync()
    {
        await _stop.CancelAsync().ConfigureAwait(false);
        await Exit.ConfigureAwait(false);
        _stop.Dispose();
    }
}
