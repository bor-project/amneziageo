using System.Net;
using System.Net.NetworkInformation;
using System.Net.Sockets;
using AmneziaGeo.Routing;
using Microsoft.Extensions.Logging;

namespace AmneziaGeo.Windows.App;

/// <summary>
/// Per-application path of this machine. An adapter of its own takes what the programs open, every session is
/// terminated on it and opened again by this process, and the rules decide each one knowing which program it
/// belongs to. A routing table cannot tell one program from another, which is why the sessions are taken here
/// instead of being routed by address for the whole machine. The server itself and the local networks are kept
/// out of the adapter, or the tunnel would look for itself through the path it carries.
/// </summary>
internal sealed class AppGateway : IDisposable
{
    private const string AdapterPrefix = "AmneziaGeo Apps";
    private const int FirstOctet = 73;
    private const int LastOctet = 99;
    private readonly GatewayAdapter _adapter;
    private readonly LocalProxyServer _server;
    private bool _disposed;

    internal int Pid => Environment.ProcessId;

    /// <summary>
    /// ctor
    /// </summary>
    private AppGateway(GatewayAdapter adapter, LocalProxyServer server)
    {
        _adapter = adapter;
        _server = server;
    }

    /// <summary>
    /// Whether this machine was asked for the per-application path. It stays off until the environment variable
    /// is set to one: the path takes every session of the machine onto an adapter of its own.
    /// </summary>
    public static bool Wanted() =>
        string.Equals(Environment.GetEnvironmentVariable("AMNEZIAGEO_APP_GATEWAY"), "1", StringComparison.Ordinal);

    /// <summary>
    /// Raises the path, or null when the rules name no application, the gateway is missing, or it refuses to
    /// stand. Nothing of the machine changes in that case: the tunnel keeps deciding by address alone.
    /// </summary>
    public static AppGateway? TryStart(
        string tunnelAdapter,
        IReadOnlyList<string> apps,
        Func<uint, bool?>? owner,
        GeoIpRanges proxy,
        GeoIpRanges direct,
        GeoIpRanges block,
        IReadOnlyList<string> kept,
        int mtu,
        ILogger logger)
    {
        if (apps.Count == 0 || owner is null)
        {
            return null;
        }

        var exe = Path.Combine(AppContext.BaseDirectory, GatewayAdapter.Library);
        if (!File.Exists(exe))
        {
            logger.LogWarning("{Exe} is not next to the agent, so the applications keep being routed by address", GatewayAdapter.Library);
            return null;
        }

        var port = FreePort();
        if (port == 0)
        {
            logger.LogWarning("no port was free for the per-application path");
            return null;
        }

        var adapter = $"{AdapterPrefix} {tunnelAdapter}";
        if (Address(adapter) is not { } address)
        {
            logger.LogWarning("no address range was free for {Adapter}, so the applications keep being routed by address", adapter);
            return null;
        }

        var unknownRidesTunnel = UnknownRidesTunnel(Environment.GetEnvironmentVariable("AMNEZIAGEO_APP_GATEWAY_UNKNOWN"));
        var outbound = new GatewayProxyOutbound(owner, unknownRidesTunnel, proxy, direct, block,
            () => Index(tunnelAdapter), () => Physical(tunnelAdapter), logger);
        var server = new LocalProxyServer(outbound, line => logger.LogDebug("apps: {Line}", line), outbound);
        var options = new LocalProxyOptions { Enabled = true, SocksPort = port, HttpPort = port, AllowAnonymous = true };
        if (!server.Apply(options) || !server.Running)
        {
            logger.LogWarning("the per-application proxy did not bind: {Error}", server.Error);
            server.Dispose();
            return null;
        }

        var gateway = StartGateway(adapter, address, port, kept, mtu, logger);
        if (gateway is null)
        {
            server.Dispose();
            return null;
        }

        logger.LogInformation("{Count} application(s) are carried by their own adapter, and every session on it is "
            + "decided knowing which program opened it; a session whose program nothing names {Verdict}",
            apps.Count, unknownRidesTunnel ? "rides the tunnel" : "leaves past it");
        return new AppGateway(gateway, server);
    }

    /// <inheritdoc/>
    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            _adapter.Dispose();
        }
        finally
        {
            _server.Dispose();
        }
    }

    private static GatewayAdapter? StartGateway(
        string adapter,
        string address,
        int port,
        IReadOnlyList<string> kept,
        int mtu,
        ILogger logger)
    {
        try
        {
            var routes = Taken();
            var excluded = string.Join(",", kept);
            return GatewayAdapter.Start(adapter, address, routes, excluded, mtu, port, named: true, guard: null, logger);
        }
        catch (Exception ex)
        {
            logger.LogWarning(ex, "the per-application gateway did not start");
            return null;
        }
    }

    // What the adapter takes. Everything by default; a narrower set is what a first run on a machine is checked
    // with, before the whole of its traffic is handed over.
    private static string Taken()
    {
        var wanted = Environment.GetEnvironmentVariable("AMNEZIAGEO_APP_GATEWAY_ROUTES");
        return string.IsNullOrWhiteSpace(wanted) ? "0.0.0.0/0" : wanted.Trim();
    }

    // Which side a session whose program nothing names takes; the tunnel is where an app rule would have sent it.
    internal static bool UnknownRidesTunnel(string? wanted) =>
        !string.Equals(wanted?.Trim(), "direct", StringComparison.OrdinalIgnoreCase);

    // The address the adapter carries, or null when every range is held.
    internal static string? Range(HashSet<int> taken)
    {
        for (var octet = FirstOctet; octet <= LastOctet; octet++)
        {
            if (!taken.Contains(octet))
            {
                return $"172.31.{octet}.1/24";
            }
        }

        return null;
    }

    // The 172.31 range no other adapter of this machine holds.
    private static string? Address(string adapter) => Range(Held(adapter));

    // Third octets of 172.31 the other adapters hold.
    private static HashSet<int> Held(string adapter)
    {
        var taken = new HashSet<int>();
        foreach (var item in NetworkAdapters.All())
        {
            if (string.Equals(item.Name, adapter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                foreach (var unicast in item.GetIPProperties().UnicastAddresses)
                {
                    var bytes = unicast.Address.GetAddressBytes();
                    if (unicast.Address.AddressFamily == AddressFamily.InterNetwork && bytes[0] == 172 && bytes[1] == 31)
                    {
                        taken.Add(bytes[2]);
                    }
                }
            }
            catch (NetworkInformationException)
            {
            }
        }

        return taken;
    }

    // A port nothing else holds; the listener takes it right after.
    private static int FreePort()
    {
        try
        {
            using var probe = new TcpListener(IPAddress.Loopback, 0);
            probe.Start();
            var port = ((IPEndPoint)probe.LocalEndpoint).Port;
            probe.Stop();
            return port;
        }
        catch (SocketException)
        {
            return 0;
        }
    }

    // Index of the adapter a name belongs to, or zero.
    private static uint Index(string adapter)
    {
        foreach (var item in NetworkAdapters.All())
        {
            if (!string.Equals(item.Name, adapter, StringComparison.OrdinalIgnoreCase)
                || item.OperationalStatus != OperationalStatus.Up)
            {
                continue;
            }

            try
            {
                return (uint)item.GetIPProperties().GetIPv4Properties().Index;
            }
            catch (NetworkInformationException)
            {
                return 0;
            }
        }

        return 0;
    }

    // Index of the link this machine reaches the world by, leaving out the tunnel and the adapter of this path.
    private static uint Physical(string tunnelAdapter)
    {
        foreach (var item in NetworkAdapters.All())
        {
            // Every adapter of ours is skipped, not just this path's: the access point raises one of its own with
            // a gateway on it, and a session sent there would be taken again instead of leaving the machine.
            if (item.OperationalStatus != OperationalStatus.Up
                || item.NetworkInterfaceType == NetworkInterfaceType.Loopback
                || item.Name.StartsWith("AmneziaGeo", StringComparison.OrdinalIgnoreCase)
                || string.Equals(item.Name, tunnelAdapter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            try
            {
                var properties = item.GetIPProperties();
                if (properties.GatewayAddresses.Count == 0)
                {
                    continue;
                }

                return (uint)properties.GetIPv4Properties().Index;
            }
            catch (NetworkInformationException)
            {
            }
        }

        return 0;
    }
}
