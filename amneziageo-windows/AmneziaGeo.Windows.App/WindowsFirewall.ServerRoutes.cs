using System.Net.NetworkInformation;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class WindowsFirewall
{
    internal static WindowsFirewall? HoldServerRoutes(
        ILogger<WindowsFirewall> log,
        IReadOnlyList<string> local,
        IReadOnlyList<uint> interfaces)
    {
        if (interfaces.Count == 0)
        {
            log.LogWarning("No physical interface was found to hold pending VPN routes");
            return null;
        }

        var guard = new WindowsFirewall(log);
        var session = new FWPM_SESSION0 { flags = SessionFlagDynamic };
        var code = FwpmEngineOpen0(IntPtr.Zero, RpcCAuthnWinnt, IntPtr.Zero, ref session, out var engine);
        if (code != 0)
        {
            log.LogWarning("Cannot open the filter session for server routes (0x{Code:X8})", code);
            return null;
        }

        try
        {
            guard._engine = engine;
            guard.ChangeFilters(Install);
            return guard;
        }
        catch (Exception ex)
        {
            guard.Dispose();
            log.LogWarning(ex, "Cannot hold traffic until server routes are active");
            return null;
        }

        void Install()
        {
            guard.CreateSublayer(engine);
            guard.PermitLoopback(engine);
            guard.PermitDhcpV4(engine);
            guard.PermitNeighborDiscovery(engine);
            guard.PermitLan(engine, local);
            var app = Environment.ProcessPath ?? throw new InvalidOperationException("Missing VPN agent path");
            guard.PermitService(engine, app);
            var xray = XrayProcess.Executable;
            if (File.Exists(xray))
            {
                guard.PermitService(engine, xray);
            }

            var system = Environment.SystemDirectory;
            var resolver = Path.Combine(system, "svchost.exe");
            guard.PermitService(engine, resolver, 53);
            foreach (var index in interfaces)
            {
                guard.HoldDirectInterface(engine, index);
            }
        }
    }

    internal static IReadOnlyList<uint> DirectInterfaces()
    {
        var indices = new HashSet<uint>();
        foreach (var adapter in NetworkAdapters.All())
        {
            var type = adapter.NetworkInterfaceType;
            if (type is NetworkInterfaceType.Loopback or NetworkInterfaceType.Tunnel
                || RouteManager.IsTunnelAdapter(adapter)
                || OtherVpns.KindOf(type, adapter.Name, adapter.Description) is not null)
            {
                continue;
            }

            if (!adapter.Supports(NetworkInterfaceComponent.IPv4) && !adapter.Supports(NetworkInterfaceComponent.IPv6))
            {
                continue;
            }

            var properties = adapter.GetIPProperties();
            var index = adapter.Supports(NetworkInterfaceComponent.IPv4)
                ? properties.GetIPv4Properties()?.Index : properties.GetIPv6Properties()?.Index;
            if (index is > 0)
            {
                var value = (uint)index.Value;
                indices.Add(value);
            }
        }

        return [.. indices];
    }

    private void PermitService(
        IntPtr engine,
        string path,
        ushort? port = null)
    {
        var result = FwpmGetAppIdFromFileName0(path, out var id);
        if (result != 0 || id == IntPtr.Zero)
        {
            throw new InvalidOperationException($"Cannot identify the VPN service (0x{result:X8})");
        }

        try
        {
            var address = (ulong)id;
            var service = Condition(CondAleAppId, MatchEqual, FwpByteBlobType, address);
            FWPM_FILTER_CONDITION0[] conditions = port is { } number
                ? [service, Condition(CondIpRemotePort, MatchEqual, FwpUint16, number)] : [service];
            Add(engine, LayerAleAuthConnectV4, WeightApp, ActionPermit, 0, conditions, "Permit VPN setup");
            Add(engine, LayerAleAuthConnectV6, WeightApp, ActionPermit, 0, conditions, "Permit VPN setup");
        }
        finally
        {
            FwpmFreeMemory0(ref id);
        }
    }

    private void HoldDirectInterface(IntPtr engine, uint index)
    {
        var code = ConvertInterfaceIndexToLuid(index, out var luid);
        if (code != 0)
        {
            throw new InvalidOperationException($"Cannot identify network interface {index} (0x{code:X8})");
        }

        var pointer = Marshal.AllocHGlobal(sizeof(ulong));
        try
        {
            var value = (long)luid;
            Marshal.WriteInt64(pointer, value);
            var address = (ulong)pointer;
            var adapter = Condition(CondIpLocalInterface, MatchEqual, FwpUint64, address);
            FWPM_FILTER_CONDITION0[] conditions = [adapter];
            Add(engine, LayerAleAuthConnectV4, WeightBlock, ActionBlock, 0, conditions, "Hold IPv4 until VPN routes are ready");
            Add(engine, LayerAleAuthConnectV6, WeightBlock, ActionBlock, 0, conditions, "Hold IPv6 until VPN routes are ready");
        }
        finally
        {
            Marshal.FreeHGlobal(pointer);
        }
    }
}
