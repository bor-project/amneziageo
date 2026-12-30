using System.Threading.Channels;
using AmneziaGeo.Ipc.Fleet;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests.Fleet;

#pragma warning disable xUnit1030
public sealed class FleetWintunRetryTests
{
    private static readonly TimeSpan Guard = TimeSpan.FromSeconds(3);

    [Theory]
    [InlineData(true, false, 30)]
    [InlineData(false, false, 12)]
    [InlineData(false, true, 12)]
    public async Task OrdinaryDeadlinesStayBounded(bool promotion, bool retry, int seconds)
    {
        var clock = new Clock();
        var live = new FleetLive();
        var changed = live.ChangeToken;
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var member = Start(stop);
        var waiting = FleetHostedService.SettleAsync(member, live, promotion, token, clock);
        if (retry)
        {
            member.Control.BeginWintunRetry();
        }

        var expire = await clock.ExpectAsync(seconds).ConfigureAwait(false);
        expire();
        await waiting.WaitAsync(Guard, token).ConfigureAwait(false);
        Assert.True(changed.IsCancellationRequested);
    }

    [Fact]
    public async Task ASecondQuickRetryCannotMoveTheAbsoluteDeadline()
    {
        var clock = new Clock();
        var live = new FleetLive();
        var fleet = new FleetControl(live);
        var order = new[] { "awg", "xray" };
        fleet.SetOrder(order);
        fleet.Add("awg");
        fleet.Add("xray");
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var member = Start(stop);
        live.Publish("awg", member.Control, member.Duties);
        var xray = new AgentControl();
        xray.SetRunning(true);
        xray.SetConnected(true);
        var backup = fleet.For("xray");
        live.Publish("xray", xray, backup);
        var changed = live.ChangeToken;

        var waiting = FleetHostedService.SettleAsync(member, live, true, token, clock);
        var first = await clock.ExpectAsync(30).ConfigureAwait(false);
        clock.SetTime(18);
        member.Control.BeginWintunRetry();
        first();
        await clock.ExpectAsync(30).ConfigureAwait(false);
        Assert.False(waiting.IsCompleted);
        clock.SetTime(42);
        member.Control.BeginWintunRetry();
        member.Control.SignalStatus();
        var last = await clock.ExpectAsync(18).ConfigureAwait(false);
        Assert.False(changed.IsCancellationRequested);
        last();
        await waiting.WaitAsync(Guard, token).ConfigureAwait(false);
        Assert.True(changed.IsCancellationRequested);
        var fallen = live.Fallen();
        fleet.RefreshCarrier(fallen);
        Assert.Equal("xray", fleet.Carrier);
    }

    [Theory]
    [InlineData("success", false)]
    [InlineData("cancel", false)]
    [InlineData("ended", true)]
    [InlineData("backoff", true)]
    public async Task TheExtendedWaitEndsWithTheAttemptOrChange(string result, bool review)
    {
        var clock = new Clock();
        var live = new FleetLive();
        var changed = live.ChangeToken;
        var token = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(token);
        var member = Start(stop);
        var waiting = FleetHostedService.SettleAsync(member, live, true, stop.Token, clock);
        var first = await clock.ExpectAsync(30).ConfigureAwait(false);
        member.Control.BeginWintunRetry();
        first();
        await clock.ExpectAsync(30).ConfigureAwait(false);
        Assert.False(waiting.IsCompleted);
        clock.SetTime(35);
        switch (result)
        {
            case "success":
                member.Control.SetConnected(true);
                member.Control.SignalStatus();
                break;
            case "cancel":
                stop.Cancel();
                break;
            case "ended":
                member.Control.EndWintunRetry();
                break;
            case "backoff":
                member.Control.NextRetry();
                member.Control.SignalStatus();
                break;
        }

        await waiting.WaitAsync(Guard, token).ConfigureAwait(false);
        Assert.Equal(review, changed.IsCancellationRequested);

        member.Control.SetRunning(true);
        var next = FleetHostedService.SettleAsync(member, live, true, token, clock);
        var expire = await clock.ExpectAsync(30).ConfigureAwait(false);
        expire();
        await next.WaitAsync(Guard, token).ConfigureAwait(false);
    }

    private static FleetMember Start(CancellationTokenSource stop)
    {
        var control = new AgentControl();
        control.SetRunning(true);
        return new FleetMember("awg", TunnelDuties.Sole, 0, control, stop, Task.CompletedTask);
    }

    private sealed class Clock : TimeProvider
    {
        private readonly Channel<(TimeSpan Delay, Action Fire)> _timers = Channel.CreateUnbounded<(TimeSpan, Action)>();
        private long _ticks;

        public override long TimestampFrequency => TimeSpan.TicksPerSecond;

        public override long GetTimestamp() => Interlocked.Read(ref _ticks);

        public void SetTime(int seconds)
        {
            var elapsed = TimeSpan.FromSeconds(seconds);
            Interlocked.Exchange(ref _ticks, elapsed.Ticks);
        }

        public override ITimer CreateTimer(
            TimerCallback callback,
            object? state,
            TimeSpan dueTime,
            TimeSpan period)
        {
            var due = GetTimestamp() + dueTime.Ticks;
            var tick = (dueTime, (Action)Fire);
            _timers.Writer.TryWrite(tick);
            return new Timer(callback, state, Timeout.InfiniteTimeSpan, Timeout.InfiniteTimeSpan);

            void Fire()
            {
                Interlocked.Exchange(ref _ticks, due);
                callback(state);
            }
        }

        public async Task<Action> ExpectAsync(int seconds)
        {
            var token = TestContext.Current.CancellationToken;
            var timer = _timers.Reader.ReadAsync(token).AsTask();
            var tick = await timer.WaitAsync(Guard, token).ConfigureAwait(false);
            var expected = TimeSpan.FromSeconds(seconds);
            Assert.Equal(expected, tick.Delay);
            return tick.Fire;
        }
    }
}
#pragma warning restore xUnit1030
