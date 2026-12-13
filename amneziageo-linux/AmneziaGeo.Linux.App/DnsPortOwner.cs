using System.Diagnostics;
using System.Net;
using System.Net.Sockets;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Linux.App;

internal static class DnsPortOwner
{
    private const int BudgetMs = 400;

    internal static string? Find(IPEndPoint endpoint, ProtocolType protocol, AgentLog log)
    {
        if (!OperatingSystem.IsLinux() || endpoint.AddressFamily != AddressFamily.InterNetwork)
        {
            return null;
        }

        try
        {
            var clock = Stopwatch.StartNew();
            var socket = SocketOf(endpoint, protocol, clock);
            if (socket is null)
            {
                return null;
            }

            var owner = default(string);
            var handle = default(string);
            foreach (var process in Directory.EnumerateDirectories("/proc"))
            {
                if (clock.ElapsedMilliseconds >= BudgetMs)
                {
                    return null;
                }

                if (!int.TryParse(Path.GetFileName(process), out var pid))
                {
                    continue;
                }

                foreach (var fd in Directory.EnumerateFileSystemEntries($"{process}/fd"))
                {
                    if (clock.ElapsedMilliseconds >= BudgetMs)
                    {
                        return null;
                    }

                    if (new FileInfo(fd).LinkTarget != socket)
                    {
                        continue;
                    }

                    if (owner is not null || pid == Environment.ProcessId)
                    {
                        return null;
                    }

                    owner = process;
                    handle = fd;
                    break;
                }
            }

            if (owner is null || handle is null)
            {
                return null;
            }

            var name = Path.GetFileName(new FileInfo($"{owner}/exe").LinkTarget);
            if (SocketOf(endpoint, protocol, clock) != socket || new FileInfo(handle).LinkTarget != socket)
            {
                return null;
            }

            return name is { Length: > 0 and <= 128 } && !name.Any(char.IsControl) ? name : $"PID {Path.GetFileName(owner)}";
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            new AgentLogger<DnsRouter>(log, AgentLog.ResolverSource).LogDebug(ex, "DNS owner lookup failed");
            return null;
        }
    }

    private static string? SocketOf(IPEndPoint endpoint, ProtocolType protocol, Stopwatch clock)
    {
        var address = $"{BitConverter.ToUInt32(endpoint.Address.GetAddressBytes()):X8}:{endpoint.Port:X4}";
        var any = $"00000000:{endpoint.Port:X4}";
        var mapped = BitConverter.IsLittleEndian ? "0000000000000000FFFF0000" : "00000000000000000000FFFF";
        var mappedAddress = mapped + address;
        var mappedAny = mapped + any;
        var anyV6 = $"000000000000000000000000{any}";
        var table = protocol == ProtocolType.Udp ? "/proc/net/udp" : "/proc/net/tcp";
        var rows = File.ReadLines(table).Skip(1);
        if (File.Exists(table + "6"))
        {
            rows = rows.Concat(File.ReadLines(table + "6").Skip(1));
        }

        var result = default(string);
        foreach (var line in rows)
        {
            if (clock.ElapsedMilliseconds >= BudgetMs)
            {
                return null;
            }

            var fields = line.Split(' ', StringSplitOptions.RemoveEmptyEntries);
            if (fields.Length < 10 || fields[1] == anyV6)
            {
                return null;
            }

            if (protocol == ProtocolType.Tcp && fields[3] != "0A")
            {
                continue;
            }

            if (fields[1] != address && fields[1] != any && fields[1] != mappedAddress && fields[1] != mappedAny)
            {
                continue;
            }

            if (result is not null || !ulong.TryParse(fields[9], out var inode) || inode == 0)
            {
                return null;
            }

            result = $"socket:[{inode}]";
        }

        return result;
    }
}
