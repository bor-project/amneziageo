using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;
using AmneziaGeo.Windows.App;
using Microsoft.Extensions.Logging.Abstractions;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class LocalProxySettingsTests
{
    [Fact]
    public Task LegacyCliNotifiesAfterSavingProxySettings()
    {
        return LegacyCliNotifiesAfterSavingProxySettingsAsync();
    }

    private static async Task LegacyCliNotifiesAfterSavingProxySettingsAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "machine.db");
        var db = new SqliteStateStore(path);
        var settings = new SettingsStore(db);
        var saved = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        var signalName = Guid.NewGuid().ToString();
        try
        {
            await db.InitializeAsync().ConfigureAwait(false);
            using var listener = SettingChangeSignal.Listen(signalName, () => saved.TrySetResult(), NullLogger.Instance);
            Assert.NotNull(listener);

            var rejected = await Windows.App.Cli.SetOptionAsync(settings, SettingKeys.ProxyEnabled, "invalid", signalName).ConfigureAwait(false);
            Assert.Equal(1, rejected);
            var gracePeriod = TimeSpan.FromMilliseconds(100);
            var grace = Task.Delay(gracePeriod);
            var first = await Task.WhenAny(saved.Task, grace).ConfigureAwait(false);
            Assert.Same(grace, first);

            var result = await Windows.App.Cli.SetOptionAsync(settings, SettingKeys.ProxyEnabled, "on", signalName).ConfigureAwait(false);
            Assert.Equal(0, result);
            var timeout = TimeSpan.FromSeconds(5);
            await saved.Task.WaitAsync(timeout).ConfigureAwait(false);
            var enabled = await settings.ProxyEnabledAsync(CancellationToken.None).ConfigureAwait(false);
            Assert.True(enabled);
        }
        finally
        {
            db.ClearPool();
            directory.Delete(recursive: true);
        }
    }
}
