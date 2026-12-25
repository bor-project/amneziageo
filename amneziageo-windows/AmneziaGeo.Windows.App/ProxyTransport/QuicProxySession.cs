using System.Buffers.Binary;
using System.Net;
using System.Net.Quic;
using System.Net.Sockets;
using System.Threading.Channels;
using System.Diagnostics;
using AmneziaGeo.Decl;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class QuicProxySession : IWindowsProxySession
{
    private const int MaxDatagram = 2048;
    private const int QueuePackets = 1024;
    private static readonly TimeSpan ConnectTimeout = TimeSpan.FromSeconds(15);

    private readonly Socket _udp;
    private readonly QuicProxyConnection _connection;
    private readonly QuicStream _stream;
    private readonly ProxyTransportStart _start;
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private readonly Channel<byte[]> _upload = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueuePackets)
    {
        SingleReader = true,
        SingleWriter = true,
    });
    private IPEndPoint? _peer;
    private Task? _disposing;

    /// <summary>
    /// ctor
    /// </summary>
    private QuicProxySession(ProxyTransportStart start, QuicProxyConnection connection, QuicStream stream, Socket udp)
    {
        _start = start;
        _connection = connection;
        _stream = stream;
        _udp = udp;
        LocalPort = ((IPEndPoint)_udp.LocalEndPoint!).Port;
        Exit = RunAsync();
    }

    public int LocalPort { get; }
    public Task<ProxyTransportExit> Exit { get; }

    internal static async Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(ConnectTimeout);
        var connection = default(QuicProxyConnection);
        var udp = default(Socket);
        var ready = false;
        try
        {
            connection = await QuicProxyConnection.OpenAsync(start.Proxy.Record.Proxy, start.Address, budget.Token).ConfigureAwait(false);
            var stream = await connection.OpenDatagramsAsync(start.Proxy.TargetHost, start.Proxy.TargetPort, budget.Token).ConfigureAwait(false);
            udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
            udp.ReceiveBufferSize = 2 * 1024 * 1024;
            var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
            udp.Bind(endpoint);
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
        var tasks = new[] { ReceiveAsync(ct), UploadAsync(ct), DownloadAsync(ct) };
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
            _start.Logger.LogWarning(ex, "{Name}: the QUIC proxy session stopped", _start.Name);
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
                _start.Logger.LogDebug(ex, "{Name}: QUIC proxy operations ended", _start.Name);
            }

            await _connection.DisposeAsync().ConfigureAwait(false);
        }
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[65536];
        var any = new IPEndPoint(IPAddress.Any, 0);
        var dropped = 0L;
        var droppedBytes = 0L;
        var lastPressure = 0L;
        while (true)
        {
            var received = await _udp.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any, ct).ConfigureAwait(false);
            var count = received.ReceivedBytes;
            if (count is < 1 or > MaxDatagram)
            {
                throw new TransportProxyFault("proxy-datagram-limit");
            }

            Volatile.Write(ref _peer, (IPEndPoint)received.RemoteEndPoint);
            var frame = GC.AllocateUninitializedArray<byte>(count + 2);
            BinaryPrimitives.WriteUInt16BigEndian(frame, (ushort)count);
            buffer.AsSpan(0, count).CopyTo(frame.AsSpan(2));
            if (!_upload.Writer.TryWrite(frame))
            {
                var now = Stopwatch.GetTimestamp();
                dropped++;
                droppedBytes += count;
                if (now - lastPressure >= Stopwatch.Frequency * 10)
                {
                    lastPressure = now;
                    _start.Logger.LogWarning("{Name}: QUIC proxy send queue dropped {Packets} UDP packets ({Bytes} bytes), capacity {Capacity} packets",
                        _start.Name, dropped, droppedBytes, QueuePackets);
                }
            }
        }
    }

    private async Task UploadAsync(CancellationToken ct)
    {
        await foreach (var frame in _upload.Reader.ReadAllAsync(ct).ConfigureAwait(false))
        {
            await _stream.WriteAsync(frame, ct).ConfigureAwait(false);
        }
    }

    private async Task DownloadAsync(CancellationToken ct)
    {
        var header = new byte[2];
        var buffer = new byte[MaxDatagram];
        while (true)
        {
            await _stream.ReadExactlyAsync(header, ct).ConfigureAwait(false);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header);
            var peer = Volatile.Read(ref _peer);
            if (length is < 1 or > MaxDatagram || peer is null)
            {
                throw new TransportProxyFault("proxy-bad-answer");
            }

            var packet = buffer.AsMemory(0, length);
            await _stream.ReadExactlyAsync(packet, ct).ConfigureAwait(false);
            await _udp.SendToAsync(packet, SocketFlags.None, peer, ct).ConfigureAwait(false);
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
