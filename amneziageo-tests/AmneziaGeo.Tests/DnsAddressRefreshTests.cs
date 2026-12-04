using System.Net;
using System.Net.Sockets;

using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;

using Xunit;

namespace AmneziaGeo.Tests;

public sealed class DnsAddressRefreshTests
{
    private const string Name = "refresh.example";
    private const string Live = "127.0.0.1";
    private const string Stale = "127.0.0.2";

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RefusedAddressUsesFreshTunnelDnsEvenWhenAnotherAddressConnects(bool mixed)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var queries = 0;
        var resolver = new NameUpstream(DnsTransports.Plain, (query, _) =>
        {
            queries++;
            return Task.FromResult(DnsMessage.BuildAAnswer(query, [Live], 30));
        });

        var fresh = await DnsProxy.FindChangedAddressesAsync(Name, mixed ? [Live, Stale] : [Stale],
            resolver, NullLogger<DnsProxy>.Instance, port).ConfigureAwait(false);

        Assert.Equal(1, queries);
        Assert.Equal([Live], fresh);
        using var connection = new TcpClient();
        using var budget = new CancellationTokenSource(TimeSpan.FromSeconds(3));
        await connection.ConnectAsync(IPAddress.Parse(Assert.Single(fresh!)), port, budget.Token).ConfigureAwait(false);
    }

    [Fact]
    public async Task ARefusalAfterThreeWorkingAddressesAlsoRefreshesDns()
    {
        using var first = new TcpListener(IPAddress.Loopback, 0);
        first.Start();
        var port = ((IPEndPoint)first.LocalEndpoint).Port;
        using var second = new TcpListener(IPAddress.Parse("127.0.0.3"), port);
        using var third = new TcpListener(IPAddress.Parse("127.0.0.4"), port);
        second.Start();
        third.Start();
        var resolver = new NameUpstream(DnsTransports.Plain,
            (query, _) => Task.FromResult(DnsMessage.BuildAAnswer(query, [Live], 30)));

        var fresh = await DnsProxy.FindChangedAddressesAsync(Name, [Live, "127.0.0.3", "127.0.0.4", Stale],
            resolver, NullLogger<DnsProxy>.Instance, port).ConfigureAwait(false);

        Assert.Equal([Live], fresh);
    }

    [Fact]
    public async Task ConnectedAddressKeepsTheCachedDnsSet()
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var queries = 0;
        var resolver = new NameUpstream(DnsTransports.Plain, (query, _) =>
        {
            queries++;
            return Task.FromResult(DnsMessage.BuildAAnswer(query, [Stale], 30));
        });

        var fresh = await DnsProxy.FindChangedAddressesAsync(Name, [Live], resolver,
            NullLogger<DnsProxy>.Instance, port).ConfigureAwait(false);

        Assert.Equal(0, queries);
        Assert.Null(fresh);
    }

    [Theory]
    [InlineData("same")]
    [InlineData("empty")]
    [InlineData("unavailable")]
    public async Task RefusalKeepsTheCacheWithoutAChangedDnsAnswer(string dnsOutcome)
    {
        using var listener = new TcpListener(IPAddress.Loopback, 0);
        listener.Start();
        var port = ((IPEndPoint)listener.LocalEndpoint).Port;
        var queries = 0;
        var resolver = new NameUpstream(DnsTransports.Plain, (query, _) =>
        {
            queries++;
            return dnsOutcome switch
            {
                "empty" => Task.FromResult(DnsMessage.BuildNoData(query)),
                "unavailable" => Task.FromException<byte[]>(new IOException("DNS unavailable")),
                _ => Task.FromResult(DnsMessage.BuildAAnswer(query, [Stale], 30)),
            };
        });

        var fresh = await DnsProxy.FindChangedAddressesAsync(Name, [Stale], resolver,
            NullLogger<DnsProxy>.Instance, port).ConfigureAwait(false);

        Assert.Equal(1, queries);
        Assert.Null(fresh);
    }
}
