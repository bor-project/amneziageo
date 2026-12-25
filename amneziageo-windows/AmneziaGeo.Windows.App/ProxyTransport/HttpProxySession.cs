using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Channels;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed class HttpProxySession : IWindowsProxySession
{
    private const int MaxDatagram = 2048;
    private const int MaxGetUpload = 4096;
    private const int MaxPostUpload = 32768;
    private const int MaxUploadWindow = 4;
    private const int QueuePackets = 1024;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(45);

    private readonly Socket _udp;
    private readonly HttpGetConnection _connection;
    private readonly ProxyTransportStart _start;
    private readonly string _session = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private readonly Channel<byte[]> _upload = Channel.CreateBounded<byte[]>(new BoundedChannelOptions(QueuePackets)
    {
        SingleReader = true,
        SingleWriter = true,
    });
    private IPEndPoint? _peer;
    private Task? _disposing;
    private long _drops;
    private long _dropBytes;
    private long _lastPressure;
    private ulong _serverDrops;
    private long _lastServerPressure;
    private int _limit = MaxGetUpload;
    private int _window = 1;

    /// <summary>
    /// ctor
    /// </summary>
    private HttpProxySession(ProxyTransportStart start)
    {
        _start = start;
        var proxy = start.Proxy.Record.Proxy;
        _connection = new HttpGetConnection(proxy, (endpoint, ct) => HttpProxyTransport.ConnectAsync(start.Address, endpoint.Port, ct));
        _udp = new Socket(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
        try
        {
            _udp.ReceiveBufferSize = 2 * 1024 * 1024;
            var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
            _udp.Bind(endpoint);
            LocalPort = ((IPEndPoint)_udp.LocalEndPoint!).Port;
        }
        catch
        {
            _udp.Dispose();
            _connection.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    public int LocalPort { get; }
    public Task<ProxyTransportExit>? Exit { get; private set; }

    internal static async Task<IWindowsProxySession> StartAsync(ProxyTransportStart start, CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var session = new HttpProxySession(start);
        try
        {
            var query = new Dictionary<string, string>
            {
                ["host"] = start.Proxy.TargetHost,
                ["port"] = start.Proxy.TargetPort.ToString(CultureInfo.InvariantCulture),
                ["caps"] = "1",
            };
            var opened = await session.SendAsync("open", query, [], ct).ConfigureAwait(false);
            session.ReadCapabilities(opened.Body);
            ct.ThrowIfCancellationRequested();
            session.Exit = session.RunAsync();
            return session;
        }
        catch
        {
            var disposal = session.DisposeAsync();
            await disposal.ConfigureAwait(false);
            throw;
        }
    }

    private async Task<ProxyTransportExit> RunAsync()
    {
        var ct = _stop.Token;
        var tasks = new[] { ReceiveAsync(ct), UploadAsync(ct), DownloadAsync(ct) };
        try
        {
            var ended = await Task.WhenAny(tasks).ConfigureAwait(false);
            await ended.ConfigureAwait(false);
            return new ProxyTransportExit(null, "proxy-no-answer");
        }
        catch (OperationCanceledException) when (ct.IsCancellationRequested)
        {
            return new ProxyTransportExit(null, "");
        }
        catch (Exception ex)
        {
            _start.Logger.LogWarning(ex, "{Name}: the HTTP proxy session stopped", _start.Name);
            return new ProxyTransportExit(null, FaultOf(ex)?.Code ?? "proxy-no-answer");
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
                _start.Logger.LogDebug(ex, "{Name}: HTTP proxy operations ended", _start.Name);
            }

            _connection.Dispose();
        }
    }

    private async Task ReceiveAsync(CancellationToken ct)
    {
        var buffer = new byte[65536];
        var any = new IPEndPoint(IPAddress.Any, 0);
        while (true)
        {
            var received = await _udp.ReceiveFromAsync(buffer.AsMemory(), SocketFlags.None, any, ct).ConfigureAwait(false);
            if (received.ReceivedBytes is < 1 or > MaxDatagram)
            {
                throw new TransportProxyFault("proxy-datagram-limit");
            }

            Volatile.Write(ref _peer, (IPEndPoint)received.RemoteEndPoint);
            var packet = buffer.AsSpan(0, received.ReceivedBytes).ToArray();
            if (!_upload.Writer.TryWrite(packet))
            {
                _drops++;
                _dropBytes += packet.Length;
                var now = Stopwatch.GetTimestamp();
                if (now - _lastPressure >= Stopwatch.Frequency * 10)
                {
                    _lastPressure = now;
                    _start.Logger.LogWarning("{Name}: HTTP proxy send queue dropped {Packets} UDP packets ({Bytes} bytes), capacity {Capacity} packets",
                        _start.Name, _drops, _dropBytes, QueuePackets);
                }
            }
        }
    }

    private async Task DownloadAsync(CancellationToken ct)
    {
        var ack = 0UL;
        while (true)
        {
            var query = new Dictionary<string, string> { ["ack"] = ack.ToString(CultureInfo.InvariantCulture) };
            var reply = await SendAsync("pull", query, [], ct).ConfigureAwait(false);
            ReportServerPressure(reply.Dropped);
            if (reply.Status == 204)
            {
                if (Sequence(reply) != ack || reply.Body.Length != 0)
                {
                    throw ProtocolFault();
                }

                continue;
            }

            var peer = Volatile.Read(ref _peer);
            if (peer is null || Sequence(reply) != ack + 1)
            {
                throw ProtocolFault();
            }

            var packets = Frames(reply.Body);
            foreach (var packet in packets)
            {
                await _udp.SendToAsync(packet, SocketFlags.None, peer, ct).ConfigureAwait(false);
            }

            ack++;
        }
    }

    private void ReportServerPressure(string dropped)
    {
        if (dropped.Length == 0)
        {
            return;
        }

        if (!ulong.TryParse(dropped, NumberStyles.None, CultureInfo.InvariantCulture, out var current))
        {
            throw ProtocolFault();
        }

        var now = Stopwatch.GetTimestamp();
        if (current > _serverDrops && now - _lastServerPressure >= Stopwatch.Frequency * 10)
        {
            var packets = current - _serverDrops;
            _serverDrops = current;
            _lastServerPressure = now;
            _start.Logger.LogWarning("{Name}: HTTP proxy server dropped {Packets} UDP packets, total {Total}", _start.Name, packets, current);
        }
    }

    private async Task UploadAsync(CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = new UploadProgress();
        var pending = new List<Task>(_window);
        var reader = _upload.Reader;
        var carried = default(byte[]);
        var failed = new TaskCompletionSource<Exception>(TaskCreationOptions.RunContinuationsAsynchronously);
        try
        {
            for (var sequence = 1UL; sequence < ulong.MaxValue; sequence++)
            {
                pending.RemoveAll(task => task.IsCompletedSuccessfully);
                if (pending.Count == _window)
                {
                    var first = await Task.WhenAny(pending).WaitAsync(active.Token).ConfigureAwait(false);
                    await first.ConfigureAwait(false);
                    pending.Remove(first);
                }

                var packet = carried ?? await reader.ReadAsync(active.Token).ConfigureAwait(false);
                var (payload, next) = Batch(packet, reader);
                carried = next;
                progress.Assign(sequence);
                var worker = UploadOneAsync(sequence, payload);
                pending.Add(worker);
            }

            throw ProtocolFault();
        }
        catch (OperationCanceledException) when (failed.Task.IsCompletedSuccessfully && !ct.IsCancellationRequested)
        {
            var error = await failed.Task.ConfigureAwait(false);
            ExceptionDispatchInfo.Throw(error);
        }
        finally
        {
            await active.CancelAsync().ConfigureAwait(false);
            await Task.WhenAll(pending).ConfigureAwait(false);
        }

        async Task UploadOneAsync(ulong sequence, byte[] payload)
        {
            try
            {
                if (_window == 1)
                {
                    var ack = await PushAsync(sequence, payload, active.Token).ConfigureAwait(false);
                    if (ack != sequence)
                    {
                        throw ProtocolFault();
                    }
                }
                else
                {
                    await PushWindowAsync(sequence, payload, progress, active.Token).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (active.IsCancellationRequested)
            {
            }
            catch (Exception ex)
            {
                if (failed.TrySetResult(ex))
                {
                    await active.CancelAsync().ConfigureAwait(false);
                }
            }
        }
    }

    private async Task PushWindowAsync(
        ulong sequence,
        byte[] payload,
        UploadProgress progress,
        CancellationToken ct)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pending.CancelAfter(RecoveryBudget);
        var acknowledged = progress.WaitForAsync(sequence, pending);
        try
        {
            while (!progress.Acknowledged(sequence))
            {
                var ack = await PushAsync(sequence, payload, pending.Token).ConfigureAwait(false);
                progress.Acknowledge(ack);
                if (!progress.Acknowledged(sequence))
                {
                    await progress.WaitForChangeAsync(ack, pending.Token).ConfigureAwait(false);
                }
            }
        }
        catch (OperationCanceledException) when (progress.Acknowledged(sequence))
        {
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            throw new TransportProxyFault("proxy-no-answer", inner: ex);
        }
        finally
        {
            await pending.CancelAsync().ConfigureAwait(false);
            await acknowledged.ConfigureAwait(false);
        }
    }

    private async Task<ulong> PushAsync(ulong sequence, byte[] payload, CancellationToken ct)
    {
        var query = new Dictionary<string, string> { ["seq"] = sequence.ToString(CultureInfo.InvariantCulture) };
        var reply = await SendAsync("push", query, payload, ct).ConfigureAwait(false);
        return Sequence(reply);
    }

    private async Task<HttpGetConnection.Reply> SendAsync(
        string operation,
        Dictionary<string, string> query,
        byte[] payload,
        CancellationToken ct)
    {
        query["s"] = _session;
        query["op"] = operation;
        using var budget = CancellationTokenSource.CreateLinkedTokenSource(ct);
        budget.CancelAfter(RecoveryBudget);
        var delay = 1;
        while (true)
        {
            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(budget.Token);
                attempt.CancelAfter(RequestTimeout);
                await _connection.AuthenticateAsync(attempt.Token).ConfigureAwait(false);
                var reply = await _connection.SendAsync(_connection.BasePath, query, payload, operation, attempt.Token).ConfigureAwait(false);
                var transient = reply.Fault switch
                {
                    "" => TransportProxyProbes.TransientStatus(reply.Status),
                    "clock" or "replay" => reply.Status == 409,
                    "busy" => reply.Status == 503,
                    _ => false,
                };
                if (transient)
                {
                    throw new TransportProxyFault("proxy-unavailable");
                }

                if (reply.Fault.Length != 0 || reply.Status is not (200 or 204))
                {
                    var code = reply.Status is 401 or 403 ? "proxy-auth" : "proxy-bad-answer";
                    throw new TransportProxyFault(code);
                }

                return reply;
            }
            catch (Exception ex) when (!ct.IsCancellationRequested && Retryable(ex))
            {
                _start.Logger.LogDebug(ex, "{Name}: retrying HTTP proxy operation {Operation}", _start.Name, operation);
                try
                {
                    var wait = TimeSpan.FromSeconds(delay);
                    await Task.Delay(wait, budget.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException timeout) when (!ct.IsCancellationRequested)
                {
                    throw new TransportProxyFault("proxy-no-answer", inner: timeout);
                }

                delay = Math.Min(delay * 2, 5);
            }
            catch (HttpRequestException ex)
            {
                var fault = FaultOf(ex);
                throw new TransportProxyFault(fault?.Code ?? "proxy-bad-answer", fault?.Diagnostic, ex);
            }
        }
    }

    private static bool Retryable(Exception error) => FaultOf(error) is { } fault
        ? fault.Code == "proxy-unavailable"
        : error is OperationCanceledException or SocketException or EndOfStreamException
            or HttpRequestException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded }
            or HttpIOException { HttpRequestError: HttpRequestError.ConnectionError or HttpRequestError.ResponseEnded };

    private static TransportProxyFault? FaultOf(Exception error)
    {
        for (var cause = error; cause is not null; cause = cause.InnerException)
        {
            if (cause is TransportProxyFault fault)
            {
                return fault;
            }
        }

        return null;
    }

    private (byte[] Batch, byte[]? Next) Batch(byte[] first, ChannelReader<byte[]> reader)
    {
        var packets = new List<byte[]> { first };
        var length = first.Length + 2;
        var carried = default(byte[]);
        while (length + 3 <= _limit && reader.TryRead(out var packet))
        {
            var size = packet.Length + 2;
            if (length + size > _limit)
            {
                carried = packet;
                break;
            }

            packets.Add(packet);
            length += size;
        }

        var bytes = GC.AllocateUninitializedArray<byte>(length);
        var offset = 0;
        foreach (var packet in packets)
        {
            BinaryPrimitives.WriteUInt16BigEndian(bytes.AsSpan(offset), checked((ushort)packet.Length));
            offset += 2;
            packet.CopyTo(bytes, offset);
            offset += packet.Length;
        }

        return (bytes, carried);
    }

    private static List<ReadOnlyMemory<byte>> Frames(byte[] data)
    {
        if (data.Length == 0)
        {
            throw ProtocolFault();
        }

        var packets = new List<ReadOnlyMemory<byte>>();
        var offset = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < 2)
            {
                throw ProtocolFault();
            }

            var length = BinaryPrimitives.ReadUInt16BigEndian(data.AsSpan(offset));
            offset += 2;
            if (length is < 1 or > MaxDatagram || length > data.Length - offset)
            {
                throw ProtocolFault();
            }

            packets.Add(data.AsMemory(offset, length));
            offset += length;
        }

        return packets;
    }

    private static ulong Sequence(HttpGetConnection.Reply reply) =>
        ulong.TryParse(reply.Sequence, NumberStyles.None, CultureInfo.InvariantCulture, out var value) ? value : throw ProtocolFault();

    private void ReadCapabilities(byte[] data)
    {
        if (data.Length == 0)
        {
            return;
        }

        if (data.Length > 1024)
        {
            throw ProtocolFault();
        }

        try
        {
            var capabilities = JsonSerializer.Deserialize<Capabilities>(data);
            if (capabilities is not { Version: 1, MaxPostBytes: >= MaxGetUpload and <= MaxPostUpload, UploadWindow: >= 1 and <= MaxUploadWindow })
            {
                throw ProtocolFault();
            }

            _limit = _connection.Post ? capabilities.MaxPostBytes : MaxGetUpload;
            _window = capabilities.UploadWindow;
        }
        catch (JsonException ex)
        {
            throw new TransportProxyFault("proxy-bad-answer", inner: ex);
        }
    }

    private static TransportProxyFault ProtocolFault() => new("proxy-bad-answer");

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
        if (Exit is { } exit)
        {
            await exit.ConfigureAwait(false);
        }
        else
        {
            _udp.Dispose();
            _connection.Dispose();
        }

        _stop.Dispose();
    }

    [JsonUnmappedMemberHandling(JsonUnmappedMemberHandling.Disallow)]
    private sealed record Capabilities(
        [property: JsonPropertyName("version")] int Version,
        [property: JsonPropertyName("maxPostBytes")] int MaxPostBytes,
        [property: JsonPropertyName("uploadWindow")] int UploadWindow);

    private sealed class UploadProgress
    {
        private readonly Lock _gate = new();
        private TaskCompletionSource _changed = new(TaskCreationOptions.RunContinuationsAsynchronously);
        private ulong _assigned;
        private ulong _ack;

        internal void Assign(ulong sequence)
        {
            lock (_gate)
            {
                _assigned = sequence;
            }
        }

        internal bool Acknowledged(ulong sequence)
        {
            lock (_gate)
            {
                return _ack >= sequence;
            }
        }

        internal void Acknowledge(ulong ack)
        {
            lock (_gate)
            {
                if (ack > _assigned)
                {
                    throw ProtocolFault();
                }

                if (ack > _ack)
                {
                    _ack = ack;
                    _changed.TrySetResult();
                    _changed = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                }
            }
        }

        internal async Task WaitForChangeAsync(ulong observed, CancellationToken ct)
        {
            var signal = default(Task);
            lock (_gate)
            {
                if (_ack <= observed)
                {
                    signal = _changed.Task;
                }
            }

            if (signal is not null)
            {
                var interval = TimeSpan.FromMilliseconds(100);
                var retry = Task.Delay(interval, ct);
                await Task.WhenAny(signal, retry).ConfigureAwait(false);
                ct.ThrowIfCancellationRequested();
            }
        }

        internal async Task WaitForAsync(ulong sequence, CancellationTokenSource pending)
        {
            var ct = pending.Token;
            try
            {
                while (true)
                {
                    var signal = default(Task);
                    lock (_gate)
                    {
                        if (_ack < sequence)
                        {
                            signal = _changed.Task;
                        }
                    }

                    if (signal is null)
                    {
                        await pending.CancelAsync().ConfigureAwait(false);
                        return;
                    }

                    await signal.WaitAsync(ct).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
            }
        }
    }
}
