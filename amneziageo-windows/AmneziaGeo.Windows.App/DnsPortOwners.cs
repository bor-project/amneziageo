using System.Buffers.Binary;
using System.ComponentModel;
using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed record DnsPortOwner(int ProcessId, string? Name, IPEndPoint LocalEndpoint)
{
    internal string Diagnostic => $"{LocalEndpoint} PID {ProcessId} ({Name ?? "unknown"})";
}

/// <summary>
/// Reads owners of local DNS sockets.
/// </summary>
internal static class DnsPortOwners
{
    private const int TcpTableOwnerPidListener = 3;
    private const int UdpTableOwnerPid = 1;
    private const int ErrorInsufficientBuffer = 122;
    private const int AfInet = 2;
    private const int AfInet6 = 23;
    private const int MaxTableSize = 8 * 1024 * 1024;

    public static IReadOnlyList<DnsPortOwner> Find(IPEndPoint endpoint, ProtocolType protocol, ILogger logger)
    {
        if (!OperatingSystem.IsWindows())
        {
            return [];
        }

        var family = endpoint.AddressFamily == AddressFamily.InterNetworkV6 ? AfInet6 : AfInet;
        var size = 0;
        var status = ReadTable(IntPtr.Zero, ref size, family, protocol);
        for (var attempt = 0; status == ErrorInsufficientBuffer && size is >= sizeof(int) and <= MaxTableSize && attempt < 3; attempt++)
        {
            var capacity = size;
            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                var observedAt = DateTime.UtcNow;
                status = ReadTable(buffer, ref size, family, protocol);
                if (status == 0 && size >= sizeof(int) && size <= capacity)
                {
                    var table = new byte[size];
                    Marshal.Copy(buffer, table, 0, size);
                    return [.. ReadRows(table, endpoint, protocol).Select(row =>
                        new DnsPortOwner(row.ProcessId, ReadProcessName(row.ProcessId, observedAt, logger), row.LocalEndpoint))];
                }
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        logger.LogDebug("DNS socket owner table unavailable for {Protocol} {Endpoint}: Windows error {Status}, bytes {Size}",
            protocol, endpoint, status, size);
        return [];
    }

    private static uint ReadTable(IntPtr buffer, ref int size, int family, ProtocolType protocol) =>
        protocol == ProtocolType.Tcp
            ? TcpTableProbe.GetExtendedTcpTable(buffer, ref size, false, family, TcpTableOwnerPidListener, 0)
            : TcpTableProbe.GetExtendedUdpTable(buffer, ref size, false, family, UdpTableOwnerPid, 0);

    internal static IReadOnlyList<(int ProcessId, IPEndPoint LocalEndpoint)> ReadRows(
        ReadOnlySpan<byte> table, IPEndPoint endpoint, ProtocolType protocol)
    {
        var ipv6 = endpoint.AddressFamily == AddressFamily.InterNetworkV6;
        // MIB_TCP[6]ROW_OWNER_PID and MIB_UDP[6]ROW_OWNER_PID.
        var (rowSize, addressOffset, portOffset, stateOffset, pidOffset) = (ipv6, protocol) switch
        {
            (false, ProtocolType.Tcp) => (24, 4, 8, 0, 20),
            (true, ProtocolType.Tcp) => (56, 0, 20, 48, 52),
            (false, ProtocolType.Udp) => (12, 0, 4, -1, 8),
            (true, ProtocolType.Udp) => (28, 0, 20, -1, 24),
            _ => (0, 0, 0, -1, 0),
        };
        if (rowSize == 0 || table.Length < sizeof(int))
        {
            return [];
        }

        var count = BinaryPrimitives.ReadInt32LittleEndian(table);
        if (count < 0 || count > (table.Length - sizeof(int)) / rowSize)
        {
            return [];
        }

        var rows = new HashSet<(int ProcessId, IPEndPoint LocalEndpoint)>();
        var wildcard = ipv6 ? IPAddress.IPv6Any : IPAddress.Any;
        for (var index = 0; index < count; index++)
        {
            var row = table.Slice(sizeof(int) + index * rowSize, rowSize);
            var port = BinaryPrimitives.ReadUInt16BigEndian(row[portOffset..]);
            if (port != endpoint.Port || stateOffset >= 0 && BinaryPrimitives.ReadUInt32LittleEndian(row[stateOffset..]) != 2)
            {
                continue;
            }

            var address = ipv6
                ? new IPAddress(row.Slice(addressOffset, 16), BinaryPrimitives.ReadUInt32BigEndian(row[16..]))
                : new IPAddress(row.Slice(addressOffset, 4));
            if (address.Equals(endpoint.Address) || address.Equals(wildcard))
            {
                rows.Add((Math.Max(0, BinaryPrimitives.ReadInt32LittleEndian(row[pidOffset..])), new IPEndPoint(address, port)));
            }
        }

        return [.. rows];
    }

    private static string? ReadProcessName(int processId, DateTime observedAt, ILogger logger)
    {
        if (processId == 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(processId);
            var name = process.ProcessName;
            return process.StartTime.ToUniversalTime() <= observedAt && name.Length is > 0 and <= 128
                && !name.Any(char.IsControl) ? name : null;
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            logger.LogDebug(ex, "DNS socket owner name unavailable for PID {ProcessId}", processId);
            return null;
        }
    }
}
