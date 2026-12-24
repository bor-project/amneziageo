using AmneziaGeo.Dal;
using AmneziaGeo.Ipc;
using Microsoft.Extensions.Logging.Abstractions;
using AmneziaGeo.Windows.App;
using AmneziaGeo.Windows.App.Fleet;
using Xunit;

namespace AmneziaGeo.Tests;

/// <summary>
/// Turning several servers at once on or off changes the machine over when asked, and brings up only what stood.
/// </summary>
public sealed class ModeSwitchTests
{
    [Fact]
    public void TheSingleTunnelComesBackWhenTheSetStoodOnIt()
    {
        Assert.True(ModeSwitchService.SoleComesBack(wanted: false, soleWasUp: true, setStands: true));
    }

    [Fact]
    public void ASetTakenDownLeavesTheMachineDownWhenTheModeGoesOff()
    {
        Assert.False(ModeSwitchService.SoleComesBack(wanted: false, soleWasUp: true, setStands: false));
    }

    [Fact]
    public void TheSingleTunnelStaysDownWhenItWasNotUpOrTheModeGoesOn()
    {
        Assert.False(ModeSwitchService.SoleComesBack(wanted: false, soleWasUp: false, setStands: true));
        Assert.False(ModeSwitchService.SoleComesBack(wanted: true, soleWasUp: true, setStands: true));
    }

    [Fact]
    public async Task AWakeEndsTheWaitBetweenReadsOfTheFlag()
    {
        var mode = new AgentMode();
        var started = Environment.TickCount64;

        var nap = mode.NapAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
        mode.Wake();
        await nap;

        Assert.True(Environment.TickCount64 - started < 5_000);
    }

    [Fact]
    public async Task TheMachineSettlesOnTheModeItWasTurnedTo()
    {
        var mode = new AgentMode();
        mode.Stood();
        var turn = Task.Run(async () =>
        {
            await mode.NapAsync(TimeSpan.FromSeconds(10), CancellationToken.None);
            mode.Leaving(mode.Revision);
            mode.MultiServer = true;
            mode.Stood();
        });

        var revision = mode.Request();
        var settled = await mode.WaitForModeAsync(true, revision, TimeSpan.FromSeconds(5), CancellationToken.None);

        Assert.True(settled);
        await turn;
    }

    [Fact]
    public async Task ASupervisorThatHasNotStoodYetIsNotSettled()
    {
        var mode = new AgentMode
        {
            MultiServer = true,
        };
        var revision = mode.Request();
        mode.Leaving(revision);
        var budget = TimeSpan.FromMilliseconds(300);
        var confirmed = await mode.WaitForModeAsync(true, revision, budget, CancellationToken.None).ConfigureAwait(false);
        Assert.False(confirmed);
    }

    [Fact]
    public void TheSingleTunnelDialsOnAStartOnlyWhenTheFlagDidNotMove()
    {
        Assert.True(AgentBackgroundService.DialsOnStart(surviveReboot: true, switched: false));
        Assert.False(AgentBackgroundService.DialsOnStart(surviveReboot: true, switched: true));
        Assert.False(AgentBackgroundService.DialsOnStart(surviveReboot: false, switched: false));
    }

    [Fact]
    public async Task AMachineThatDoesNotChangeOverInTimeIsNotSettled()
    {
        var mode = new AgentMode();
        mode.Stood();

        var revision = mode.Request();
        var budget = TimeSpan.FromMilliseconds(300);
        var settled = await mode.WaitForModeAsync(true, revision, budget, CancellationToken.None).ConfigureAwait(false);

        Assert.False(settled);
        mode.ConfirmCurrent(revision);
        var unchanged = await mode.WaitForModeAsync(false, revision, budget, CancellationToken.None).ConfigureAwait(false);
        Assert.True(unchanged);
    }

    [Fact]
    public Task CliSignalsOnlyCommittedChangesAndMissedWritesAreReconciled() => CliSignalsOnlyCommittedChangesAndMissedWritesAreReconciledAsync();

    private static async Task CliSignalsOnlyCommittedChangesAndMissedWritesAreReconciledAsync()
    {
        if (!OperatingSystem.IsWindows())
        {
            return;
        }

        var directory = Directory.CreateTempSubdirectory();
        var path = Path.Combine(directory.FullName, "machine.db");
        var db = new SqliteStateStore(path);
        var settings = new SettingsStore(db);
        var mode = new AgentMode();
        var name = Guid.NewGuid().ToString();
        var key = SettingKeys.MultiServer;
        try
        {
            await db.InitializeAsync().ConfigureAwait(false);
            using var listener = mode.Listen(NullLogger.Instance, name);
            Assert.NotNull(listener);
            var rejected = await Windows.App.Cli.SetOptionAsync(settings, key, "invalid", name).ConfigureAwait(false);
            Assert.Equal(1, rejected);
            var brief = TimeSpan.FromMilliseconds(100);
            await mode.NapAsync(brief, CancellationToken.None).ConfigureAwait(false);
            Assert.Equal(0, mode.Revision);

            var saved = await Windows.App.Cli.SetOptionAsync(settings, key, "true", name).ConfigureAwait(false);
            Assert.Equal(0, saved);
            var budget = TimeSpan.FromSeconds(5);
            await mode.NapAsync(budget, CancellationToken.None).ConfigureAwait(false);
            Assert.Equal(1, mode.Revision);
            var enabled = await settings.MultiServerAsync(default).ConfigureAwait(false);
            Assert.True(enabled);

            await db.SetSettingAsync(key, "false").ConfigureAwait(false);
            await mode.NapAsync(brief, CancellationToken.None).ConfigureAwait(false);
            var recovered = await settings.MultiServerAsync(default).ConfigureAwait(false);
            Assert.False(recovered);
            Assert.Equal(1, mode.Revision);
            var restarted = new SettingsStore(db);
            var snapshot = await restarted.LoadAsync().ConfigureAwait(false);
            Assert.False(snapshot.MultiServer);
        }
        finally
        {
            db.ClearPool();
            directory.Delete(true);
        }
    }

    [Fact]
    public Task ChangeDuringStartupSurvivesUntilTheNextRead() => ChangeDuringStartupSurvivesUntilTheNextReadAsync();

    private static async Task ChangeDuringStartupSurvivesUntilTheNextReadAsync()
    {
        var mode = new AgentMode();
        var old = mode.Request();
        mode.Leaving(old);
        var budget = TimeSpan.FromSeconds(5);
        var oldWait = mode.WaitForModeAsync(true, old, budget, CancellationToken.None);
        var current = mode.Request();
        var currentWait = mode.WaitForModeAsync(true, current, budget, CancellationToken.None);
        mode.MultiServer = true;
        mode.Stood();
        Assert.False(currentWait.IsCompleted);
        var superseded = await oldWait.ConfigureAwait(false);
        Assert.False(superseded);

        var nap = mode.NapAsync(budget, CancellationToken.None);
        Assert.True(nap.IsCompletedSuccessfully);
        await nap.ConfigureAwait(false);
        Assert.Equal(2, mode.Revision);
        mode.ConfirmCurrent(current);
        var settled = await currentWait.ConfigureAwait(false);
        Assert.True(settled);
    }
}
