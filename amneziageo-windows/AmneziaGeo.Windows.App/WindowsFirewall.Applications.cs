using System.Buffers.Binary;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using System.Text;
using AmneziaGeo.Decl;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class WindowsFirewall
{
    private IntPtr _applicationEngine;
    private Guid _applicationLayer;
    private IReadOnlyList<ApplicationFilterTarget> _applicationTargets = [];
    private const uint MatchApplicationRange = 5;
    private const uint ApplicationRangeType = 258;
    private const uint MatchApplicationSuffix = 11;

    /// <summary>
    /// Replaces the blocked files and directories.
    /// </summary>
    public bool BlockApplications(IReadOnlyList<ApplicationFilterTarget> targets, bool verify = false)
    {
        lock (_gate)
        {
            if (_applicationTargets.SequenceEqual(targets)
                && (!verify || targets.Count == 0 || ApplicationLayerExists()))
            {
                return true;
            }

            if (targets.Count == 0)
            {
                DisableApplicationBlocksLocked();
                return true;
            }

            var next = IntPtr.Zero;
            try
            {
                var session = new FWPM_SESSION0 { flags = SessionFlagDynamic };
                var opened = FwpmEngineOpen0(IntPtr.Zero, RpcCAuthnWinnt, IntPtr.Zero, ref session, out next);
                if (opened != 0)
                {
                    throw new InvalidOperationException($"FwpmEngineOpen0 failed 0x{opened:X8}");
                }

                var layer = Guid.NewGuid();
                if (!CreateSublayer(next, layer, "AmneziaGeo application blocks"))
                {
                    throw new InvalidOperationException("Application sublayer could not be created");
                }

                foreach (var target in targets)
                {
                    AddApplicationBlock(next, layer, target);
                }

                var previous = _applicationEngine;
                _applicationEngine = next;
                _applicationLayer = layer;
                next = IntPtr.Zero;
                _applicationTargets = targets.ToArray();
                if (previous != IntPtr.Zero)
                {
                    FwpmEngineClose0(previous);
                }

                logger.LogInformation("application traffic is blocked by {Count} file and directory rules", targets.Count);
                return true;
            }
            catch (Exception ex)
            {
                logger.LogError(ex, "application blocking rules could not be installed");
                return false;
            }
            finally
            {
                if (next != IntPtr.Zero)
                {
                    FwpmEngineClose0(next);
                }
            }
        }
    }

    private bool ApplicationLayerExists()
    {
        if (_applicationEngine == IntPtr.Zero)
        {
            return false;
        }

        var result = FwpmSubLayerGetByKey0(_applicationEngine, in _applicationLayer, out var data);
        if (data != IntPtr.Zero)
        {
            FwpmFreeMemory0(ref data);
        }

        return result == 0;
    }

    [LibraryImport("fwpuclnt.dll")]
    private static partial uint FwpmSubLayerGetByKey0(IntPtr engineHandle, in Guid key, out IntPtr subLayer);

    private void AddApplicationBlock(IntPtr engine, Guid sublayer, ApplicationFilterTarget target)
    {
        var allocations = new List<IntPtr>();
        try
        {
            var conditions = new List<FWPM_FILTER_CONDITION0>();
            if (target.Path.Length > 0)
            {
                var application = ApplicationCondition(target, allocations);
                conditions.Add(application);
            }

            var layers = target.Filter is null
                ? new[] { LayerAleAuthConnectV4, LayerAleAuthConnectV6, LayerAleAuthRecvAcceptV4, LayerAleAuthRecvAcceptV6 }
                : new[] { LayerAleAuthConnectV4, LayerAleAuthConnectV6 };
            if (target.Network is { } network)
            {
                var address = NetworkCondition(network, allocations);
                conditions.Add(address);
                layers = [network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6 ? LayerAleAuthConnectV6 : LayerAleAuthConnectV4];
            }

            if (target.Filter is { FromPort: > 0 } filter)
            {
                var destinationPort = PortCondition(filter, allocations);
                conditions.Add(destinationPort);
            }

            var protocols = target.Filter?.Protocol switch
            {
                TrafficProtocol.Tcp => new[] { ProtocolTcp },
                TrafficProtocol.Udp => new[] { ProtocolUdp },
                TrafficProtocol.Any => new[] { ProtocolTcp, ProtocolUdp },
                _ => new byte[] { 0 },
            };
            foreach (var protocol in protocols)
            {
                var filters = conditions.ToList();
                if (protocol != 0)
                {
                    var transport = Condition(CondIpProtocol, MatchEqual, FwpUint8, protocol);
                    filters.Add(transport);
                }

                var compiled = filters.ToArray();
                foreach (var layer in layers)
                {
                    var result = AddRaw(engine, sublayer, layer, WeightBlockList, ActionBlock, 0, compiled, "Block traffic", out _);
                    if (result != 0)
                    {
                        throw new InvalidOperationException($"Traffic filter failed 0x{result:X8}");
                    }
                }
            }
        }
        finally
        {
            foreach (var pointer in allocations)
            {
                Marshal.FreeHGlobal(pointer);
            }
        }
    }

    private static FWPM_FILTER_CONDITION0 ApplicationCondition(ApplicationFilterTarget target, List<IntPtr> allocations)
    {
        var path = target.Name ? "\\" + target.Path : AppMatcher.ToDevicePath(target.Path)
            ?? throw new InvalidOperationException($"The application path could not be resolved: {target.Path}");
        if (!target.Directory)
        {
            var id = ApplicationBlob(path, allocations);
            var match = target.Name ? MatchApplicationSuffix : MatchEqual;
            return Condition(CondAleAppId, match, FwpByteBlobType, (ulong)id);
        }

        var prefix = path.TrimEnd('\\') + '\\';
        var low = ApplicationBlob(prefix, allocations);
        var high = ApplicationBlob(prefix[..^1] + ']', allocations);
        var range = Range(FwpByteBlobType, (ulong)low, (ulong)high, allocations);
        return Condition(CondAleAppId, MatchApplicationRange, ApplicationRangeType, (ulong)range);
    }

    private static IntPtr ApplicationBlob(string path, List<IntPtr> allocations)
    {
        var bytes = Encoding.Unicode.GetBytes(path.ToLowerInvariant() + '\0');
        var data = Marshal.AllocHGlobal(bytes.Length);
        allocations.Add(data);
        Marshal.Copy(bytes, 0, data, bytes.Length);
        var blob = Marshal.AllocHGlobal(Marshal.SizeOf<FWP_BYTE_BLOB>());
        allocations.Add(blob);
        var value = new FWP_BYTE_BLOB { size = (uint)bytes.Length, data = data };
        Marshal.StructureToPtr(value, blob, false);
        return blob;
    }

    private static FWPM_FILTER_CONDITION0 NetworkCondition(IPNetwork network, List<IntPtr> allocations)
    {
        var six = network.BaseAddress.AddressFamily == AddressFamily.InterNetworkV6;
        var pointer = Marshal.AllocHGlobal(six ? 17 : 8);
        allocations.Add(pointer);
        var bytes = network.BaseAddress.GetAddressBytes();
        if (six)
        {
            Marshal.Copy(bytes, 0, pointer, 16);
            Marshal.WriteByte(pointer, 16, (byte)network.PrefixLength);
        }
        else
        {
            var address = BinaryPrimitives.ReadInt32BigEndian(bytes);
            var mask = network.PrefixLength == 0 ? 0 : -1 << (32 - network.PrefixLength);
            Marshal.WriteInt32(pointer, 0, address);
            Marshal.WriteInt32(pointer, 4, mask);
        }

        var type = six ? FwpV6AddrMask : FwpV4AddrMask;
        return Condition(CondIpRemoteAddress, MatchEqual, type, (ulong)pointer);
    }

    private static FWPM_FILTER_CONDITION0 PortCondition(TrafficFilter filter, List<IntPtr> allocations)
    {
        if (filter.FromPort == filter.ToPort)
        {
            return Condition(CondIpRemotePort, MatchEqual, FwpUint16, filter.FromPort);
        }

        var range = Range(FwpUint16, filter.FromPort, filter.ToPort, allocations);
        return Condition(CondIpRemotePort, MatchApplicationRange, ApplicationRangeType, (ulong)range);
    }

    private static IntPtr Range(uint type, ulong low, ulong high, List<IntPtr> allocations)
    {
        var range = new ApplicationIdRange
        {
            Low = new FWP_VALUE0 { type = type, value = low },
            High = new FWP_VALUE0 { type = type, value = high },
        };
        var pointer = Marshal.AllocHGlobal(Marshal.SizeOf<ApplicationIdRange>());
        allocations.Add(pointer);
        Marshal.StructureToPtr(range, pointer, false);
        return pointer;
    }

    private void DisableApplicationBlocksLocked()
    {
        if (_applicationEngine != IntPtr.Zero)
        {
            FwpmEngineClose0(_applicationEngine);
            _applicationEngine = IntPtr.Zero;
        }

        _applicationLayer = Guid.Empty;
        _applicationTargets = [];
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct ApplicationIdRange
    {
        public FWP_VALUE0 Low;
        public FWP_VALUE0 High;
    }
}
