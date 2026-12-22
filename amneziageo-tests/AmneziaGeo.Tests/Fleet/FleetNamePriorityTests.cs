using System.Net;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Routing;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

public sealed class FleetNamePriorityTests
{
    private const string Host = "www.cloudflare.com";
    private const string First = "192.0.2.1";
    private const string Second = "192.0.2.2";
    private static readonly GeoDomain Category = new(GeoDomainKind.Domain, "cloudflare.com");
    private static readonly GeoDomain Exact = new(GeoDomainKind.Full, Host);
    private static readonly GeoDomain Named = new(GeoDomainKind.Domain, Host, Named: true);
    private static readonly IPAddress Local = IPAddress.Loopback;
    private static readonly byte[] Query = DnsMessage.BuildQuery(Host, 1);

    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public void TheMostSpecificRuleWinsInEitherOrder(bool reverse)
    {
        var category = Owner("C", [Category]);
        var full = Owner("B", [Exact]);
        var explicitHost = Owner("A", [Named]);
        var two = reverse ? new[] { full, category } : new[] { category, full };
        var all = reverse ? new[] { explicitHost, full, category } : new[] { category, full, explicitHost };

        var peer = FleetLentNames.Pick(two, "WWW.Cloudflare.com.");
        var named = FleetLentNames.Pick(all, Host);
        var subdomain = FleetLentNames.Pick(all, "api.www.cloudflare.com");
        var other = FleetLentNames.Pick(all, "api.cloudflare.com");

        Assert.Equal("B", peer.Owner);
        Assert.Equal("A", named.Owner);
        Assert.Equal("A", subdomain.Owner);
        Assert.Equal("C", other.Owner);
    }

    [Fact]
    public void TheLongestSuffixWinsEvenAgainstABroaderBlock()
    {
        var broad = Owner("A", [], block: [Category]);
        var narrow = new GeoDomain(GeoDomainKind.Domain, Host);
        var peer = Owner("B", [narrow]);

        var chosen = FleetLentNames.Pick([broad, peer], Host);
        var blocked = FleetLentNames.Pick([broad, peer], "api.cloudflare.com");

        Assert.Equal("B", chosen.Owner);
        Assert.Null(blocked.Owner);
        Assert.Equal(RouteVerdict.Block, blocked.LocalVerdict);
    }

    [Fact]
    public void EqualMatchesUseTheSamePrecedenceAsOneRuleList()
    {
        var a = Owner("A", [Named]);
        var b = Owner("B", [], direct: [Named]);
        var c = Owner("C", [], block: [Named]);
        var direct = FleetLentNames.Pick([a, b], Host);
        var blocked = FleetLentNames.Pick([c, b, a], Host);
        var local = c.Rules.Match(Host);
        var held = FleetLentNames.Pick([a], Host, local);

        Assert.Null(direct.Owner);
        Assert.Equal(RouteVerdict.Direct, direct.LocalVerdict);
        Assert.Equal(RouteVerdict.Block, blocked.LocalVerdict);
        Assert.Equal(RouteVerdict.Block, held.LocalVerdict);
    }

    [Fact]
    public async Task APeerOutranksTheLocalCategoryAndItsCachedAnswer()
    {
        var proxy = Proxy([Category]);
        var local = await Resolve(proxy).ConfigureAwait(false);
        var peer = Owner("A", [Named]);
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here), Answer);
        var delegated = await Resolve(proxy).ConfigureAwait(false);
        var departed = proxy.Departed([Host]);
        var addresses = DnsMessage.Addresses(delegated);
        var learned = proxy.Learn(Host, addresses, _ => false);

        CheckAddress(local, First);
        CheckAddress(delegated, Second);
        var removed = Assert.Single(departed);
        Assert.Equal(RouteVerdict.None, removed.Verdict);
        Assert.Equal(RouteVerdict.None, learned);
    }

    [Fact]
    public async Task ThePeerRuleOutranksABroaderDirectRuleWithALanResolver()
    {
        var proxy = Proxy([], [Category]);
        var before = proxy.PathOf(Host);
        var peer = Owner("B", [Named]);
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here), Answer);
        var after = proxy.PathOf(Host);
        var answer = await Resolve(proxy).ConfigureAwait(false);

        Assert.Equal(DnsProxy.NamePath.Lan, before);
        Assert.Equal(DnsProxy.NamePath.Open, after);
        CheckAddress(answer, Second);
    }

    [Fact]
    public async Task ALocalNamedHostWinsOverAFullGeoSiteEntry()
    {
        var proxy = Proxy([Named]);
        var peer = Owner("B", [Exact]);
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here), Answer);
        var answer = await Resolve(proxy).ConfigureAwait(false);
        var verdict = proxy.NameVerdict(Host);

        Assert.Equal(RouteVerdict.Proxy, verdict);
        CheckAddress(answer, First);
    }

    [Fact]
    public async Task APeerThatCannotAnswerDoesNotFallBackToLocalDns()
    {
        var proxy = Proxy([Category]);
        var peer = Owner("A", [Named]);
        var requests = 0;
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here), Fetch);

        var failed = await Resolve(proxy).ConfigureAwait(false);
        var retry = await Resolve(proxy).ConfigureAwait(false);

        var code = failed[3] & 15;
        Assert.Equal(2, code);
        CheckAddress(retry, Second);
        Assert.Equal(2, requests);

        Task<IReadOnlyList<string>> Fetch(string owner, string name)
        {
            requests++;
            return requests == 1 ? Task.FromResult<IReadOnlyList<string>>([]) : Answer(owner, name);
        }
    }

    [Fact]
    public async Task AnInFlightAnswerFromThePreviousPeerCannotPopulateTheCache()
    {
        var proxy = Proxy([Category]);
        var peer = Owner("A", [Named]);
        var gate = new TaskCompletionSource<IReadOnlyList<string>>(TaskCreationOptions.RunContinuationsAsynchronously);
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here),
            (owner, name) => owner == "A" ? gate.Task : Answer(owner, name));
        var pending = Resolve(proxy);
        peer = Owner("B", [Named]);
        proxy.RefreshLentNames();
        gate.SetResult([First]);
        var rejected = await pending.ConfigureAwait(false);
        var answer = await Resolve(proxy).ConfigureAwait(false);

        var code = rejected[3] & 15;
        Assert.Equal(2, code);
        CheckAddress(answer, Second);
    }

    [Fact]
    public async Task ChangingACategoryToANamedRuleExpiresTheDelegatedAnswer()
    {
        var category = new GeoDomain(GeoDomainKind.Domain, Host);
        var proxy = Proxy([category]);
        var peer = Owner("B", [Exact]);
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here), Answer);
        var delegated = await Resolve(proxy).ConfigureAwait(false);

        var invalidate = proxy.UpdateBuckets([], [], [Named]);
        var local = await Resolve(proxy).ConfigureAwait(false);

        Assert.True(invalidate);
        CheckAddress(delegated, Second);
        CheckAddress(local, First);
    }

    [Fact]
    public async Task AnExpiredAnswerIsNotReusedWhenTheOwnerCannotResolve()
    {
        var clock = 0L;
        var proxy = Proxy([Category], clock: () => clock);
        var peer = Owner("B", [Named]);
        var asks = 0;
        proxy.SetRouteTtl(5);
        proxy.SetLentNames((name, here) => FleetLentNames.Pick([peer], name, here), Fetch);

        var fresh = await Resolve(proxy).ConfigureAwait(false);
        clock = 4000;
        var cached = await Resolve(proxy).ConfigureAwait(false);
        clock = 5000;
        var failed = await Resolve(proxy).ConfigureAwait(false);

        CheckAddress(fresh, Second);
        CheckAddress(cached, Second);
        var code = failed[3] & 15;
        Assert.Equal(2, code);
        Assert.Equal(2, asks);

        Task<IReadOnlyList<string>> Fetch(string owner, string name)
        {
            asks++;
            return asks == 1 ? Answer(owner, name) : Task.FromResult<IReadOnlyList<string>>([]);
        }
    }

    [Fact]
    public async Task AFailedAnswerCannotDelegateAddressesFromAPartialReply()
    {
        var peer = Proxy([Named], resolve: Failed);
        var addresses = await peer.CarryAsync(Host).ConfigureAwait(false);
        Assert.Empty(addresses);

        static Task<byte[]> Failed(byte[] query, CancellationToken token)
        {
            var response = DnsMessage.BuildAAnswer(query, [Second], 30);
            response[3] |= 2;
            return Task.FromResult(response);
        }
    }

    private static FleetLentOwner Owner(
        string name,
        IReadOnlyList<GeoDomain> domains,
        IReadOnlyList<GeoDomain>? direct = null,
        IReadOnlyList<GeoDomain>? block = null)
    {
        var geo = new TunnelGeo(name, true, [], [], domains, [], DirectDomains: direct, BlockDomains: block);
        return FleetLentOwner.From(geo);
    }

    private static DnsProxy Proxy(
        IReadOnlyList<GeoDomain> rules,
        IReadOnlyList<GeoDomain>? direct = null,
        Func<long>? clock = null,
        Func<byte[], CancellationToken, Task<byte[]>>? resolve = null)
    {
        resolve ??= Ask;
        var local = new NameUpstream(DnsTransports.Plain, resolve);
        var directRules = direct ?? [];
        return new DnsProxy(rules, [], Local, Local, Local, [Local], true, [], directRules, null,
            NullLogger<DnsProxy>.Instance, stripV6: false, listen: false, dnsTransport: DnsTransports.Plain, tunnelResolver: local)
        {
            CacheTime = clock ?? (() => Environment.TickCount64),
        };

        static Task<byte[]> Ask(byte[] query, CancellationToken token)
        {
            var answer = DnsMessage.BuildAAnswer(query, [First], 30);
            return Task.FromResult(answer);
        }
    }

    private static Task<IReadOnlyList<string>> Answer(string owner, string name)
    {
        return Task.FromResult<IReadOnlyList<string>>([Second]);
    }

    private static async Task<byte[]> Resolve(DnsProxy proxy)
    {
        var answer = await proxy.AnswerAsync(Query, CancellationToken.None).ConfigureAwait(false);
        Assert.NotNull(answer);
        return answer;
    }

    private static void CheckAddress(byte[] answer, string expected)
    {
        var addresses = DnsMessage.Addresses(answer);
        var ip = Assert.Single(addresses);
        var value = ip.ToString();
        Assert.Equal(expected, value);
    }
}
