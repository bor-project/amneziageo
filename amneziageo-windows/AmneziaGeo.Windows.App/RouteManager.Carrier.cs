using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class RouteManager
{
    internal static async Task<IDisposable> DrainCarrierAsync(
        string outgoing,
        string incoming,
        ILogger logger,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        var preference = new CarrierPreference(ReadMetric, ChangeMetric);
        var transferred = false;
        try
        {
            var previous = TunnelDevice.NameOf(outgoing);
            var next = TunnelDevice.NameOf(incoming);
            var adapters = NetworkAdapters.All();
            var source = adapters.FirstOrDefault(adapter => adapter.Name == previous);
            var target = adapters.FirstOrDefault(adapter => adapter.Name == next);
            if (source is not null && target is not null && source != target
                && IsTunnelAdapter(source) && IsTunnelAdapter(target))
            {
                Prefer(AfInet);
                Prefer(AfInet6);
                var addresses = UnicastAddresses(source);
                var local = addresses.Select(item => item.Address).ToHashSet();
                if (local.Count > 0)
                {
                    try
                    {
                        var network = IPGlobalProperties.GetIPGlobalProperties();
                        await TunnelRunner.DrainAsync(local, network.GetActiveTcpConnections, ct, local: true).ConfigureAwait(false);
                    }
                    catch (NetworkInformationException ex)
                    {
                        logger.LogWarning(ex, "Unable to inspect TCP connections on {Tunnel} during handoff", outgoing);
                    }
                }
            }

            ct.ThrowIfCancellationRequested();
            transferred = true;
            return preference;

            void Prefer(ushort family)
            {
                ct.ThrowIfCancellationRequested();
                if (CarrierAdapter.Find(previous, family) is { } from && CarrierAdapter.Find(next, family) is { } to)
                {
                    preference.Prefer(from, to);
                }
            }
        }
        finally
        {
            if (!transferred)
            {
                preference.Dispose();
            }
        }

        bool ChangeMetric(CarrierRange range, uint expected, uint metric)
        {
            if (ReadCarrierRoute(range) is not { } row || row.Metric != expected)
            {
                return false;
            }

            row.Metric = metric;
            var result = SetIpForwardEntry2(ref row);
            if (result != NoError && result != ErrorNotFound)
            {
                logger.LogWarning("Unable to set route metric on {Tunnel} for {Network}/1, error {Error}",
                    outgoing, range.Network, result);
            }

            return result == NoError;
        }
    }

    internal static bool CarrierRoutesRemoved(string tunnel)
    {
        var name = TunnelDevice.NameOf(tunnel);
        return Removed(AfInet, CarrierPreference.Ipv4) && Removed(AfInet6, CarrierPreference.Ipv6);

        bool Removed(ushort family, IReadOnlyList<IPAddress> networks)
        {
            if (CarrierAdapter.Find(name, family) is not { } adapter)
            {
                return true;
            }

            foreach (var network in networks)
            {
                var range = new CarrierRange(adapter, network);
                if (ReadCarrierRoute(range) is not null)
                {
                    return false;
                }
            }

            return true;
        }
    }

    private static uint? ReadMetric(CarrierRange range) => ReadCarrierRoute(range)?.Metric;

    private static MIB_IPFORWARD_ROW2? ReadCarrierRoute(CarrierRange range)
    {
        const uint manualOrigin = 0;
        var adapter = range.Adapter;
        var network = range.Network;
        var v6 = network.AddressFamily == AddressFamily.InterNetworkV6;
        var row = v6 ? NewRowV6(network, 1, adapter.Index, null) : NewRow(network, 1, adapter.Index, null);
        row.InterfaceLuid = adapter.Luid;
        if (GetIpForwardEntry2(ref row) != NoError || row.InterfaceLuid != adapter.Luid
            || row.InterfaceIndex != adapter.Index || row.DestinationPrefix.PrefixLength != 1
            || row.DestinationPrefix.Prefix.si_family != adapter.Family || row.NextHop.si_family != adapter.Family
            || !Managed(row.Protocol) || row.Origin != manualOrigin || row.Loopback != 0 || row.Publish != 0)
        {
            return null;
        }

        var destination = ToAddress(row.DestinationPrefix.Prefix);
        var hop = ToAddress(row.NextHop);
        var onLink = v6 ? IPAddress.IPv6Any : IPAddress.Any;
        return destination.Equals(network) && hop.Equals(onLink) ? row : null;
    }

    [LibraryImport("iphlpapi.dll", StringMarshalling = StringMarshalling.Utf16)]
    private static partial uint ConvertInterfaceAliasToLuid(string alias, out ulong luid);

    internal readonly record struct CarrierAdapter(ushort Family, uint Index, ulong Luid, uint Metric)
    {
        internal static CarrierAdapter? Find(string name, ushort family)
        {
            if (ConvertInterfaceAliasToLuid(name, out var luid) != NoError || luid == 0)
            {
                return null;
            }

            var row = new MIB_IPINTERFACE_ROW { Family = family, InterfaceLuid = luid };
            if (GetIpInterfaceEntry(ref row) != NoError || row.InterfaceLuid != luid || row.InterfaceIndex == 0)
            {
                return null;
            }

            return new CarrierAdapter(family, row.InterfaceIndex, luid, row.Metric);
        }
    }

    internal readonly record struct CarrierRange(CarrierAdapter Adapter, IPAddress Network);

    internal sealed class CarrierPreference : IDisposable
    {
        internal static IReadOnlyList<IPAddress> Ipv4 { get; } = [IPAddress.Any, IPAddress.Parse("128.0.0.0")];
        internal static IReadOnlyList<IPAddress> Ipv6 { get; } = [IPAddress.IPv6Any, IPAddress.Parse("8000::")];
        private readonly Func<CarrierRange, uint?> _read;
        private readonly Func<CarrierRange, uint, uint, bool> _change;
        private readonly List<(CarrierRange Range, uint Original, uint Temporary)> _changed = [];

        /// <summary>
        /// ctor
        /// </summary>
        internal CarrierPreference(
            Func<CarrierRange, uint?> read,
            Func<CarrierRange, uint, uint, bool> change)
        {
            _read = read;
            _change = change;
        }

        internal void Prefer(CarrierAdapter from, CarrierAdapter to)
        {
            if (from.Family is not (AfInet or AfInet6) || from.Family != to.Family
                || from.Luid == to.Luid || from.Index == to.Index)
            {
                return;
            }

            var networks = from.Family == AfInet ? Ipv4 : Ipv6;
            var planned = new List<(CarrierRange Range, uint Original, uint Temporary)>();
            foreach (var network in networks)
            {
                var old = new CarrierRange(from, network);
                var next = new CarrierRange(to, network);
                if (_read(old) is not { } original || original > 1
                    || _read(next) is not { } incoming || incoming > 1)
                {
                    return;
                }

                var cost = (long)to.Metric + incoming;
                if ((long)from.Metric + original <= cost)
                {
                    var requested = cost - from.Metric + 1;
                    if (requested > uint.MaxValue)
                    {
                        return;
                    }

                    var metric = (uint)requested;
                    var temporary = Math.Max(2u, metric);
                    var adjustment = (old, original, temporary);
                    planned.Add(adjustment);
                }
            }

            var start = _changed.Count;
            foreach (var item in planned)
            {
                if (!_change(item.Range, item.Original, item.Temporary))
                {
                    Restore(start);
                    return;
                }

                _changed.Add(item);
            }
        }

        public void Dispose() => Restore(0);

        private void Restore(int start)
        {
            while (_changed.Count > start)
            {
                var index = _changed.Count - 1;
                var item = _changed[index];
                _changed.RemoveAt(index);
                _change(item.Range, item.Temporary, item.Original);
            }
        }
    }
}
