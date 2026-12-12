using AmneziaGeo.Geo;
using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class LinkedVpnDialTests
{
    private static readonly LinkedVpnNode[] Nodes =
    [
        new("a", "a.example", 443, true),
        new("b", "b.example", 443, false),
        new("c", "c.example", 443, false),
    ];

    [Theory]
    [InlineData(null, "abc")]
    [InlineData("a", "bc")]
    [InlineData("b", "ac")]
    public async Task WaitsForCleanupBeforeNextServer(string? failed, string expected)
    {
        var order = new List<string>();
        var active = 0;
        var result = await LinkedVpnDial.RunAsync(Nodes, async (node, token) =>
        {
            Assert.Equal(1, Interlocked.Increment(ref active));
            order.Add(node.Id);
            await Task.Delay(1, token).ConfigureAwait(false);
            if (node.Id == "c")
            {
                return DialOutcome.Raised;
            }

            Interlocked.Decrement(ref active);
            return DialOutcome.Failed(ConnectFailureReason.NoHandshake);
        }, TestContext.Current.CancellationToken, failed).ConfigureAwait(false);
        Assert.True(result.Up);
        Assert.Equal(expected, string.Concat(order));
        Assert.Equal(1, active);
    }

    [Fact]
    public async Task DistinguishesAllOfflineFromLocalPermissionFailure()
    {
        var ct = TestContext.Current.CancellationToken;
        var attempts = 0;
        var reason = ConnectFailureReason.Timeout;
        Task<DialOutcome> Dial(LinkedVpnNode node, CancellationToken token)
        {
            attempts++;
            return Task.FromResult(DialOutcome.Failed(reason));
        }

        var all = await LinkedVpnDial.RunAsync([.. Nodes, Nodes[0]], Dial, ct).ConfigureAwait(false);
        Assert.Equal(ConnectFailureReason.NoVpnNode, all.Reason);
        Assert.Equal(3, attempts);
        reason = ConnectFailureReason.PermissionDenied;
        var denied = await LinkedVpnDial.RunAsync(Nodes, Dial, ct).ConfigureAwait(false);
        Assert.Equal(reason, denied.Reason);
        Assert.Equal(4, attempts);
    }

    [Fact]
    public async Task CancellationPreventsTheNextAttempt()
    {
        using var cancel = new CancellationTokenSource();
        var count = 0;
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => LinkedVpnDial.RunAsync(Nodes, (node, token) =>
        {
            count++;
            cancel.Cancel();
            return Task.FromResult(DialOutcome.Failed(ConnectFailureReason.Timeout));
        }, cancel.Token)).ConfigureAwait(false);
        Assert.Equal(1, count);
    }
}
