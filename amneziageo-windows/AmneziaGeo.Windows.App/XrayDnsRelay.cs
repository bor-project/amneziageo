using System.Net;
using System.Net.Sockets;
using System.Text.Json.Nodes;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;

namespace AmneziaGeo.Windows.App;

internal sealed class XrayDnsRelay : IDisposable
{
    private static readonly TimeSpan _timeout = TimeSpan.FromSeconds(2);
    private readonly TcpListener _reservation;
    private readonly Semaphore? _fakePool;
    private readonly IPEndPoint _endpoint;
    private DohResolver? _directDoh;

    /// <summary>
    /// ctor
    /// </summary>
    public XrayDnsRelay(bool fake)
    {
        _reservation = new TcpListener(IPAddress.Loopback, 0);
        _reservation.Start();
        try
        {
            _endpoint = (IPEndPoint)_reservation.LocalEndpoint;
            if (fake)
            {
                (_fakePool, FakeRange) = ReservePool();
            }

            Upstream = new NameUpstream(DnsTransports.Plain, AskAsync);
        }
        catch
        {
            _reservation.Stop();
            throw;
        }
    }

    public string? FakeRange { get; }
    public NameUpstream Upstream { get; }
    public IPAddress? DirectAddress { get; private set; }
    public NameUpstream? DirectUpstream { get; private set; }

    public async Task<XrayDnsInput> CreateInputAsync(
        XrayTunOptions options,
        IReadOnlyList<string> resolvers,
        RouteManager routes,
        CancellationToken ct)
    {
        var fallback = resolvers.FirstOrDefault(value => IPAddress.TryParse(value, out _)) ?? "1.1.1.1";
        var hosts = await BootstrapAsync(options, ct).ConfigureAwait(false);
        if (options.UseProfileDns && options.DirectDns.Length > 0)
        {
            await OpenDirectAsync(options.DirectDns, options.BootstrapDns, routes, ct).ConfigureAwait(false);
        }

        return new XrayDnsInput(_endpoint.Port, fallback, FakeRange, hosts);
    }

    public void ReleasePort() => _reservation.Stop();

    public void Dispose()
    {
        _reservation.Stop();
        _directDoh?.Dispose();
        if (_fakePool is not null)
        {
            _fakePool.Release();
            _fakePool.Dispose();
        }
    }

    private Task<byte[]> AskAsync(byte[] query, CancellationToken ct)
    {
        return StreamDns.AskAsync(query, _endpoint, _timeout, ct: ct);
    }

    private async Task OpenDirectAsync(string value, string bootstrap, RouteManager routes, CancellationToken ct)
    {
        if (IPAddress.TryParse(value, out var address))
        {
            DirectAddress = address;
            return;
        }

        var uri = new Uri(value);
        var addresses = IPAddress.TryParse(uri.IdnHost, out var literal)
            ? [literal]
            : await ResolveAsync(uri.IdnHost, bootstrap, ct).ConfigureAwait(false);
        var reachable = addresses.FirstOrDefault(item => routes.ReachesBeside(item));
        if (reachable is null)
        {
            throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "No address of the direct DNS server is reachable.");
        }

        DirectAddress = reachable;
        _directDoh = new DohResolver(value, reachable, _timeout, Pin, useProxy: false);
        DirectUpstream = new NameUpstream(DnsTransports.Doh, _directDoh.AskAsync, encrypted: _directDoh.AskAsync);

        void Pin(Socket socket)
        {
            var (_, index) = routes.EndpointHop(reachable);
            if (index == 0)
            {
                throw new SocketException((int)SocketError.NetworkUnreachable);
            }

            UnicastInterface.Pin(socket, index);
        }
    }

    private static async Task<IReadOnlyList<IPAddress>> ResolveAsync(string host, string bootstrap, CancellationToken ct)
    {
        if (!IPAddress.TryParse(bootstrap, out var resolver))
        {
            return await Dns.GetHostAddressesAsync(host, ct).ConfigureAwait(false);
        }

        var query = DnsMessage.BuildQuery(host, 1);
        var answer = await StreamDns.AskAsync(query, resolver, _timeout, ct: ct).ConfigureAwait(false);
        return DnsMessage.Addresses(answer);
    }

    private static (Semaphore Lease, string Range) ReservePool()
    {
        for (var index = 0; index < 32; index++)
        {
            var name = $"Global\\AmneziaGeo.Xray.FakeDns.{index}";
            var lane = new Semaphore(1, 1, name);
            if (lane.WaitOne(0))
            {
                return (lane, $"198.18.{128 + index * 4}.0/22");
            }

            lane.Dispose();
        }

        throw new ConnectFailureException(ConnectFailureReason.TunnelSetupFailed, "No Xray FakeDNS address pool is available.");
    }

    private static async Task<JsonObject?> BootstrapAsync(XrayTunOptions options, CancellationToken ct)
    {
        if (!options.UseProfileDns || options.UseJsonDns
            || !IPAddress.TryParse(options.BootstrapDns, out var resolver)
            || !Uri.TryCreate(options.RemoteDns, UriKind.Absolute, out var upstream)
            || IPAddress.TryParse(upstream.IdnHost, out _))
        {
            return null;
        }

        var query = DnsMessage.BuildQuery(upstream.IdnHost, 1);
        var answer = await StreamDns.AskAsync(query, resolver, _timeout, ct: ct).ConfigureAwait(false);
        var values = new JsonArray();
        foreach (var ip in DnsMessage.Addresses(answer))
        {
            var value = ip.ToString();
            values.Add(value);
        }

        if (values.Count == 0)
        {
            throw new ConnectFailureException(ConnectFailureReason.UnderlayUnreachable, "Bootstrap DNS did not resolve the Xray DNS server.");
        }

        return new JsonObject { [upstream.IdnHost] = values };
    }
}
