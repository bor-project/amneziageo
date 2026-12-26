using AmneziaGeo.Decl;
using AmneziaGeo.Windows.App;

using Xunit;

namespace AmneziaGeo.Tests;

public sealed class UpdateCheckScheduleTests
{
    private static readonly UpdateRoute _origin = new("origin", "https://releases.test/update.json", "", false, true, "");
    private static readonly UpdateRoute _server = new("server", "https://updates.test/", "", true, false, "");
    private static readonly UpdateCheckTarget _target = new(UpdateChannels.Stable, _origin, [_origin, _server], 0);

    [Fact]
    public void ACheckFromTheWindowMovesTheBackgroundDeadline()
    {
        var time = new Clock();
        var schedule = new UpdateCheckSchedule(time);
        var remaining = schedule.Remaining(_target, UpdateCheckSchedule.WindowMaxAge);
        Assert.Equal(TimeSpan.Zero, remaining);

        schedule.Complete(_target, true);
        var halfHour = TimeSpan.FromMinutes(30);
        var nextBackgroundCheck = TimeSpan.FromHours(5.5);
        time.Elapsed = halfHour;
        var untilWindowCheck = schedule.Remaining(_target, UpdateCheckSchedule.WindowMaxAge);
        var untilBackgroundCheck = schedule.Remaining(_target, UpdateCheckSchedule.Interval);
        Assert.Equal(halfHour, untilWindowCheck);
        Assert.Equal(nextBackgroundCheck, untilBackgroundCheck);

        time.Elapsed = TimeSpan.FromHours(1);
        untilWindowCheck = schedule.Remaining(_target, UpdateCheckSchedule.WindowMaxAge);
        Assert.Equal(TimeSpan.Zero, untilWindowCheck);
        time.Elapsed = TimeSpan.FromHours(6);
        untilBackgroundCheck = schedule.Remaining(_target, UpdateCheckSchedule.Interval);
        Assert.Equal(TimeSpan.Zero, untilBackgroundCheck);
    }

    [Fact]
    public void ChangingTheChannelOrSourcesMakesTheCheckDue()
    {
        var time = new Clock();
        var schedule = new UpdateCheckSchedule(time);
        schedule.Complete(_target, true);

        var otherChannel = _target with { Channel = UpdateChannels.Beta };
        var otherSelection = _target with { Selection = _server };
        var otherRoutes = _target with { Routes = [_origin] };
        var newRevision = _target with { Revision = 1 };
        foreach (var target in new[] { otherChannel, otherSelection, otherRoutes, newRevision })
        {
            var remaining = schedule.Remaining(target, UpdateCheckSchedule.Interval);
            Assert.Equal(TimeSpan.Zero, remaining);
        }
    }

    [Fact]
    public void AnUnavailableSourceKeepsTheBackgroundCadenceAndCanBeRetriedOnOpen()
    {
        var time = new Clock();
        var schedule = new UpdateCheckSchedule(time);
        schedule.Complete(_target, false);

        var untilWindowCheck = schedule.Remaining(_target, UpdateCheckSchedule.WindowMaxAge);
        Assert.Equal(UpdateCheckSchedule.RetryDelay, untilWindowCheck);
        time.Elapsed = UpdateCheckSchedule.RetryDelay;
        untilWindowCheck = schedule.Remaining(_target, UpdateCheckSchedule.WindowMaxAge);
        Assert.Equal(TimeSpan.Zero, untilWindowCheck);

        var nextBackgroundCheck = TimeSpan.FromMinutes(355);
        var untilBackgroundCheck = schedule.Remaining(_target, UpdateCheckSchedule.Interval);
        Assert.Equal(nextBackgroundCheck, untilBackgroundCheck);
    }

    private sealed class Clock : TimeProvider
    {
        public TimeSpan Elapsed { get; set; }
        public override long TimestampFrequency => TimeSpan.TicksPerSecond;
        public override long GetTimestamp() => Elapsed.Ticks;
    }
}
