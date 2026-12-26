using System.Threading.Channels;
using AmneziaGeo.Geo;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030

public sealed class LinkedChangeMonitorTests
{
    [Fact]
    public async Task SourceChangeWakesIdleAndInterruptsAnActiveRequest()
    {
        var ct = TestContext.Current.CancellationToken;
        using var stop = CancellationTokenSource.CreateLinkedTokenSource(ct);
        using var limit = CancellationTokenSource.CreateLinkedTokenSource(ct);
        limit.CancelAfter(TimeSpan.FromSeconds(5));
        var monitor = new LinkedChangeMonitor();
        var entered = Channel.CreateUnbounded<int>();
        var cancelled = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var count = 0;
        var errors = new List<Exception>();
        var run = monitor.RunScheduledAsync(WatchAsync, errors.Add, stop.Token);
        try
        {
            var idle = await entered.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
            Assert.Equal(1, idle);
            monitor.SignalChange();

            var watching = await entered.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
            Assert.Equal(2, watching);
            monitor.SignalChange();

            await cancelled.Task.WaitAsync(limit.Token).ConfigureAwait(false);
            var refreshed = await entered.Reader.ReadAsync(limit.Token).ConfigureAwait(false);
            Assert.Equal(3, refreshed);
        }
        finally
        {
            await stop.CancelAsync().ConfigureAwait(false);
            await run.ConfigureAwait(false);
        }

        Assert.Empty(errors);

        async Task<DateTimeOffset?> WatchAsync(CancellationToken changed, CancellationToken stopping)
        {
            var round = ++count;
            entered.Writer.TryWrite(round);
            if (round == 2)
            {
                using var pending = CancellationTokenSource.CreateLinkedTokenSource(changed, stopping);
                try
                {
                    await Task.Delay(Timeout.InfiniteTimeSpan, pending.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException) when (changed.IsCancellationRequested)
                {
                    cancelled.TrySetResult();
                }
            }

            return null;
        }
    }
}
