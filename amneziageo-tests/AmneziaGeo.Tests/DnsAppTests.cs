using System.Diagnostics;
using System.Net;
using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// A name a program routed through the tunnel asks is looked up behind the tunnel from its first query: the answer
/// waits for the report of its asker.
/// </summary>
public sealed class DnsAppTests
{
    private const string Name = "www.lent.example";
    private const string LentAddress = "192.0.2.7";

    // A resolver nothing of this set answers from.
    private static readonly IPAddress Nowhere = IPAddress.Parse("192.0.2.53");
    private static readonly byte[] Query = DnsMessage.BuildQuery(Name, 1);

    [WindowsFact("checks the DNS caller after PID reuse")]
    public void DelayedQueryMatchesOnlyItsOriginalProcess()
    {
        const uint pid = 4294967294;
        var (_, tracker, _) = Tunneling();
        using var lifetime = tracker;
        tracker.NoteStart(pid, @"C:\apps\probe.exe", 100);
        tracker.Report(pid, "first.example", 110);
        tracker.NoteStart(pid, @"C:\apps\other.exe", 200);
        tracker.Report(pid, "second.example", 210);
        tracker.Report(pid, "late.example", 150);
        tracker.Report(pid, "unknown.example", 50);

        Assert.True(tracker.IsTunneled("first.example"));
        Assert.False(tracker.IsTunneled("second.example"));
        Assert.True(tracker.IsTunneled("late.example"));
        Assert.False(tracker.IsTunneled("unknown.example"));
    }

    [WindowsFact("checks the DNS caller before a matching process starts")]
    public void NewProcessCannotClaimAnOlderQuery()
    {
        const uint pid = 4294967294;
        var (_, tracker, _) = Tunneling();
        using var lifetime = tracker;
        tracker.NoteStart(pid, @"C:\apps\other.exe", 100);
        tracker.NoteStart(pid, @"C:\apps\probe.exe", 200);
        tracker.Report(pid, "old.example", 150);
        tracker.Report(pid, "new.example", 210);

        Assert.False(tracker.IsTunneled("old.example"));
        Assert.True(tracker.IsTunneled("new.example"));
        Assert.True(tracker.AskedSince("old.example", 0));
    }

    [WindowsFact("checks process creation time against DNS issue time")]
    public void LiveProcessCannotClaimAQueryBeforeItsStart()
    {
        var (_, tracker, _) = Tunneling(ThisProgram);
        using var lifetime = tracker;
        var pid = (uint)Environment.ProcessId;
        tracker.Report(pid, Name, 1);
        Assert.False(tracker.IsTunneled(Name));
    }

    [WindowsFact("the wait for the asker raises the timer resolution through winmm")]
    public async Task AnAskOfSuchAProgramReportedWhileTheAnswerWaits_IsLookedUpBehindTheTunnel()
    {
        var (proxy, tracker, lent) = Tunneling(ThisProgram);
        tracker.Waiting += _ => tracker.Report((uint)Environment.ProcessId, Name);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var answer = await proxy.AnswerAsync(Query, patience.Token);

        // The lookup took the resolver behind the tunnel, whatever that one answers here, and not the other tunnel
        // of the set.
        Assert.DoesNotContain(LentAddress, DnsMessage.Addresses(answer!).Select(address => address.ToString()));
        Assert.Equal(0, lent.Asked);
        Assert.True(tracker.IsTunneled(Name));
    }

    [WindowsFact("the wait for the asker raises the timer resolution through winmm")]
    public async Task AnAnswerWhoseAskerIsNotReported_WaitsAShortWhileAndIsLookedUpAsBefore()
    {
        var (proxy, _, lent) = Tunneling();

        var clock = Stopwatch.StartNew();
        var answer = await proxy.AnswerAsync(Query, CancellationToken.None);

        Assert.Equal([LentAddress], DnsMessage.Addresses(answer!).Select(address => address.ToString()));
        Assert.InRange(clock.ElapsedMilliseconds, 19, 3000);
        Assert.Equal(1, lent.Asked);
    }

    [WindowsFact("the wait for the asker raises the timer resolution through winmm")]
    public async Task AnAskOfAnotherProgram_EndsTheWaitAndKeepsTheNameWhereItWas()
    {
        var (proxy, tracker, lent) = Tunneling();

        var answering = proxy.AnswerAsync(Query, CancellationToken.None);
        await Task.Delay(5);
        tracker.Report((uint)Environment.ProcessId, Name);
        var answer = await answering;

        Assert.Equal([LentAddress], DnsMessage.Addresses(answer!).Select(address => address.ToString()));
        Assert.Equal(1, lent.Asked);
        Assert.False(tracker.IsTunneled(Name));
    }

    [Fact]
    public async Task WithProgramsRoutedThroughTheTunnel_TheSystemKeepsNoAnswer()
    {
        var (proxy, tracker, _) = Tunneling();
        tracker.NoteAsked(Name);

        var answer = await proxy.AnswerAsync(Query, CancellationToken.None);

        Assert.Equal(0, DnsMessage.MinTtl(answer!));
    }

    [WindowsFact("the wait for the asker raises the timer resolution through winmm")]
    public async Task AnAskOfSuchAProgramAfterAnotherProgramGotTheName_IsLookedUpBehindTheTunnel()
    {
        var (proxy, tracker, lent) = Tunneling(ThisProgram);
        tracker.NameLearned += proxy.InvalidateName;
        tracker.NoteAsked(Name);
        var first = await proxy.AnswerAsync(Query, CancellationToken.None);
        await Task.Delay(150);
        tracker.Waiting += _ => tracker.Report((uint)Environment.ProcessId, Name);
        using var patience = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        var answer = await proxy.AnswerAsync(Query, patience.Token);

        Assert.Equal([LentAddress], DnsMessage.Addresses(first!).Select(address => address.ToString()));
        Assert.DoesNotContain(LentAddress, DnsMessage.Addresses(answer!).Select(address => address.ToString()));
        Assert.Equal(1, lent.Asked);
    }

    [WindowsFact("matches the DNS caller by Windows process id")]
    public void ReplacingRulesClearsMarksAndPidDecisions()
    {
        var matcher = new AppMatcher([ThisProgram], NullLogger<AppMatcher>.Instance);
        using var tracker = new AppDnsTracker(matcher, NullLogger<AppDnsTracker>.Instance);
        var pid = (uint)Environment.ProcessId;
        tracker.Report(pid, Name);
        Assert.True(tracker.IsTunneled(Name));

        matcher.Reload(["name=other-probe.exe"]);
        tracker.Refresh();
        Assert.False(tracker.IsTunneled(Name));
        Assert.False(tracker.AskedSince(Name, 0));
        tracker.Report(pid, Name);
        Assert.False(tracker.IsTunneled(Name));

        matcher.Reload([]);
        tracker.Refresh();
        tracker.MarkName(Name);
        Assert.False(tracker.IsTunneled(Name));
    }

    [Fact]
    public Task Ipv6AnswersRespectApplicationChanges() => CheckIpv6Async();

    private static async Task CheckIpv6Async()
    {
        var matcher = new AppMatcher([], NullLogger<AppMatcher>.Instance);
        using var tracker = new AppDnsTracker(matcher, NullLogger<AppDnsTracker>.Instance);
        var upstream = new NameUpstream(DnsTransports.Plain, (query, _) =>
        {
            var packet = DnsMessage.BuildNoData(query);
            var response = new List<byte>(packet);
            response[7] = 1;
            response.AddRange([0xc0, 0x0c, 0, 28, 0, 1, 0, 0, 0, 60, 0, 16]);
            var address = IPAddress.IPv6Loopback.GetAddressBytes();
            response.AddRange(address);
            var bytes = response.ToArray();
            return Task.FromResult(bytes);
        });
        var domain = new GeoDomain(GeoDomainKind.Domain, Name);
        var proxy = new DnsProxy([domain], [], Nowhere, Nowhere, null, [], true, [], [], null,
            NullLogger<DnsProxy>.Instance, stripV6: false, appDns: tracker, listen: false,
            dnsTransport: DnsTransports.Plain, tunnelResolver: upstream);
        var query = DnsMessage.BuildQuery(Name, 28);
        matcher.Reload(["name=probe.exe"]);
        proxy.RefreshApplications(true, false);
        tracker.MarkName(Name);
        var answer = await proxy.AnswerAsync(query, CancellationToken.None).ConfigureAwait(false);
        Assert.NotNull(answer);
        var ttl = DnsMessage.MinTtl(answer);
        var addresses = DnsMessage.Addresses(answer);
        Assert.Equal(0, ttl);
        Assert.Equal([IPAddress.IPv6Loopback], addresses);

        matcher.Reload([]);
        proxy.RefreshApplications(true, false);
        Assert.False(tracker.IsTunneled(Name));
        answer = await proxy.AnswerAsync(query, CancellationToken.None).ConfigureAwait(false);
        Assert.NotNull(answer);
        ttl = DnsMessage.MinTtl(answer);
        Assert.Equal(60, ttl);
    }

    // The rule that names the test host itself.
    private static string ThisProgram => $"path={Environment.ProcessPath}";

    // A proxy with programs routed through the tunnel, answering www.lent.example through another tunnel of the set
    // unless a program of the rule asked it.
    private static (DnsProxy Proxy, AppDnsTracker Tracker, Lent Lent) Tunneling(string rule = "name=probe.exe")
    {
        var tracker = new AppDnsTracker(new AppMatcher([rule], NullLogger<AppMatcher>.Instance), NullLogger<AppDnsTracker>.Instance);
        var proxy = new DnsProxy([], [], Nowhere, Nowhere, null, [], true, [], [], null, NullLogger<DnsProxy>.Instance, stripV6: false, appDns: tracker, listen: false, dnsTransport: DnsTransports.Plain);
        var lent = new Lent();
        proxy.SetLentNames((name, local) => name.EndsWith("lent.example", StringComparison.Ordinal) ? new FleetNameMatch(null, "second") : new FleetNameMatch(local, null), lent.CarryAsync);
        return (proxy, tracker, lent);
    }

    // The other tunnel of the set: answers every name with one address and counts the asks.
    private sealed class Lent
    {
        private int _asked;

        public int Asked => _asked;

        public Task<IReadOnlyList<string>> CarryAsync(string owner, string name)
        {
            Interlocked.Increment(ref _asked);
            return Task.FromResult<IReadOnlyList<string>>([LentAddress]);
        }
    }
}
