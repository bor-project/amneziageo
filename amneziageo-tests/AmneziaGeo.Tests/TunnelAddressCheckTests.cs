using System.Net;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Which addresses of the tunnel adapter are added again without the duplicate address check or for the route
/// Windows gives them, and when the adapter counts as ready.
/// </summary>
public sealed class TunnelAddressCheckTests
{
    private const int Tentative = 1;
    private const int Preferred = 4;

    private static readonly IPAddress _v4 = IPAddress.Parse("10.8.1.5");
    private static readonly IPAddress _v6 = IPAddress.Parse("fdcc:ad94::cafe:10");

#pragma warning disable xUnit1030
    [Theory]
    [InlineData(true, false)]
    [InlineData(false, false)]
    [InlineData(true, true)]
    public async Task RepairsOnlyAfterTheCurrentEngineAnswers(bool available, bool stopped)
    {
        const string name = "test-awg";
        var ct = TestContext.Current.CancellationToken;
        using var session = CancellationTokenSource.CreateLinkedTokenSource(ct);
        var pending = new TaskCompletionSource<UapiClient.PeerStatus?>(TaskCreationOptions.RunContinuationsAsynchronously);
        var calls = 0;
        var owner = 0u;
        var device = string.Empty;
        var job = TunnelAddressCheck.AfterSetupAsync(name, ReadAsync, RepairAsync, NullLogger.Instance, session.Token);
        var pid = (uint)Environment.ProcessId;
        Assert.Equal(pid, owner);
        Assert.Equal(name, device);
        Assert.Equal(0, calls);
        if (stopped)
        {
            await session.CancelAsync().ConfigureAwait(false);
        }

        var ready = available ? new UapiClient.PeerStatus(0, 0, 0) : default(UapiClient.PeerStatus?);
        pending.SetResult(ready);
        await job.WaitAsync(ct).ConfigureAwait(false);
        var expected = available && !stopped ? 1 : 0;
        Assert.Equal(expected, calls);

        Task<UapiClient.PeerStatus?> ReadAsync(
            string tunnel,
            uint process,
            TimeSpan timeout,
            CancellationToken token)
        {
            device = tunnel;
            owner = process;
            return pending.Task;
        }

        Task RepairAsync()
        {
            calls++;
            return Task.CompletedTask;
        }
    }

#pragma warning restore xUnit1030

    [Fact]
    public void TheConfiguredAddresses_AreReadWithoutTheirPrefix()
    {
        var expected = TunnelAddressCheck.Expected(["10.8.1.5/32", "fdcc:ad94::cafe:10/128", "garbage", "10.8.1.6"]);

        Assert.Equal(new[] { _v4, _v6, IPAddress.Parse("10.8.1.6") }, expected);
    }

    [Fact]
    public void OnlyConfiguredAddressesStillInTheCheck_AreAddedAgain()
    {
        var present = new List<(IPAddress Address, int DadState)>
        {
            (_v4, Tentative),
            (_v6, Preferred),
            (IPAddress.Parse("fe80::1"), Tentative),
        };

        Assert.Equal(new[] { _v4 }, TunnelAddressCheck.Tentative(present, [_v4, _v6]));
    }

    [Fact]
    public void TheAdapter_IsReadyOnceEveryAddressIsThereAndChecked()
    {
        IReadOnlyList<IPAddress> expected = [_v4, _v6];

        Assert.False(TunnelAddressCheck.Settled([(_v4, Preferred)], expected));
        Assert.False(TunnelAddressCheck.Settled([(_v4, Preferred), (_v6, Tentative)], expected));
        Assert.True(TunnelAddressCheck.Settled([(_v4, Preferred), (_v6, Preferred)], expected));
    }

    [Fact]
    public void OnlyCheckedConfiguredAddressesWithoutTheirOwnRoute_AreAddedAgainForIt()
    {
        var present = new List<(IPAddress Address, int DadState)>
        {
            (_v4, Preferred),
            (_v6, Preferred),
            (IPAddress.Parse("fe80::1"), Preferred),
        };

        Assert.Equal(new[] { _v4 }, TunnelAddressCheck.Unrouted(present, [_v4, _v6], address => address.Equals(_v6)));
        Assert.Equal(new[] { _v4, _v6 }, TunnelAddressCheck.Unrouted(present, [_v4, _v6], _ => false));
        Assert.Empty(TunnelAddressCheck.Unrouted([(_v4, Tentative)], [_v4], _ => false));
        Assert.Empty(TunnelAddressCheck.Unrouted(present, [_v4, _v6], _ => true));
    }
}
