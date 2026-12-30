using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class LinkedVpnEarlyLossTests
{
    private static readonly RecoveryStep[] Steps = [RecoveryStep.Rebind, RecoveryStep.Resolve, RecoveryStep.Restart];

    [Theory]
    [InlineData(true, false, "a", 5000, 32000)]
    [InlineData(true, true, "b", 5000, 32000)]
    [InlineData(false, true, "a", 5000, 32000)]
    [InlineData(true, true, "a", 10000, 120)]
    public async Task EarlyLossReturnsToTheFirstAvailableNode(
        bool hold,
        bool firstEchoLost,
        string available,
        int requestIntervalMs,
        int requestBytes)
    {
        var recovery = new LinkRecovery(Steps, jitterPercent: 0) { Held = hold };
        var switchedAt = 0;
        var probe = await ObserveAsync(firstEchoLost, 610, Sample).ConfigureAwait(false);

        Assert.InRange(switchedAt, 30_000, 65_000);
        Assert.Equal(hold, recovery.Stuck);
        if (firstEchoLost)
        {
            Assert.True(probe.InitialEchoesMissed);
            Assert.Equal(LinkHealth.LossUnknown, probe.RecentPercent);
        }
        else
        {
            Assert.True(probe.Answering);
            Assert.Equal(100, probe.RecentPercent);
        }

        var nodes = new LinkedVpnNode[]
        {
            new("a", "a.example", 443, true),
            new("b", "b.example", 443, false),
            new("c", "c.example", 443, false),
            new("d", "d.example", 443, false),
        };
        var calls = new List<string>();
        var ct = TestContext.Current.CancellationToken;
        var result = await LinkedVpnDial.RunAsync(nodes, Attempt, ct, failedId: "c").ConfigureAwait(false);

        Assert.True(result.Up);
        Assert.Equal("a", calls[0]);
        Assert.Equal(available, calls[^1]);
        Assert.DoesNotContain("c", calls);

        void Sample(
            LinkLossProbe current,
            int elapsed)
        {
            var received = elapsed == 0;
            var age = elapsed / 1000;
            var now = 1000L + elapsed;
            var sending = elapsed % requestIntervalMs == 0;
            var sent = sending ? requestBytes : 0;
            var sample = new LinkSample(sending, received, current.RecentPercent, false, age, sent)
            {
                InitialEchoesMissed = current.InitialEchoesMissed,
            };
            var step = recovery.Sample(sample, now);
            if (switchedAt == 0 && (recovery.Stuck || step == RecoveryStep.Restart))
            {
                switchedAt = elapsed;
            }
        }

        Task<DialOutcome> Attempt(
            LinkedVpnNode node,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            calls.Add(node.Id);
            var outcome = node.Id == available ? DialOutcome.Raised : DialOutcome.Failed(ConnectFailureReason.NoHandshake);
            return Task.FromResult(outcome);
        }
    }

    [Theory]
    [InlineData(0, 0, 0, false)]
    [InlineData(32, 5, 0, false)]
    [InlineData(120, 25, 0, false)]
    [InlineData(32000, 5, 10, false)]
    [InlineData(32000, 5, 0, true)]
    public async Task BlockedIcmpAloneDoesNotFailTheNode(
        int bytes,
        int sendEverySeconds,
        int receiveEverySeconds,
        bool renewed)
    {
        var recovery = new LinkRecovery(Steps, jitterPercent: 0) { Held = true };
        var probe = await ObserveAsync(true, 0, Sample).ConfigureAwait(false);

        Assert.True(probe.InitialEchoesMissed);
        Assert.False(recovery.Repairing);

        void Sample(
            LinkLossProbe current,
            int elapsed)
        {
            var seconds = elapsed / 1000;
            var recent = seconds == 0 || receiveEverySeconds > 0 && seconds % receiveEverySeconds == 0;
            var age = renewed ? seconds % 20 : seconds;
            var now = 1000L + elapsed;
            var sending = sendEverySeconds > 0 && seconds % sendEverySeconds == 0;
            var sent = sending ? bytes : 0;
            var sample = new LinkSample(sending, recent, current.RecentPercent, false, age, sent)
            {
                InitialEchoesMissed = current.InitialEchoesMissed,
            };

            var step = recovery.Sample(sample, now);

            Assert.Null(step);
        }
    }

    [Fact]
    public async Task UnansweredProbesDoNotCountAsApplicationTraffic()
    {
        var recovery = new LinkRecovery(Steps, jitterPercent: 0) { Held = true };
        var probe = await ObserveAsync(true, 0, Sample).ConfigureAwait(false);
        var more = probe.Attempts + 1;
        var traffic = probe.OtherTraffic(more);
        Assert.True(traffic);
        Assert.False(recovery.Repairing);

        void Sample(
            LinkLossProbe current,
            int elapsed)
        {
            var packets = current.Attempts;
            var other = current.OtherTraffic(packets);
            Assert.False(other);
            var age = elapsed / 1000;
            var initial = elapsed == 0;
            var sample = new LinkSample(true, initial, current.RecentPercent, false, age, 400)
            {
                InitialEchoesMissed = current.InitialEchoesMissed,
                ProbeOnly = !other,
            };
            var now = 1000L + elapsed;
            var step = recovery.Sample(sample, now);
            Assert.Null(step);
        }
    }

    [Fact]
    public async Task ASecondEchoAfterOneLossEstablishesTheMeasurement()
    {
        var probe = await ObserveAsync(true, int.MaxValue).ConfigureAwait(false);

        Assert.True(probe.Answering);
        Assert.False(probe.InitialEchoesMissed);
        Assert.Equal(0, probe.RecentPercent);
    }

    [Fact]
    public async Task EightReplacementsIgnoreLateAnswersFromPreviousSessions()
    {
        var replaced = new[] { 3, 1, 2, 4, 3, 1, 2, 4 };
        foreach (var node in replaced)
        {
            using var stop = new CancellationTokenSource();
            var response = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            var started = false;
            var targets = new[] { $"10.77.{node}.1" };
            var probe = new LinkLossProbe(targets, echo: (_, _, _) =>
            {
                started = true;
                return response.Task;
            });

            var run = probe.RunAsync(true, stop.Token);
            stop.Cancel();
            response.SetResult(1);
            await run.ConfigureAwait(false);

            Assert.True(started);
            Assert.False(probe.Answering);
            Assert.Equal(0, probe.Attempts);
        }
    }

    private static async Task<LinkLossProbe> ObserveAsync(
        bool firstEchoLost,
        int outageAt,
        Action<LinkLossProbe, int>? sample = null)
    {
        using var stop = new CancellationTokenSource();
        var now = 0;
        var tick = 0;
        var probe = default(LinkLossProbe);
        var targets = new[] { "10.77.3.1" };
        probe = new LinkLossProbe(targets, clock: () => now, echo: Echo, rest: Rest);
        await probe.RunAsync(true, stop.Token).ConfigureAwait(false);
        return probe;

        Task<int> Echo(
            System.Net.IPAddress target,
            int timeout,
            CancellationToken token)
        {
            token.ThrowIfCancellationRequested();
            var lost = now >= outageAt || firstEchoLost && now == 0;
            var rtt = lost ? -1 : 1;
            return Task.FromResult(rtt);
        }

        Task Rest(
            int pause,
            CancellationToken token)
        {
            now += pause;
            while (tick < now)
            {
                sample?.Invoke(probe!, tick);
                tick += 5000;
            }

            if (now >= 70_000)
            {
                stop.Cancel();
                token.ThrowIfCancellationRequested();
            }

            return Task.CompletedTask;
        }
    }
}
