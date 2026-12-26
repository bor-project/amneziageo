using AmneziaGeo.Routing;

namespace AmneziaGeo.Linux.App;

/// <summary>
/// Reads the destinations the machine currently holds sockets to off the kernel's socket tables.
/// </summary>
internal sealed class ProcNet : ILiveDestinations
{
    private readonly bool _dialedOnly;

    /// <summary>
    /// ctor
    /// </summary>
    public ProcNet(bool dialedOnly = false)
    {
        _dialedOnly = dialedOnly;
    }

    /// <summary>
    /// Remote addresses of every current connection, host order; where only the dialed ones are asked for, a
    /// connection this machine took in is left out. The socket tables name no image here, so nothing is attributed
    /// to an app rule.
    /// </summary>
    public LiveDestinations Snapshot()
    {
        var streams = Read("/proc/net/tcp");
        var streamsV6 = Read("/proc/net/tcp6");
        streams.AddRange(streamsV6);
        var accepting = _dialedOnly ? SocketTables.ListeningPorts(streams) : null;
        var peers = new HashSet<uint>();
        SocketTables.AddPeers(streams, accepting, peers);

        var datagrams = Read("/proc/net/udp");
        SocketTables.AddPeers(datagrams, null, peers);
        var datagramsV6 = Read("/proc/net/udp6");
        SocketTables.AddPeers(datagramsV6, null, peers);
        return new LiveDestinations(peers, []);
    }

    private static List<SocketTables.Row> Read(string path)
    {
        try
        {
            using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.Read, bufferSize: 1);
            return SocketTables.Read(stream);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException)
        {
            return [];
        }
    }
}
