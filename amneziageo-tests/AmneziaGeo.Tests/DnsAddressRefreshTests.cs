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
    public async Task ConnectedAddressDoesNotForceAnEarlyRefresh()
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

    [Theory]
    [InlineData(0, 0)]
    [InlineData(1, 1)]
    [InlineData(60, 60)]
    [InlineData(86400, 300)]
    public async Task TunnelAnswersRespectZeroShortAndLongLifetimes(int ttl, int lifetime)
    {
        var now = 0L;
        var queries = 0;
        var proxy = Tunnel(() => now, query => Task.FromResult(
            DnsMessage.BuildAAnswer(query, ++queries == 1 ? [Live] : [Stale], ttl)));

        var first = await QueryAsync(proxy).ConfigureAwait(false);
        Assert.Equal(lifetime, DnsMessage.MinTtl(first));
        Assert.Equal(Live, Address(first));
        if (lifetime > 0)
        {
            now = lifetime * 1000L - 1;
            Assert.Equal(Live, Address(await QueryAsync(proxy).ConfigureAwait(false)));
            Assert.Equal(1, queries);
        }

        now = lifetime * 1000L;
        Assert.Equal(Stale, Address(await QueryAsync(proxy).ConfigureAwait(false)));
        Assert.Equal(2, queries);
    }

    [Fact]
    public async Task ExpiringOneDomainOnlyRefreshesItsRequestedFamily()
    {
        const string other = "more.refresh.example";
        var now = 0L;
        var queries = new List<(string? Name, int Type)>();
        var proxy = Tunnel(() => now, query =>
        {
            var name = DnsMessage.QuestionName(query);
            var type = DnsMessage.QuestionType(query);
            queries.Add((name, type));
            if (type == 28)
            {
                var response = DnsMessage.BuildNoData(query).ToList();
                response[7] = 1;
                response.AddRange([0xc0, 0x0c, 0, 28, 0, 1, 0, 0, 0, 60, 0, 16]);
                response.AddRange(IPAddress.IPv6Loopback.GetAddressBytes());
                return Task.FromResult(response.ToArray());
            }

            return Task.FromResult(DnsMessage.BuildAAnswer(query, [Live], name == Name ? 1 : 60));
        });

        var v6 = DnsMessage.BuildQuery(Name, 28);
        var second = DnsMessage.BuildQuery(other, 1);
        await QueryAsync(proxy).ConfigureAwait(false);
        await proxy.AnswerAsync(v6, CancellationToken.None).ConfigureAwait(false);
        await proxy.AnswerAsync(second, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(3, queries.Count);
        queries.Clear();

        now = 1001;
        await QueryAsync(proxy).ConfigureAwait(false);
        var cachedV6 = await proxy.AnswerAsync(v6, CancellationToken.None).ConfigureAwait(false);
        var cachedOther = await proxy.AnswerAsync(second, CancellationToken.None).ConfigureAwait(false);
        Assert.Equal(IPAddress.IPv6Loopback.ToString(), Address(cachedV6!));
        Assert.Equal(Live, Address(cachedOther!));
        Assert.Equal((Name, 1), Assert.Single(queries));
    }

    [Fact]
    public async Task GatewayAndDnsShareOnlyUnexpiredTunnelAnswers()
    {
        var now = 0L;
        var queries = 0;
        var proxy = Tunnel(() => now, query => Task.FromResult(
            DnsMessage.BuildAAnswer(query, ++queries <= 2 ? [Live] : [Stale], 2)));

        Assert.Equal(Live, Address(await QueryAsync(proxy).ConfigureAwait(false)));
        now = 2000;
        Assert.Equal(Live, Assert.Single(await proxy.TunnelAddressesAsync(Name).ConfigureAwait(false)).ToString());
        now = 3999;
        Assert.Equal(Live, Address(await QueryAsync(proxy).ConfigureAwait(false)));
        Assert.Equal(2, queries);
        now = 4000;
        Assert.Equal(Stale, Assert.Single(await proxy.TunnelAddressesAsync(Name).ConfigureAwait(false)).ToString());
        Assert.Equal(Stale, Address(await QueryAsync(proxy).ConfigureAwait(false)));
        Assert.Equal(3, queries);
        proxy.ClearCache();
        await QueryAsync(proxy).ConfigureAwait(false);
        Assert.Equal(4, queries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task TemporaryFailureNeverExtendsTheGracePeriod(bool timeout)
    {
        var now = 0L;
        var queries = 0;
        var proxy = Tunnel(() => now, query => ++queries switch
        {
            1 => Task.FromResult(DnsMessage.BuildAAnswer(query, [Live], 1)),
            5 => Task.FromResult(DnsMessage.BuildAAnswer(query, [Stale], 60)),
            _ when timeout => Task.FromException<byte[]>(new TimeoutException()),
            _ => Task.FromResult(DnsMessage.BuildServFail(query))
        });

        await QueryAsync(proxy).ConfigureAwait(false);
        now = 1000;
        var fallback = await QueryAsync(proxy).ConfigureAwait(false);
        Assert.Equal(Live, Address(fallback));
        Assert.Equal(0, DnsMessage.MinTtl(fallback));
        now = 60999;
        Assert.Equal(Live, Address(await QueryAsync(proxy).ConfigureAwait(false)));
        now = 61000;
        Assert.Empty(DnsMessage.Addresses(await QueryAsync(proxy).ConfigureAwait(false)));
        Assert.Equal(Stale, Address(await QueryAsync(proxy).ConfigureAwait(false)));
        Assert.Equal(5, queries);
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task NegativeAnswerPreventsReusingThePreviousAddress(bool missingName)
    {
        var now = 0L;
        var queries = 0;
        var proxy = Tunnel(() => now, query => Task.FromResult(++queries switch
        {
            1 => DnsMessage.BuildAAnswer(query, [Live], 1),
            2 => missingName ? DnsMessage.BuildNxDomain(query) : DnsMessage.BuildNoData(query),
            _ => DnsMessage.BuildServFail(query)
        }));

        await QueryAsync(proxy).ConfigureAwait(false);
        now = 1000;
        var negative = await QueryAsync(proxy).ConfigureAwait(false);
        Assert.Equal(missingName ? 3 : 0, negative[3] & 15);
        Assert.Empty(DnsMessage.Addresses(negative));
        Assert.Empty(DnsMessage.Addresses(await QueryAsync(proxy).ConfigureAwait(false)));
    }

    [Fact]
    public async Task ConcurrentExpiredQueriesShareOneRefreshAndKeepTheirIds()
    {
        var now = 0L;
        var queries = 0;
        var next = new TaskCompletionSource<byte[]>(TaskCreationOptions.RunContinuationsAsynchronously);
        var proxy = Tunnel(() => now, query => ++queries == 1
            ? Task.FromResult(DnsMessage.BuildAAnswer(query, [Live], 1))
            : next.Task);

        await QueryAsync(proxy).ConfigureAwait(false);
        now = 1000;
        var pending = Enumerable.Range(1, 12).Select(id => QueryAsync(proxy, (byte)id)).ToArray();
        next.SetResult(DnsMessage.BuildAAnswer(DnsMessage.BuildQuery(Name, 1), [Stale], 20));
        var answers = await Task.WhenAll(pending).ConfigureAwait(false);
        Assert.Equal(2, queries);
        Assert.All(answers, (answer, index) =>
        {
            Assert.Equal(Stale, Address(answer));
            Assert.Equal((byte)(index + 1), answer[1]);
        });
    }

    private static DnsProxy Tunnel(Func<long> clock, Func<byte[], Task<byte[]>> resolve)
    {
        var resolver = new NameUpstream(DnsTransports.Plain, (query, _) => resolve(query));
        return new DnsProxy([new GeoDomain(GeoDomainKind.Domain, Name)], [], IPAddress.Loopback, IPAddress.Loopback,
            null, [], false, [], [], null, NullLogger<DnsProxy>.Instance, stripV6: false, listen: false,
            dnsTransport: DnsTransports.Plain, tunnelResolver: resolver) { CacheTime = clock };
    }

    private static async Task<byte[]> QueryAsync(DnsProxy proxy, byte id = 0)
    {
        var query = DnsMessage.BuildQuery(Name, 1);
        query[1] = id;
        return Assert.IsType<byte[]>(await proxy.AnswerAsync(query, CancellationToken.None).ConfigureAwait(false));
    }

    private static string Address(byte[] answer) => Assert.Single(DnsMessage.Addresses(answer)).ToString();
}
