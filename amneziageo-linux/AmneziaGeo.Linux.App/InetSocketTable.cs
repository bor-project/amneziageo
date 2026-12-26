using System.Buffers;
using System.Buffers.Binary;
using System.Runtime.InteropServices;

namespace AmneziaGeo.Linux.App;

internal static class InetSocketTable
{
    private const int Netlink = 16;
    private const int SockDatagram = 2;
    private const int CloseOnExec = 0x80000;
    private const int SockDiag = 4;
    private const int SocketLevel = 1;
    private const int ReceiveTimeout = 20;
    private const int MessageTruncated = 32;

    private const int HeaderSize = 16;
    private const int AddressSize = 12;
    private const int RequestSize = 56;
    private const int ReplySize = 72;
    private const ushort ByFamily = 20;
    private const ushort DumpRequest = 0x301;
    private const ushort DumpInterrupted = 0x10;
    private const ushort Error = 2;
    private const ushort Done = 3;
    private const ushort Overrun = 4;
    private const byte Ipv4 = 2;
    private const byte Ipv6 = 10;
    private const byte Tcp = 6;
    private const byte Udp = 17;
    private const byte Listening = 10;

    public static bool TryRead(bool dialedOnly, out HashSet<uint> peers)
    {
        peers = [];
        var handle = socket(Netlink, SockDatagram | CloseOnExec, SockDiag);
        if (handle < 0)
        {
            return false;
        }

        var pool = ArrayPool<byte>.Shared;
        var buffer = pool.Rent(32 * 1024);
        try
        {
            var timeout = new Timeval { Seconds = 0, Microseconds = 200_000 };
            var timeoutSize = 2 * IntPtr.Size;
            if (setsockopt(handle, SocketLevel, ReceiveTimeout, ref timeout, timeoutSize) != 0)
            {
                return false;
            }

            var tcp = new List<(uint Address, int Port)>();
            var listeners = new HashSet<int>();
            if (!ReadTable(handle, Ipv4, Tcp, 1, buffer, ReadTcp)
                || !ReadTable(handle, Ipv6, Tcp, 2, buffer, ReadTcp))
            {
                return false;
            }

            peers = dialedOnly
                ? tcp.Where(peer => !listeners.Contains(peer.Port)).Select(peer => peer.Address).ToHashSet()
                : tcp.Select(peer => peer.Address).ToHashSet();
            var addresses = peers;
            return ReadTable(handle, Ipv4, Udp, 3, buffer, ReadUdp)
                && ReadTable(handle, Ipv6, Udp, 4, buffer, ReadUdp);

            void ReadTcp(byte state, int port, uint address)
            {
                if (state == Listening)
                {
                    if (dialedOnly)
                    {
                        listeners.Add(port);
                    }
                }
                else if (address != 0)
                {
                    tcp.Add((address, port));
                }
            }

            void ReadUdp(byte state, int port, uint address)
            {
                if (address != 0)
                {
                    addresses.Add(address);
                }
            }
        }
        finally
        {
            close(handle);
            pool.Return(buffer);
        }
    }

    private static bool ReadTable(
        int handle,
        byte family,
        byte protocol,
        uint sequence,
        byte[] buffer,
        Action<byte, int, uint> add)
    {
        var request = new byte[HeaderSize + RequestSize];
        BinaryPrimitives.WriteUInt32LittleEndian(request, (uint)request.Length);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(4), ByFamily);
        BinaryPrimitives.WriteUInt16LittleEndian(request.AsSpan(6), DumpRequest);
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(8), sequence);
        request[HeaderSize] = family;
        request[HeaderSize + 1] = protocol;
        BinaryPrimitives.WriteUInt32LittleEndian(request.AsSpan(HeaderSize + 4), uint.MaxValue);

        var kernel = new byte[AddressSize];
        BinaryPrimitives.WriteUInt16LittleEndian(kernel, Netlink);
        if (sendto(handle, request, request.Length, 0, kernel, kernel.Length) != request.Length)
        {
            return false;
        }

        while (true)
        {
            var count = recv(handle, buffer, buffer.Length, MessageTruncated);
            if (count < HeaderSize || count > buffer.Length)
            {
                return false;
            }

            var remaining = buffer.AsSpan(0, (int)count);
            while (remaining.Length >= HeaderSize)
            {
                var size = (int)BinaryPrimitives.ReadUInt32LittleEndian(remaining);
                var kind = BinaryPrimitives.ReadUInt16LittleEndian(remaining[4..]);
                var flags = BinaryPrimitives.ReadUInt16LittleEndian(remaining[6..]);
                if (size < HeaderSize || size > remaining.Length || (flags & DumpInterrupted) != 0
                    || BinaryPrimitives.ReadUInt32LittleEndian(remaining[8..]) != sequence
                    || kind is Error or Overrun)
                {
                    return false;
                }

                var message = remaining[HeaderSize..size];
                if (kind == Done)
                {
                    return message.IsEmpty || (message.Length >= sizeof(int) && BinaryPrimitives.ReadInt32LittleEndian(message) == 0);
                }

                var padded = (size + 3) & ~3;
                if (kind != ByFamily || message.Length < ReplySize || message[0] != family || padded > remaining.Length)
                {
                    return false;
                }

                var port = BinaryPrimitives.ReadUInt16BigEndian(message[4..]);
                var address = Ipv4Address(family, message[24..40]);
                add(message[1], port, address);
                remaining = remaining[padded..];
            }

            if (!remaining.IsEmpty)
            {
                return false;
            }
        }
    }

    private static uint Ipv4Address(byte family, ReadOnlySpan<byte> remote)
    {
        if (family == Ipv4)
        {
            return BinaryPrimitives.ReadUInt32BigEndian(remote);
        }

        return BinaryPrimitives.ReadUInt64BigEndian(remote) == 0 && BinaryPrimitives.ReadUInt32BigEndian(remote[8..]) == 0xffff
            ? BinaryPrimitives.ReadUInt32BigEndian(remote[12..])
            : 0;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Timeval
    {
        public nint Seconds;
        public nint Microseconds;
    }

    [DllImport("libc")]
    private static extern int socket(int domain, int type, int protocol);

    [DllImport("libc")]
    private static extern int setsockopt(int handle, int level, int option, ref Timeval value, int size);

    [DllImport("libc")]
    private static extern nint sendto(int handle, byte[] request, nint length, int flags, byte[] address, int size);

    [DllImport("libc")]
    private static extern nint recv(int handle, byte[] buffer, nint length, int flags);

    [DllImport("libc")]
    private static extern int close(int handle);
}
