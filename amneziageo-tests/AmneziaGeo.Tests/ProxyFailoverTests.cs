using AmneziaGeo.Ipc;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class ProxyFailoverTests
{
    [Fact]
    public async Task AFrontWithoutAHandshakeDoesNotStopRotation()
    {
        var failed = new List<string>();
        var tried = new List<string>();
        var outcome = await ProxyFailover.RunAsync(["front-only", "working", "unused"], (string candidate, CancellationToken _) =>
        {
            tried.Add(candidate);
            return Task.FromResult(candidate == "working" ? DialOutcome.Raised : DialOutcome.Failed(ConnectFailureReason.NoHandshake));
        }, (candidate, _) => failed.Add(candidate), CancellationToken.None);

        Assert.True(outcome.Up);
        Assert.Equal(["front-only", "working"], tried);
        Assert.Equal(["front-only"], failed);
    }

    [Fact]
    public async Task UserCancellationStopsBeforeTheNextCandidate()
    {
        using var stop = new CancellationTokenSource();
        var tried = new List<string>();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ProxyFailover.RunAsync(["a", "b"],
            (string candidate, CancellationToken _) =>
            {
                tried.Add(candidate);
                stop.Cancel();
                return Task.FromResult(DialOutcome.Failed(ConnectFailureReason.NoHandshake));
            }, (_, _) => { }, stop.Token));

        Assert.Equal(["a"], tried);
    }
}
