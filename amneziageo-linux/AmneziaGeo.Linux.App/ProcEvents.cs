using System.Buffers.Binary;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// Tells of every image the machine starts to run, from the process connector of the kernel, as it happens.
/// </summary>
internal sealed class ProcEvents : IDisposable
{
    private const int AfNetlink = 16;
    private const int SockDgram = 2;
    private const int NetlinkConnector = 11;
    private const int AddressBytes = 12;
    private const int GroupsOffset = 8;
    private const uint CnIdxProc = 1;
    private const uint CnValProc = 1;
    private const uint ListenOp = 1;
    private const int NlmsgError = 2;
    private const int NlmsgDone = 3;
    private const int NlmsgOverrun = 4;
    private const int Interrupted = 4;
    private const int NoBufferSpace = 105;
    private const int MessageTruncated = 32;
    private const int CloseOnExec = 0x80000;
    private const short PollIn = 1;
    private const uint EventExit = 0x80000000;
    private const uint EventExec = 2;
    private const int NlmsgHeaderBytes = 16;
    private const int ConnectorHeaderBytes = 20;
    private const int ConnectorLengthOffset = 16;
    private const int EventDataOffset = 16;
    private const int DatagramBytes = 8192;

    private readonly Action<int> _executed;
    private readonly Action<int> _exited;
    private readonly Action _missed;
    private readonly Action _closed;
    private readonly AgentLogger<ProcEvents> _logger;
    private readonly int _socket;
    private readonly int _stop;
    private readonly Thread _reader;
    private volatile bool _disposed;

    /// <summary>
    /// ctor
    /// </summary>
    private ProcEvents(
        int handle,
        int stop,
        Action<int> executed,
        Action<int> exited,
        Action missed,
        Action closed,
        AgentLog log)
    {
        _socket = handle;
        _stop = stop;
        _executed = executed;
        _exited = exited;
        _missed = missed;
        _closed = closed;
        _logger = new AgentLogger<ProcEvents>(log, "apps");
        _reader = new Thread(Read) { IsBackground = true, Name = "proc-events" };
    }

    /// <summary>
    /// Subscribes to the exec events; null when the kernel offers no process connector or refuses the subscription.
    /// </summary>
    public static ProcEvents? TryListen(
        Action<int> executed,
        Action<int> exited,
        Action missed,
        Action closed,
        AgentLog log)
    {
        var handle = socket(AfNetlink, SockDgram, NetlinkConnector);
        if (handle < 0)
        {
            log.Warn("apps", "the kernel offers no process connector here, so an application shorter than a scan of the process table may miss its rule");
            return null;
        }

        var address = new byte[AddressBytes];
        BinaryPrimitives.WriteUInt16LittleEndian(address, AfNetlink);
        BinaryPrimitives.WriteUInt32LittleEndian(address.AsSpan(GroupsOffset), CnIdxProc);
        var subscription = Subscription();
        if (bind(handle, address, address.Length) < 0 || send(handle, subscription, subscription.Length, 0) < 0)
        {
            close(handle);
            log.Warn("apps", "the process connector refused the subscription, so an application shorter than a scan of the process table may miss its rule");
            return null;
        }

        var stop = eventfd(0, CloseOnExec);
        if (stop < 0)
        {
            close(handle);
            log.Warn("apps", "the process connector wake descriptor could not be opened");
            return null;
        }

        var events = new ProcEvents(handle, stop, executed, exited, missed, closed, log);
        events._reader.Start();
        return events;
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        var signal = 1UL;
        while (write(_stop, ref signal, sizeof(ulong)) < 0 && Marshal.GetLastPInvokeError() == Interrupted)
        {
        }

        _reader.Join();
        close(_socket);
        close(_stop);
    }

    // The netlink message that asks the connector for the process events.
    private static byte[] Subscription()
    {
        var message = new byte[NlmsgHeaderBytes + ConnectorHeaderBytes + sizeof(uint)];
        BinaryPrimitives.WriteUInt32LittleEndian(message, (uint)message.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(message.AsSpan(sizeof(uint)), NlmsgDone);
        var body = message.AsSpan(NlmsgHeaderBytes);
        BinaryPrimitives.WriteUInt32LittleEndian(body, CnIdxProc);
        BinaryPrimitives.WriteUInt32LittleEndian(body[sizeof(uint)..], CnValProc);
        BinaryPrimitives.WriteUInt16LittleEndian(body[ConnectorLengthOffset..], sizeof(uint));
        BinaryPrimitives.WriteUInt32LittleEndian(body[ConnectorHeaderBytes..], ListenOp);
        return message;
    }

    private void Read()
    {
        var buffer = new byte[DatagramBytes];
        PollFd[] sockets = [new PollFd { Handle = _socket, Events = PollIn }, new PollFd { Handle = _stop, Events = PollIn }];
        try
        {
            while (!_disposed)
            {
                if (poll(sockets, 2, -1) < 0)
                {
                    if (Marshal.GetLastPInvokeError() == Interrupted)
                    {
                        continue;
                    }

                    return;
                }

                if (_disposed || sockets[1].Returned != 0)
                {
                    return;
                }

                var read = (int)recv(_socket, buffer, buffer.Length, MessageTruncated);
                if (read < 0)
                {
                    var error = Marshal.GetLastPInvokeError();
                    if (error == NoBufferSpace)
                    {
                        _missed();
                        continue;
                    }

                    if (error == Interrupted)
                    {
                        continue;
                    }

                    return;
                }

                if (read > buffer.Length)
                {
                    _missed();
                    continue;
                }

                var datagram = buffer.AsSpan(0, read);
                if (read == 0 || !Dispatch(datagram))
                {
                    return;
                }
            }
        }
        finally
        {
            if (!_disposed)
            {
                _closed();
            }
        }
    }

    private bool Dispatch(ReadOnlySpan<byte> datagram)
    {
        var offset = 0;
        while (datagram.Length - offset >= NlmsgHeaderBytes)
        {
            var length = (int)BinaryPrimitives.ReadUInt32LittleEndian(datagram[offset..]);
            if (length < NlmsgHeaderBytes || length > datagram.Length - offset)
            {
                _missed();
                break;
            }

            var kind = BinaryPrimitives.ReadUInt16LittleEndian(datagram[(offset + sizeof(uint))..]);
            var body = datagram.Slice(offset + NlmsgHeaderBytes, length - NlmsgHeaderBytes);
            if (kind == NlmsgOverrun)
            {
                _missed();
            }
            else if (kind == NlmsgError && (body.Length < sizeof(int) || BinaryPrimitives.ReadInt32LittleEndian(body) != 0))
            {
                return false;
            }
            else if (kind == NlmsgDone && !Report(body))
            {
                return false;
            }

            offset += (length + 3) & ~3;
        }

        return true;
    }

    private bool Report(ReadOnlySpan<byte> message)
    {
        if (message.Length < ConnectorHeaderBytes + EventDataOffset + sizeof(int)
            || BinaryPrimitives.ReadUInt32LittleEndian(message) != CnIdxProc
            || BinaryPrimitives.ReadUInt32LittleEndian(message[sizeof(uint)..]) != CnValProc)
        {
            return true;
        }

        var reported = message[ConnectorHeaderBytes..];
        var kind = BinaryPrimitives.ReadUInt32LittleEndian(reported);
        if (kind == 0)
        {
            return BinaryPrimitives.ReadUInt32LittleEndian(reported[EventDataOffset..]) == 0;
        }

        if (kind is not (EventExec or EventExit) || reported.Length < EventDataOffset + (2 * sizeof(int)))
        {
            return true;
        }

        var thread = BinaryPrimitives.ReadInt32LittleEndian(reported[EventDataOffset..]);
        var process = BinaryPrimitives.ReadInt32LittleEndian(reported[(EventDataOffset + sizeof(int))..]);
        if (thread == process)
        {
            try
            {
                if (kind == EventExec)
                {
                    _executed(process);
                }
                else
                {
                    _exited(process);
                }
            }
            catch (Exception ex)
            {
                _logger.LogWarning(ex, "Updating the application group failed");
                _missed();
            }
        }

        return true;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct PollFd
    {
        public int Handle;
        public short Events;
        public short Returned;
    }

    [DllImport("libc", SetLastError = true)]
    private static extern int eventfd(uint initial, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint write(int handle, ref ulong buffer, nuint bytes);

    [DllImport("libc", SetLastError = true)]
    private static extern int poll([In, Out] PollFd[] sockets, nuint count, int timeout);

    [DllImport("libc", SetLastError = true)]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport("libc", SetLastError = true)]
    private static extern int bind(int handle, byte[] address, int length);

    [DllImport("libc", SetLastError = true)]
    private static extern nint send(int handle, byte[] buffer, nint length, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern nint recv(int handle, byte[] buffer, nint length, int flags);

    [DllImport("libc", SetLastError = true)]
    private static extern int close(int handle);
}
