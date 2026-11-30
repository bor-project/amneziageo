using System.Globalization;
using System.Net;
using System.Net.Sockets;
using System.Runtime.InteropServices;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

internal sealed partial class RouteManager
{
    private readonly Lock _hostRoutesLock = new();
    private readonly Dictionary<(string Tunnel, uint Address, uint Interface, uint Metric), Dictionary<uint, HostRoute>> _hostRoutes = [];

    private bool AddOwnedHostRoute(string tunnel, IPAddress address, IPAddress? hop, uint interfaceIndex, uint metric)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork
            || hop is not null && hop.AddressFamily != AddressFamily.InterNetwork
            || interfaceIndex == 0
            || ConvertInterfaceIndexToLuid(interfaceIndex, out var luid) != NoError)
        {
            return false;
        }

        lock (_hostRoutesLock)
        {
            var row = NewRow(address, 32, interfaceIndex, hop);
            row.InterfaceLuid = luid;
            row.Metric = metric;
            var owner = new HostRoute(row.DestinationPrefix.Prefix.sin_addr, row.NextHop.sin_addr,
                interfaceIndex, luid, metric, Environment.TickCount64);
            var result = CreateIpForwardEntry2(ref row);
            if (result != NoError)
            {
                return result == ErrorObjectAlreadyExists;
            }

            try
            {
                var directory = TunnelPaths.HostRouteDirectory(tunnel);
                Directory.CreateDirectory(directory);
                var path = Path.Combine(directory, owner.FileName);
                var temporary = path + ".tmp";
                File.WriteAllText(temporary, owner.Serialize());
                File.Move(temporary, path, overwrite: true);
                var key = (tunnel, owner.Address, interfaceIndex, metric);
                if (!_hostRoutes.TryGetValue(key, out var hops))
                {
                    _hostRoutes[key] = hops = [];
                }

                hops[owner.NextHop] = owner;
                return true;
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                var rollback = DeleteOwnedHostRoute(owner);
                logger.LogWarning(ex, "could not record ownership of host route {Address}, rollback status {Status}", address, rollback);
                return false;
            }
        }
    }

    private void RemoveOwnedHostRoutes(string tunnel, IPAddress address, uint interfaceIndex, uint metric)
    {
        if (address.AddressFamily != AddressFamily.InterNetwork || interfaceIndex == 0)
        {
            return;
        }

        lock (_hostRoutesLock)
        {
            if (!_hostRoutes.Remove((tunnel, ToRouteAddress(address), interfaceIndex, metric), out var hops))
            {
                return;
            }

            var directory = TunnelPaths.HostRouteDirectory(tunnel);
            foreach (var owner in hops.Values)
            {
                RestoreHostRoute(Path.Combine(directory, owner.FileName), expected: owner);
            }
        }
    }

    public void RestoreHostRoutes(string tunnel)
    {
        RestoreHostRouteDirectory(TunnelPaths.HostRouteDirectory(tunnel));
    }

    public void ReconcileHostRoutes(string tunnel)
    {
        ReconcileHostRouteDirectory(TunnelPaths.HostRouteDirectory(tunnel), null);
    }

    public void ReconcileHostRoutes(Func<bool>? abortIf, IEnumerable<string>? keep)
    {
        var owned = TunnelPaths.Owned(keep, TunnelPaths.HostRouteDirectory);
        foreach (var directory in TunnelPaths.HostRouteDirectories())
        {
            if (abortIf?.Invoke() == true)
            {
                return;
            }

            if (!owned.Contains(directory))
            {
                ReconcileHostRouteDirectory(directory, abortIf);
            }
        }
    }

    private void ReconcileHostRouteDirectory(string directory, Func<bool>? abortIf)
    {
        if (!Directory.Exists(directory))
        {
            return;
        }

        var name = Path.GetFileName(directory)["tunnel-".Length..];
        using var turn = TunnelTurn.TakeAsync(TunnelPaths.TurnFile(name), TimeSpan.Zero, passing: true).GetAwaiter().GetResult();
        if (turn.Held)
        {
            RestoreHostRouteDirectory(directory, abortIf);
        }
    }

    private void RestoreHostRouteDirectory(string directory, Func<bool>? abortIf = null)
    {
        lock (_hostRoutesLock)
        {
            if (!Directory.Exists(directory))
            {
                return;
            }

            try
            {
                foreach (var path in Directory.EnumerateFiles(directory, "*.route.tmp"))
                {
                    if (abortIf?.Invoke() == true)
                    {
                        return;
                    }

                    RestoreHostRoute(path, temporary: true);
                }

                foreach (var path in Directory.EnumerateFiles(directory, "*.route"))
                {
                    if (abortIf?.Invoke() == true)
                    {
                        return;
                    }

                    RestoreHostRoute(path);
                }

                if (!Directory.EnumerateFileSystemEntries(directory).Any())
                {
                    Directory.Delete(directory);
                }
            }
            catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
            {
                logger.LogWarning(ex, "could not read the host route ownership directory {Directory}", directory);
            }
        }
    }

    private void RestoreHostRoute(string path, HostRoute? expected = null, bool temporary = false)
    {
        try
        {
            if (HostRoute.Parse(File.ReadAllText(path)) is not { } owner
                || !string.Equals(Path.GetFileName(path), temporary ? owner.FileName + ".tmp" : owner.FileName, StringComparison.Ordinal))
            {
                if (temporary)
                {
                    File.Delete(path);
                    return;
                }

                logger.LogWarning("invalid host route ownership record at {Path}", path);
                return;
            }

            if (expected is not null && expected != owner)
            {
                return;
            }

            var result = DeleteOwnedHostRoute(owner);
            if (result is NoError or ErrorNotFound)
            {
                File.Delete(path);
            }
            else
            {
                logger.LogWarning("could not remove owned host route {Address}, error {Error}", new IPAddress(owner.Address), result);
            }
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            logger.LogWarning(ex, "could not restore host route recorded in {Path}", path);
        }
    }

    private static uint DeleteOwnedHostRoute(HostRoute owner)
    {
        var row = NewRow(new IPAddress(owner.Address), 32, 0, new IPAddress(owner.NextHop));
        row.InterfaceLuid = owner.InterfaceLuid;
        var result = GetIpForwardEntry2(ref row);
        if (result != NoError)
        {
            return result;
        }

        return owner.Matches(row.Protocol, row.Origin, row.Metric, row.Age, Environment.TickCount64)
            ? DeleteIpForwardEntry2(ref row)
            : ErrorNotFound;
    }

    internal readonly record struct HostRoute(uint Address, uint NextHop, uint InterfaceIndex, ulong InterfaceLuid, uint Metric, long AddedAt)
    {
        private const uint ManualOrigin = 0;
        private const int AgeToleranceMs = 1250;

        public string FileName => FormattableString.Invariant($"{Address:x8}-{InterfaceIndex}-{Metric}-{NextHop:x8}.route");

        public string Serialize() =>
            FormattableString.Invariant($"{Address} {NextHop} {InterfaceIndex} {InterfaceLuid} {Metric} {AddedAt}\n");

        public static HostRoute? Parse(string text)
        {
            if (!text.EndsWith('\n'))
            {
                return null;
            }

            var parts = text[..^1].Split(' ');
            if (parts.Length != 6
                || !uint.TryParse(parts[0], NumberStyles.None, CultureInfo.InvariantCulture, out var address)
                || !uint.TryParse(parts[1], NumberStyles.None, CultureInfo.InvariantCulture, out var hop)
                || !uint.TryParse(parts[2], NumberStyles.None, CultureInfo.InvariantCulture, out var index) || index == 0
                || !ulong.TryParse(parts[3], NumberStyles.None, CultureInfo.InvariantCulture, out var luid) || luid == 0
                || !uint.TryParse(parts[4], NumberStyles.None, CultureInfo.InvariantCulture, out var metric) || metric > 1
                || !long.TryParse(parts[5], NumberStyles.None, CultureInfo.InvariantCulture, out var addedAt))
            {
                return null;
            }

            return new HostRoute(address, hop, index, luid, metric, addedAt);
        }

        public bool Matches(uint protocol, uint origin, uint metric, uint ageSeconds, long now) =>
            Managed(protocol) && origin == ManualOrigin && metric == Metric && now >= AddedAt
            && Math.Abs(now - AddedAt - ageSeconds * 1000L) <= AgeToleranceMs;
    }

    [LibraryImport("iphlpapi.dll")]
    private static partial uint ConvertInterfaceIndexToLuid(uint interfaceIndex, out ulong interfaceLuid);
}
