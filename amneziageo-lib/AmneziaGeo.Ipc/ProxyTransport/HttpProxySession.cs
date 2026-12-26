using System.Buffers.Binary;
using System.Diagnostics;
using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.ExceptionServices;
using System.Runtime.Versioning;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

[SupportedOSPlatform("linux")]
[SupportedOSPlatform("windows")]
internal sealed class HttpProxySession : IProxyTransportSession
{
    private const int MaxGetUpload = 4096;
    private const int MaxPostUpload = 32768;
    private const int MaxUploadWindow = 4;
    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan RecoveryBudget = TimeSpan.FromSeconds(45);

    private readonly DatagramLoopback _udp;
    private readonly HttpGetConnection _connection;
    private readonly DatagramProxyStart _start;
    private readonly string _session = Convert.ToHexStringLower(RandomNumberGenerator.GetBytes(16));
    private readonly CancellationTokenSource _stop = new();
    private readonly Lock _disposeGate = new();
    private Task? _disposing;
    private ulong _serverDrops;
    private long _lastServerPressure;
    private int _limit = MaxGetUpload;
    private int _window = 1;

    /// <summary>
    /// ctor
    /// </summary>
    private HttpProxySession(DatagramProxyStart start)
    {
        _start = start;
        var proxy = start.Proxy.Record.Proxy;
        _connection = new HttpGetConnection(proxy, (endpoint, ct) => DatagramProxyTransport.ConnectAsync(start.Address, endpoint.Port, ct));
        try
        {
            _udp = new DatagramLoopback();
        }
        catch
        {
            _connection.Dispose();
            _stop.Dispose();
            throw;
        }
    }

    public int LocalPort => _udp.LocalPort;
    public Task<ProxyTransportExit>? Exit { get; private set; }

    internal static async Task<IProxyTransportSession> StartAsync(DatagramProxyStart start, CancellationToken ct)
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
        var batchMicroseconds = _connection.Post ? 1600 : 1450;
        var tasks = new[] { _udp.ReceiveAsync(_limit, batchMicroseconds, _start, "HTTP", ct), UploadAsync(ct), DownloadAsync(ct) };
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
            _start.Warn("the HTTP proxy session stopped", ex);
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
                _start.Debug("HTTP proxy operations ended", ex);
            }

            _connection.Dispose();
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

            if (Sequence(reply) != ack + 1)
            {
                throw ProtocolFault();
            }

            DeliverFrames(reply.Body);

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
            _start.Warn($"HTTP proxy server dropped {packets} UDP packets, total {current}", null);
        }
    }

    private async Task UploadAsync(CancellationToken ct)
    {
        using var active = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var progress = new UploadProgress();
        var pending = new List<Task>(_window);
        var merged = new byte[_limit];
        var carry = default(byte[]);
        var carryOffset = 0;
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

                var frames = carry ?? await _udp.ReadAsync(active.Token).ConfigureAwait(false);
                var offset = carryOffset;
                var payload = MergeQueued(frames, offset, merged, out carry, out carryOffset);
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

    private byte[] MergeQueued(
        byte[] first,
        int offset,
        byte[] buffer,
        out byte[]? carry,
        out int carryOffset)
    {
        carry = null;
        carryOffset = 0;
        var length = first.Length - offset;
        if (_limit - length < sizeof(ushort) + 1 || !_udp.TryRead(out var next))
        {
            return offset == 0 ? first : first.AsSpan(offset).ToArray();
        }

        first.AsSpan(offset).CopyTo(buffer);
        do
        {
            var capacity = _limit - length;
            var count = next.Length <= capacity ? next.Length : FitFrames(next, capacity);
            var destination = buffer.AsSpan(length);
            next.AsSpan(0, count).CopyTo(destination);
            length += count;
            if (count != next.Length)
            {
                carry = next;
                carryOffset = count;
                break;
            }
        }
        while (_limit - length >= sizeof(ushort) + 1 && _udp.TryRead(out next));

        return buffer.AsSpan(0, length).ToArray();
    }

    private static int FitFrames(ReadOnlySpan<byte> frames, int capacity)
    {
        var offset = 0;
        while (offset < frames.Length)
        {
            var header = frames[offset..];
            var length = BinaryPrimitives.ReadUInt16BigEndian(header);
            var end = offset + sizeof(ushort) + length;
            if (end > capacity)
            {
                break;
            }

            offset = end;
        }

        return offset;
    }

    private async Task PushWindowAsync(
        ulong sequence,
        byte[] payload,
        UploadProgress progress,
        CancellationToken ct)
    {
        using var pending = CancellationTokenSource.CreateLinkedTokenSource(ct);
        pending.CancelAfter(RecoveryBudget);
        if (!progress.Register(sequence, pending))
        {
            return;
        }

        try
        {
            while (!progress.Acknowledged(sequence))
            {
                var ack = await PushAsync(sequence, payload, pending.Token).ConfigureAwait(false);
                progress.Acknowledge(sequence, ack);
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
            var cancellation = progress.Remove(sequence);
            if (cancellation is not null)
            {
                await cancellation.ConfigureAwait(false);
            }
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
        var started = Stopwatch.GetTimestamp();
        var delay = 1;
        while (true)
        {
            var remaining = RecoveryBudget - Stopwatch.GetElapsedTime(started);
            if (remaining <= TimeSpan.Zero)
            {
                throw new TransportProxyFault("proxy-no-answer");
            }

            try
            {
                using var attempt = CancellationTokenSource.CreateLinkedTokenSource(ct);
                var timeout = remaining < RequestTimeout ? remaining : RequestTimeout;
                attempt.CancelAfter(timeout);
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
                _start.Debug($"retrying HTTP proxy operation {operation}", ex);
                remaining = RecoveryBudget - Stopwatch.GetElapsedTime(started);
                if (remaining <= TimeSpan.Zero)
                {
                    throw new TransportProxyFault("proxy-no-answer", inner: ex);
                }

                var wait = TimeSpan.FromSeconds(delay);
                var retryDelay = remaining < wait ? remaining : wait;
                await Task.Delay(retryDelay, ct).ConfigureAwait(false);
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

    private void DeliverFrames(byte[] data)
    {
        if (data.Length == 0)
        {
            throw ProtocolFault();
        }

        var offset = 0;
        while (offset < data.Length)
        {
            if (data.Length - offset < sizeof(ushort))
            {
                throw ProtocolFault();
            }

            var header = data.AsSpan(offset);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header);
            offset += sizeof(ushort);
            if (length is < 1 or > DatagramLoopback.MaxDatagram || length > data.Length - offset)
            {
                throw ProtocolFault();
            }

            offset += length;
        }

        offset = 0;
        while (offset < data.Length)
        {
            var header = data.AsSpan(offset);
            var length = BinaryPrimitives.ReadUInt16BigEndian(header);
            offset += sizeof(ushort);
            var packet = data.AsSpan(offset, length);
            _udp.Deliver(packet);
            offset += length;
        }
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
        private readonly Dictionary<ulong, PendingUpload> _pending = new(MaxUploadWindow);
        private TaskCompletionSource? _changed;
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

        internal bool Register(ulong sequence, CancellationTokenSource stop)
        {
            lock (_gate)
            {
                if (_ack >= sequence)
                {
                    return false;
                }

                _pending.Add(sequence, new PendingUpload(stop));
                return true;
            }
        }

        internal Task? Remove(ulong sequence)
        {
            lock (_gate)
            {
                _pending.Remove(sequence, out var upload);
                return upload?.Cancellation;
            }
        }

        internal void Acknowledge(ulong sequence, ulong ack)
        {
            lock (_gate)
            {
                if (ack > _assigned)
                {
                    throw ProtocolFault();
                }

                if (ack <= _ack)
                {
                    return;
                }

                foreach (var (number, upload) in _pending)
                {
                    if (number != sequence && number > _ack && number <= ack)
                    {
                        upload.Cancellation = upload.Stop.CancelAsync();
                    }
                }

                _ack = ack;
                _changed?.TrySetResult();
                _changed = null;
            }
        }

        internal async Task WaitForChangeAsync(ulong observed, CancellationToken ct)
        {
            var signal = default(Task);
            lock (_gate)
            {
                if (_ack <= observed)
                {
                    _changed ??= new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
                    signal = _changed.Task;
                }
            }

            if (signal is not null)
            {
                try
                {
                    var interval = TimeSpan.FromMilliseconds(100);
                    await signal.WaitAsync(interval, ct).ConfigureAwait(false);
                }
                catch (TimeoutException)
                {
                }
            }
        }

        private sealed class PendingUpload
        {
            /// <summary>
            /// ctor
            /// </summary>
            internal PendingUpload(CancellationTokenSource stop)
            {
                Stop = stop;
            }

            internal CancellationTokenSource Stop { get; }
            internal Task? Cancellation { get; set; }
        }
    }
}
