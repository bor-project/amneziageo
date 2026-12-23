using System.ComponentModel;
using System.Diagnostics;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Serilog;

namespace AmneziaGeo.Windows.App;

internal sealed record GatewayProcessSample(
    int Pid,
    DateTimeOffset? StartedUtc,
    double? CpuPercent,
    long? PrivateBytes,
    int? UdpSockets,
    DateTimeOffset SampledUtc,
    long IntervalMs);

internal static class GatewayResources
{
    private const int UdpTableOwnerPid = 1;
    private const int ErrorInsufficientBuffer = 122;
    private const int MaxTableSize = 8 * 1024 * 1024;
    private const int SampleIntervalMs = 250;

    public static async Task<IReadOnlyList<GatewayProcessSample>> CaptureAsync(
        IReadOnlyList<int> processIds,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        if (processIds.Count == 0)
        {
            return [];
        }

        var ids = processIds.Distinct().ToArray();
        var baselines = ids.Select(pid => Read(pid, memory: false)).ToArray();
        await Task.Delay(SampleIntervalMs, ct).ConfigureAwait(false);
        var sockets = ids.ToDictionary(pid => pid, _ => 0);
        var counted = CountSockets(AddressFamily.InterNetwork, sockets)
            && CountSockets(AddressFamily.InterNetworkV6, sockets);
        var processors = GetActiveProcessorCount(ushort.MaxValue);
        var results = new GatewayProcessSample[ids.Length];
        for (var index = 0; index < ids.Length; index++)
        {
            ct.ThrowIfCancellationRequested();
            var pid = ids[index];
            var end = Read(pid, memory: true);
            var udp = counted ? sockets[pid] : default(int?);
            results[index] = Sample(pid, baselines[index], end, udp, processors);
        }

        return results;
    }

    private static Reading? Read(int pid, bool memory)
    {
        if (pid <= 0)
        {
            return null;
        }

        try
        {
            using var process = Process.GetProcessById(pid);
            var start = process.StartTime.ToUniversalTime();
            var cpu = process.TotalProcessorTime;
            var tick = Stopwatch.GetTimestamp();
            var utc = DateTimeOffset.UtcNow;
            var bytes = memory ? PrivateMemory(process) : null;
            return process.HasExited ? null : new Reading(start, cpu, tick, utc, bytes);
        }
        catch (Exception ex) when (ex is ArgumentException or InvalidOperationException or Win32Exception or NotSupportedException)
        {
            Log.Debug(ex, "Gateway resource sample unavailable for PID {Pid}", pid);
            return null;
        }
    }

    private static long? PrivateMemory(Process process)
    {
        try
        {
            return process.PrivateMemorySize64;
        }
        catch (Exception ex) when (ex is InvalidOperationException or Win32Exception or NotSupportedException)
        {
            Log.Debug(ex, "Private memory unavailable for PID {Pid}", process.Id);
            return null;
        }
    }

    internal static GatewayProcessSample Sample(
        int pid,
        Reading? first,
        Reading? last,
        int? sockets,
        uint processors)
    {
        if (first is null || last is null || last.StartedUtc != first.StartedUtc)
        {
            return new GatewayProcessSample(pid, null, null, null, null, DateTimeOffset.UtcNow, 0);
        }

        var elapsed = Stopwatch.GetElapsedTime(first.Tick, last.Tick).TotalMilliseconds;
        var cpu = (last.Cpu - first.Cpu).TotalMilliseconds;
        var percent = default(double?);
        if (elapsed > 0 && processors > 0 && cpu >= 0)
        {
            var usage = 100 * cpu / elapsed / processors;
            percent = Math.Min(100, usage);
        }

        var interval = (long)elapsed;
        return new GatewayProcessSample(pid, last.StartedUtc, percent, last.Bytes, sockets, last.Utc, interval);
    }

    private static bool CountSockets(AddressFamily family, Dictionary<int, int> sockets)
    {
        var size = 0;
        var af = (int)family;
        var status = TcpTableProbe.GetExtendedUdpTable(IntPtr.Zero, ref size, false, af, UdpTableOwnerPid, 0);
        for (var attempt = 0; status == ErrorInsufficientBuffer && attempt < 3; attempt++)
        {
            if (size is < sizeof(int) or > MaxTableSize)
            {
                return false;
            }

            var capacity = size;
            var buffer = Marshal.AllocHGlobal(capacity);
            try
            {
                status = TcpTableProbe.GetExtendedUdpTable(buffer, ref size, false, af, UdpTableOwnerPid, 0);
                if (status != 0)
                {
                    continue;
                }

                if (size < sizeof(int) || size > capacity)
                {
                    return false;
                }

                var count = Marshal.ReadInt32(buffer);
                var rowSize = family == AddressFamily.InterNetwork ? 12 : 28;
                if (count < 0 || count > (size - sizeof(int)) / rowSize)
                {
                    return false;
                }

                // Both UDP owner tables end each row with the process ID.
                for (var row = 1; row <= count; row++)
                {
                    var offset = row * rowSize;
                    var pid = Marshal.ReadInt32(buffer, offset);
                    if (sockets.TryGetValue(pid, out var current))
                    {
                        sockets[pid] = current + 1;
                    }
                }

                return true;
            }
            finally
            {
                Marshal.FreeHGlobal(buffer);
            }
        }

        return false;
    }

    [DllImport("kernel32.dll")]
    private static extern uint GetActiveProcessorCount(ushort groupNumber);

    internal sealed record Reading(
        DateTimeOffset StartedUtc,
        TimeSpan Cpu,
        long Tick,
        DateTimeOffset Utc,
        long? Bytes);
}
