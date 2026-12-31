using AmneziaGeo.Decl;
using AmneziaGeo.Geo;
using AmneziaGeo.Linux.App;
using Xunit;

namespace AmneziaGeo.Tests;

#pragma warning disable xUnit1030
public sealed partial class ServerOffersTests
{
    [Theory]
    [InlineData(true)]
    [InlineData(false)]
    public async Task LinuxStartGuardWaitsForInstallationBeforeAcceptingFirstDial(bool installed)
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.SaveConfigAsync("office", Text, ct).ConfigureAwait(false);
        var offers = new ServerOffers(_store);
        var entered = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var result = new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
        var ready = LinuxStartGuard.EnsureAsync(_store, offers, "office", InstallAsync, ct);
        var timeout = TimeSpan.FromSeconds(5);
        await entered.Task.WaitAsync(timeout, ct).ConfigureAwait(false);
        Assert.False(ready.IsCompleted);
        result.SetResult(installed);
        var accepted = await ready.WaitAsync(timeout, ct).ConfigureAwait(false);
        Assert.Equal(installed, accepted);

        Task<bool> InstallAsync()
        {
            entered.SetResult();
            return result.Task;
        }
    }

    [Theory]
    [InlineData(false, false)]
    [InlineData(false, true)]
    [InlineData(true, false)]
    [InlineData(true, true)]
    public async Task LinuxStartGuardCombinesLocalHoldAndMandatoryRoutes(bool hold, bool managed)
    {
        var ct = TestContext.Current.CancellationToken;
        var text = managed ? ManagedText : Text;
        await _store.SaveConfigAsync("office", text, ct).ConfigureAwait(false);
        var transport = new ConfigTransport("office", false, HoldTraffic: hold);
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var offers = new ServerOffers(_store);
        var accepted = await LinuxStartGuard.EnsureAsync(_store, offers, "office", Deny, ct).ConfigureAwait(false);
        var expected = !hold && !managed;
        Assert.Equal(expected, accepted);
    }

    [Fact]
    public async Task LinuxStartGuardHonorsEnforcedServerHoldEvenWhenDisabledLocally()
    {
        var ct = TestContext.Current.CancellationToken;
        await _store.SaveConfigAsync("office", Text, ct).ConfigureAwait(false);
        var transport = new ConfigTransport("office", false, HoldTraffic: false) { Choices = ProfileChoice.Hold };
        await _store.SetConfigTransportAsync(transport, ct).ConfigureAwait(false);
        var policy = PolicySamples.Sample();
        var reply = PolicySamples.Reply(policy);
        var offers = new ServerOffers(_store, ask: (_, _) => Task.FromResult(reply));
        await offers.AskAsync("office", Text, ct).ConfigureAwait(false);
        var accepted = await LinuxStartGuard.EnsureAsync(_store, offers, "office", Deny, ct).ConfigureAwait(false);
        Assert.False(accepted);
    }

    [Fact]
    public async Task LinuxStartGuardProtectsPendingImportBeforeTheProfileIsStored()
    {
        var ct = TestContext.Current.CancellationToken;
        var offers = new ServerOffers(_store);
        using var importing = new RouteApplication(_store, "office");
        var accepted = await LinuxStartGuard.EnsureAsync(_store, offers, "office", Deny, ct).ConfigureAwait(false);
        Assert.False(accepted);
    }

    private static Task<bool> Deny() => Task.FromResult(false);
}
#pragma warning restore xUnit1030
