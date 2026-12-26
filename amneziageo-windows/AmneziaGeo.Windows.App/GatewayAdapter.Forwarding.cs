using System.Buffers;
using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class GatewayAdapter
{
    private const int TcpBuffer = 32 * 1024;
    private const int UdpBuffer = 65_507;
    private const int StandardHeader = 10;
    private const int NamedHeader = 20;
    private const int Connect = 1;
    private const int Associate = 3;
    private static readonly TimeSpan GreetingTimeout = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan DatagramTimeout = TimeSpan.FromMinutes(5);
    private readonly SemaphoreSlim _relayGate = new(1);
    private Relay? _sharedRelay;

    private async Task ForwardAsync(
        ulong flow,
        int protocol,
        Endpoint source,
        Endpoint destination,
        CancellationToken ct)
    {
        var pending = protocol == Udp && _guard is not null ? 1 : 0;
        try
        {
            if (protocol == Udp)
            {
                await ForwardDatagramsAsync(flow, source, destination, ReleasePending, ct).ConfigureAwait(false);
            }
            else
            {
                await ForwardStreamAsync(flow, source, destination, ct).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (ProxyRejectedException ex) when (_guard is not null && ex.Reply == 2)
        {
            _logger.LogDebug(ex, "Gateway proxy denied a flow");
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Gateway flow ended for protocol {Protocol} and port {Port}", protocol, destination.Port);
        }
        finally
        {
            NativeCloseFlow(flow);
            ReleasePending();
        }

        void ReleasePending()
        {
            if (Interlocked.Exchange(ref pending, 0) != 0)
            {
                _guard!.Release(source.Address, destination);
            }
        }
    }

    private async Task ForwardStreamAsync(ulong flow, Endpoint source, Endpoint destination, CancellationToken ct)
    {
        var namedSource = _named || _guard is not null ? source : (Endpoint?)null;
        var connection = await OpenProxyAsync(Connect, namedSource, destination, ct).ConfigureAwait(false);
        using var remote = connection.Control;
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upload = UploadStreamAsync(flow, remote, lifetime.Token);
        var download = DownloadStreamAsync(flow, remote, lifetime.Token);
        await FinishAsync(flow, upload, download, lifetime).ConfigureAwait(false);
    }

    private static async Task UploadStreamAsync(ulong flow, Stream remote, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(TcpBuffer);
        try
        {
            var bytes = buffer.AsMemory(0, TcpBuffer);
            while (!ct.IsCancellationRequested)
            {
                var chunk = await TransferAsync(flow, bytes).ConfigureAwait(false);
                if (chunk.Length <= 0)
                {
                    return;
                }

                var payload = bytes[..chunk.Length];
                await remote.WriteAsync(payload, ct).ConfigureAwait(false);
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private static async Task DownloadStreamAsync(ulong flow, Stream remote, CancellationToken ct)
    {
        var buffer = ArrayPool<byte>.Shared.Rent(TcpBuffer);
        try
        {
            var bytes = buffer.AsMemory(0, TcpBuffer);
            while (!ct.IsCancellationRequested)
            {
                var length = await remote.ReadAsync(bytes, ct).ConfigureAwait(false);
                if (length == 0)
                {
                    return;
                }

                var payload = bytes[..length];
                var written = await TransferAsync(flow, payload, write: true).ConfigureAwait(false);
                if (written.Length != length)
                {
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(buffer);
        }
    }

    private async Task ForwardDatagramsAsync(
        ulong flow,
        Endpoint source,
        Endpoint destination,
        Action answered,
        CancellationToken ct)
    {
        var relay = await GetRelayAsync(source, ct).ConfigureAwait(false);
        using var control = _named ? relay.Control : null;
        using var remote = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        var endpoint = relay.Endpoint ?? throw new IOException("Gateway proxy returned no datagram relay.");
        remote.Connect(endpoint);
        using var lifetime = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var upload = UploadDatagramsAsync(flow, remote, source, lifetime.Token);
        var download = DownloadDatagramsAsync(flow, remote, destination, answered, lifetime);
        await FinishAsync(flow, upload, download, lifetime).ConfigureAwait(false);
    }

    private static async Task FinishAsync(
        ulong flow,
        Task upload,
        Task download,
        CancellationTokenSource lifetime)
    {
        await Task.WhenAny(upload, download).ConfigureAwait(false);
        lifetime.Cancel();
        NativeCloseFlow(flow);
        try
        {
            await Task.WhenAll(upload, download).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (lifetime.IsCancellationRequested)
        {
        }
    }

    private async Task<Relay> GetRelayAsync(Endpoint source, CancellationToken ct)
    {
        if (_named)
        {
            return await OpenProxyAsync(Associate, source, default, ct).ConfigureAwait(false);
        }

        var ready = Volatile.Read(ref _sharedRelay);
        if (ready is not null)
        {
            return ready;
        }

        await _relayGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ready = Volatile.Read(ref _sharedRelay);
            if (ready is not null)
            {
                return ready;
            }

            ready = await OpenProxyAsync(Associate, null, default, ct).ConfigureAwait(false);
            Volatile.Write(ref _sharedRelay, ready);
            _ = WatchRelayAsync(ready, ct);
            return ready;
        }
        finally
        {
            _relayGate.Release();
        }
    }

    private async Task WatchRelayAsync(Relay relay, CancellationToken ct)
    {
        using var control = relay.Control;
        try
        {
            var buffer = new byte[1];
            while (await control.ReadAsync(buffer, ct).ConfigureAwait(false) > 0)
            {
            }
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
        }
        catch (Exception ex)
        {
            _logger.LogDebug(ex, "Gateway datagram relay closed");
        }
        finally
        {
            Interlocked.CompareExchange(ref _sharedRelay, null, relay);
        }
    }

    private async Task UploadDatagramsAsync(ulong flow, Socket remote, Endpoint source, CancellationToken ct)
    {
        const int uploadCapacity = 16 * 1024;
        var header = _guard is null ? StandardHeader : NamedHeader;
        var frame = ArrayPool<byte>.Shared.Rent(uploadCapacity);
        try
        {
            var payload = frame.AsMemory(header, uploadCapacity - header);
            while (!ct.IsCancellationRequested)
            {
                var packet = await TransferAsync(flow, payload).ConfigureAwait(false);
                if (packet.Length < 0)
                {
                    return;
                }

                if (_guard?.DropHop(packet.Peer.Address) == true)
                {
                    continue;
                }

                WriteDatagramHeader(frame, source, packet.Peer, header);
                var data = frame.AsMemory(0, header + packet.Length);
                var sent = await remote.SendAsync(data, SocketFlags.None, ct).ConfigureAwait(false);
                if (sent != data.Length)
                {
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private static void WriteDatagramHeader(Span<byte> buffer, Endpoint source, Endpoint destination, int size)
    {
        var header = buffer[..size];
        header.Clear();
        var offset = 0;
        if (size == NamedHeader)
        {
            "AGSR"u8.CopyTo(header);
            WriteEndpoint(header[4..], source);
            offset = 10;
        }

        header[offset + 3] = 1;
        WriteEndpoint(header[(offset + 4)..], destination);
    }

    private static async Task DownloadDatagramsAsync(
        ulong flow,
        Socket remote,
        Endpoint destination,
        Action answered,
        CancellationTokenSource lifetime)
    {
        var ct = lifetime.Token;
        var frame = ArrayPool<byte>.Shared.Rent(UdpBuffer);
        try
        {
            var buffer = frame.AsMemory(0, UdpBuffer);
            while (!ct.IsCancellationRequested)
            {
                lifetime.CancelAfter(DatagramTimeout);
                var length = await remote.ReceiveAsync(buffer, SocketFlags.None, ct).ConfigureAwait(false);
                if (length < StandardHeader || frame[2] != 0 || frame[3] != 1)
                {
                    continue;
                }

                var peer = ReadEndpoint(frame.AsSpan(4, 6));
                if (peer == destination)
                {
                    answered();
                }

                var payload = buffer[StandardHeader..length];
                var written = await TransferAsync(flow, payload, write: true, peer: peer).ConfigureAwait(false);
                if (written.Length != payload.Length)
                {
                    return;
                }
            }
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frame);
        }
    }

    private async Task<Relay> OpenProxyAsync(
        int command,
        Endpoint? source,
        Endpoint destination,
        CancellationToken ct)
    {
        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeout.CancelAfter(GreetingTimeout);
        var cancel = timeout.Token;
        var loopback = new IPEndPoint(IPAddress.Loopback, _proxyPort);
        var socket = new Socket(AddressFamily.InterNetwork, SocketType.Stream, ProtocolType.Tcp) { NoDelay = true };
        try
        {
            await socket.ConnectAsync(loopback, cancel).ConfigureAwait(false);
            var stream = new NetworkStream(socket, ownsSocket: true);
            var hello = BuildGreeting(source, destination);
            await stream.WriteAsync(hello, cancel).ConfigureAwait(false);
            var reply = new byte[4];
            var selection = reply.AsMemory(0, 2);
            await stream.ReadExactlyAsync(selection, cancel).ConfigureAwait(false);
            if (reply[0] != 5 || reply[1] != 0)
            {
                throw new IOException("Gateway proxy did not accept the local greeting.");
            }

            var request = new byte[StandardHeader];
            request[0] = 5;
            request[1] = (byte)command;
            request[3] = 1;
            WriteEndpoint(request.AsSpan(4), destination);
            await stream.WriteAsync(request, cancel).ConfigureAwait(false);
            await stream.ReadExactlyAsync(reply, cancel).ConfigureAwait(false);
            if (reply[0] != 5 || reply[1] != 0)
            {
                throw new ProxyRejectedException(reply[1]);
            }

            var address = await ReadRelayAsync(stream, reply[3], command, cancel).ConfigureAwait(false);
            return new Relay(stream, address);
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static byte[] BuildGreeting(Endpoint? source, Endpoint destination)
    {
        if (source is not { } address)
        {
            return [5, 1, 0];
        }

        var named = new byte[19];
        "AGSR"u8.CopyTo(named);
        WriteEndpoint(named.AsSpan(4), address);
        WriteEndpoint(named.AsSpan(10), destination);
        named[16] = 5;
        named[17] = 1;
        return named;
    }

    private static async Task<IPEndPoint?> ReadRelayAsync(
        Stream stream,
        byte family,
        int command,
        CancellationToken ct)
    {
        var length = family switch
        {
            1 => 4,
            4 => 16,
            3 => await ReadNameLengthAsync(stream, ct).ConfigureAwait(false),
            _ => throw new IOException("Gateway proxy returned an invalid address family.")
        };
        var address = new byte[length + 2];
        await stream.ReadExactlyAsync(address, ct).ConfigureAwait(false);
        if (command != Associate)
        {
            return null;
        }

        if (family != 1)
        {
            throw new IOException("Gateway proxy did not return a local IPv4 datagram relay.");
        }

        var endpoint = ReadEndpoint(address);
        const uint loopback = 0x7f000001;
        if (endpoint.Address != 0 && endpoint.Address != loopback || endpoint.Port == 0)
        {
            throw new IOException("Gateway proxy returned an invalid local datagram relay.");
        }

        return new IPEndPoint(IPAddress.Loopback, endpoint.Port);
    }

    private static async Task<int> ReadNameLengthAsync(Stream stream, CancellationToken ct)
    {
        var size = new byte[1];
        await stream.ReadExactlyAsync(size, ct).ConfigureAwait(false);
        return size[0];
    }

    private static void WriteEndpoint(Span<byte> buffer, Endpoint address)
    {
        BinaryPrimitives.WriteUInt32BigEndian(buffer, address.Address);
        BinaryPrimitives.WriteUInt16BigEndian(buffer[4..], address.Port);
    }

    private static Endpoint ReadEndpoint(ReadOnlySpan<byte> buffer)
    {
        var address = BinaryPrimitives.ReadUInt32BigEndian(buffer);
        var port = BinaryPrimitives.ReadUInt16BigEndian(buffer[4..]);
        return new Endpoint(address, port);
    }

    private sealed record Relay(NetworkStream Control, IPEndPoint? Endpoint);

    private sealed class ProxyRejectedException : IOException
    {
        internal byte Reply { get; }

        /// <summary>
        /// ctor
        /// </summary>
        internal ProxyRejectedException(byte reply) : base($"Gateway proxy refused the request ({reply}).")
        {
            Reply = reply;
        }
    }
}
