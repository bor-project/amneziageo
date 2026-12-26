using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class AgentIdleTests
{
    [Fact]
    public Task IdleChecksUseMachineFlagsWithoutOpeningTheUserDatabase() => CheckFlagsAsync();

    private static async Task CheckFlagsAsync()
    {
        var directory = Directory.CreateTempSubdirectory("agent-idle-");
        var machinePath = Path.Combine(directory.FullName, "machine.db");
        var userPath = Path.Combine(directory.FullName, "user.db");
        var machine = new SqliteStateStore(machinePath);
        var user = new SqliteStateStore(userPath);
        var scope = new ScopedStateStore(machine, user);
        var polling = new SettingsStore(scope);
        var full = new SettingsStore(machine);
        try
        {
            await machine.InitializeAsync().ConfigureAwait(false);
            await CompareAsync(polling, full).ConfigureAwait(false);
            foreach (var (flag, share) in new[] { ("yes", "wifi"), ("off", "lan"), (" 1 ", "BOTH"), ("invalid", "unknown") })
            {
                await machine.SetSettingAsync(SettingKeys.MultiServer, flag).ConfigureAwait(false);
                await machine.SetSettingAsync(SettingKeys.ProxyEnabled, flag).ConfigureAwait(false);
                await machine.SetSettingAsync(SettingKeys.ShareMode, share).ConfigureAwait(false);
                await machine.SetSettingAsync(SettingKeys.SubscriptionAutoRefresh, flag).ConfigureAwait(false);
                await CompareAsync(polling, full).ConfigureAwait(false);
            }

            var opened = File.Exists(userPath);
            Assert.False(opened);
        }
        finally
        {
            user.ClearPool();
            machine.ClearPool();
            directory.Delete(true);
        }
    }

    private static async Task CompareAsync(SettingsStore polling, SettingsStore full)
    {
        var ct = CancellationToken.None;
        var expected = await full.LoadAsync(ct).ConfigureAwait(false);
        var multi = await polling.MultiServerAsync(ct).ConfigureAwait(false);
        var proxy = await polling.ProxyEnabledAsync(ct).ConfigureAwait(false);
        var wifi = await polling.HotspotEnabledAsync(ct).ConfigureAwait(false);
        var refresh = await polling.SubscriptionAutoRefreshAsync(ct).ConfigureAwait(false);
        var hotspot = expected.Hotspot();
        Assert.Equal(expected.MultiServer, multi);
        Assert.Equal(expected.ProxyEnabled, proxy);
        Assert.Equal(hotspot.Enabled, wifi);
        Assert.Equal(expected.SubscriptionAutoRefresh, refresh);
    }

    [Fact]
    public Task IdleWorkersStayAsleepUntilAConnectionIsRequested() => CheckWakeAsync();

    private static async Task CheckWakeAsync()
    {
        var control = new AgentControl();
        var budget = TimeSpan.FromSeconds(5);
        using var limit = new CancellationTokenSource(budget);
        for (var attempt = 0; attempt < 3; attempt++)
        {
            var first = control.WaitUntilRunningAsync(limit.Token);
            var second = control.WaitUntilRunningAsync(limit.Token);
            control.Invalidate();
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            control.SetRunning(true);
            await Task.WhenAll(first, second).ConfigureAwait(false);
            control.SetRunning(false);
        }

        var idle = control.WaitUntilRunningAsync(limit.Token);
        await limit.CancelAsync().ConfigureAwait(false);
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => idle).ConfigureAwait(false);
    }
}
