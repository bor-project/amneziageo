using System.Buffers.Binary;
using System.Diagnostics;
using System.Diagnostics.CodeAnalysis;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Runtime.Versioning;
using System.Threading.Channels;
using AmneziaGeo.Decl;

namespace AmneziaGeo.Ipc;

internal sealed partial class DatagramLoopback : IDisposable
{
    internal const int MaxDatagram = 2048;
    private const int FrameHeader = sizeof(ushort);
    private const int QueuePackets = 1024;
    private const int MinDelayedDatagram = 256;
    private const short PollIn = 1;
    private const int InterruptedSystemCall = 4;
    private const int MicrosecondsPerSecond = 1_000_000;
    private static readonly long BurstGap = Stopwatch.Frequency / 500;

    private readonly Socket _socket = new(AddressFamily.InterNetwork, SocketType.Dgram, ProtocolType.Udp);
    private readonly Channel<Batch> _queue = Channel.CreateUnbounded<Batch>(new UnboundedChannelOptions
    {
        SingleReader = true,
        SingleWriter = true,
    });
    private IPEndPoint? _peer;
    private int _queuedPackets;

    /// <summary>
    /// ctor
    /// </summary>
    internal DatagramLoopback()
    {
        try
        {
            _socket.ReceiveBufferSize = 2 * 1024 * 1024;
            var endpoint = new IPEndPoint(IPAddress.Loopback, 0);
            _socket.Bind(endpoint);
            LocalPort = ((IPEndPoint)_socket.LocalEndPoint!).Port;
        }
        catch
        {
            _socket.Dispose();
            throw;
        }
    }

    internal int LocalPort { get; }

    internal Task ReceiveAsync(int limit, int batchMicroseconds, DatagramProxyStart start, string name, CancellationToken ct)
    {
        return Task.Factory.StartNew(() => Receive(limit, batchMicroseconds, start, name, ct), CancellationToken.None,
            TaskCreationOptions.LongRunning, TaskScheduler.Default);
    }

    internal async ValueTask<byte[]> ReadAsync(CancellationToken ct)
    {
        var batch = await _queue.Reader.ReadAsync(ct).ConfigureAwait(false);
        Interlocked.Add(ref _queuedPackets, -batch.Packets);
        return batch.Data;
    }

    internal bool TryRead([NotNullWhen(true)] out byte[]? buffer)
    {
        if (_queue.Reader.TryRead(out var batch))
        {
            Interlocked.Add(ref _queuedPackets, -batch.Packets);
            buffer = batch.Data;
            return true;
        }

        buffer = null;
        return false;
    }

    internal void Deliver(ReadOnlySpan<byte> packet)
    {
        var peer = Volatile.Read(ref _peer) ?? throw new TransportProxyFault("proxy-bad-answer");
        _socket.SendTo(packet, SocketFlags.None, peer);
    }

    public void Dispose() => _socket.Dispose();

    private void Receive(int limit, int batchMicroseconds, DatagramProxyStart start, string name, CancellationToken ct)
    {
        var input = new byte[65536];
        var output = new byte[limit];
        var from = new SocketAddress(AddressFamily.InterNetwork);
        var any = new IPEndPoint(IPAddress.Any, 0);
        var previousPeer = default(SocketAddress);
        var pending = 0;
        var lastArrival = 0L;
        var dropped = 0L;
        var droppedBytes = 0L;
        var lastPressure = 0L;

        try
        {
            while (true)
            {
                ct.ThrowIfCancellationRequested();
                var previousArrival = lastArrival;
                if (pending == 0)
                {
                    ReadDatagram();
                }

                var batchTicks = batchMicroseconds * Stopwatch.Frequency / MicrosecondsPerSecond;
                var busy = lastArrival - previousArrival <= BurstGap;
                var queueEmpty = Volatile.Read(ref _queuedPackets) == 0;
                var deadline = busy && queueEmpty && pending >= MinDelayedDatagram ? lastArrival + batchTicks : 0;
                var length = 0;
                var packets = 0;
                do
                {
                    var packetSize = pending + FrameHeader;
                    var header = output.AsSpan(length);
                    var datagramSize = (ushort)pending;
                    BinaryPrimitives.WriteUInt16BigEndian(header, datagramSize);
                    var payload = output.AsSpan(length + FrameHeader, pending);
                    input.AsSpan(0, pending).CopyTo(payload);
                    length += packetSize;
                    packets++;
                    pending = 0;
                    if (limit - length < FrameHeader + 1)
                    {
                        break;
                    }

                    var remaining = deadline - Stopwatch.GetTimestamp();
                    var mayWait = remaining > 0 && limit - length >= packetSize;
                    var microseconds = mayWait ? (int)(remaining * MicrosecondsPerSecond / Stopwatch.Frequency) : 0;
                    if (!WaitReadable(microseconds))
                    {
                        break;
                    }

                    ReadDatagram();
                }
                while (length + FrameHeader + pending <= limit);

                if (Interlocked.Add(ref _queuedPackets, packets) <= QueuePackets)
                {
                    var bytes = output.AsSpan(0, length).ToArray();
                    var batch = new Batch(bytes, packets);
                    _queue.Writer.TryWrite(batch);
                }
                else
                {
                    Interlocked.Add(ref _queuedPackets, -packets);
                    dropped += packets;
                    droppedBytes += length - packets * FrameHeader;
                    var now = Stopwatch.GetTimestamp();
                    if (now - lastPressure >= Stopwatch.Frequency * 10)
                    {
                        lastPressure = now;
                        start.Warn($"{name} proxy send queue dropped {dropped} UDP packets ({droppedBytes} bytes), capacity {QueuePackets} packets", null);
                    }
                }
            }
        }
        catch (Exception ex) when (ct.IsCancellationRequested && ex is SocketException or ObjectDisposedException)
        {
            ct.ThrowIfCancellationRequested();
            throw;
        }

        void ReadDatagram()
        {
            pending = _socket.ReceiveFrom(input.AsSpan(), SocketFlags.None, from);
            if (pending is < 1 or > MaxDatagram)
            {
                throw new TransportProxyFault("proxy-datagram-limit");
            }

            lastArrival = Stopwatch.GetTimestamp();
            if (!from.Equals(previousPeer))
            {
                var endpoint = (IPEndPoint)any.Create(from);
                previousPeer = endpoint.Serialize();
                Volatile.Write(ref _peer, endpoint);
            }
        }
    }

    private bool WaitReadable(int microseconds)
    {
        if (microseconds == 0 || !OperatingSystem.IsLinux() || IntPtr.Size != 8)
        {
            return _socket.Poll(microseconds, SelectMode.SelectRead);
        }

        return WaitLinux(_socket.SafeHandle, microseconds);
    }

    [SupportedOSPlatform("linux")]
    private static bool WaitLinux(SafeSocketHandle socket, int microseconds)
    {
        var retained = false;
        try
        {
            socket.DangerousAddRef(ref retained);
            var item = new PollItem
            {
                Descriptor = (int)socket.DangerousGetHandle(),
                Events = PollIn,
            };
            var timeout = new PollTimeout { Nanoseconds = (nint)microseconds * 1000 };
            var ready = Poll(ref item, 1, ref timeout, 0);
            if (ready >= 0)
            {
                return ready != 0;
            }

            var error = Marshal.GetLastPInvokeError();
            if (error == InterruptedSystemCall)
            {
                return false;
            }

            throw new SocketException(error);
        }
        finally
        {
            if (retained)
            {
                socket.DangerousRelease();
            }
        }
    }

    [LibraryImport("libc", EntryPoint = "ppoll", SetLastError = true)]
    private static partial int Poll(ref PollItem item, nuint count, ref PollTimeout timeout, nint signalMask);

    [StructLayout(LayoutKind.Sequential)]
    private struct PollItem
    {
        internal int Descriptor;
        internal short Events;
        internal short Returned;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollTimeout
    {
        internal nint Seconds;
        internal nint Nanoseconds;
    }

    private readonly record struct Batch(byte[] Data, int Packets);
}
