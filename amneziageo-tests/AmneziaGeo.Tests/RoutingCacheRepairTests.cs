using AmneziaGeo.Dal;
using AmneziaGeo.Decl;
using AmneziaGeo.Ipc;
using AmneziaGeo.Localization;
using AmneziaGeo.Ui.Services;
using AmneziaGeo.Ui.ViewModels;
using AmneziaGeo.Windows.App;
using Xunit;

namespace AmneziaGeo.Tests;

public sealed class RoutingCacheRepairTests : IAsyncLifetime
{
    private const string Profile = "vpn";
    private const string Domain = "refresh.example";
    private const string Stale = "198.19.16.1";
    private const string Fresh = "198.19.16.2";
    private readonly string _path = Path.Combine(Path.GetTempPath(), $"ageo-repair-{Guid.NewGuid():N}.db");
    private SqliteStateStore _store = null!;

    public async ValueTask InitializeAsync()
    {
        _store = new SqliteStateStore(_path);
        await _store.InitializeAsync().ConfigureAwait(false);
    }

    public ValueTask DisposeAsync()
    {
        _store.ClearPool();
        foreach (var path in new[] { _path, _path + "-wal", _path + "-shm" })
        {
            File.Delete(path);
        }

        return ValueTask.CompletedTask;
    }

    [Theory]
    [InlineData(false)]
    [InlineData(true)]
    public async Task RepairKeepsConfigurationAndStartsWithFreshRouting(bool savedSession)
    {
        await _store.SaveConfigAsync(Profile, "test-config").ConfigureAwait(false);
        var list = await _store.SaveRoutingListAsync(new RoutingList(0, "test", [], [], [], [], [], [], [], [], [])).ConfigureAwait(false);
        await ConfigRouting.SelectListAsync(_store, Profile, list).ConfigureAwait(false);
        if (savedSession)
        {
            await RememberAsync(_store, Profile, Stale).ConfigureAwait(false);
        }

        await RoutingCacheRepair.RequestAsync(_store).ConfigureAwait(false);
        var nextSession = new SqliteStateStore(_path);
        await nextSession.InitializeAsync().ConfigureAwait(false);
        await RoutingCacheRepair.ApplyAsync(nextSession, Profile).ConfigureAwait(false);

        Assert.Null(await nextSession.GetDomainResolutionAsync(Profile, Domain).ConfigureAwait(false));
        Assert.Empty(await nextSession.ListRememberedRoutesAsync(Profile).ConfigureAwait(false));
        Assert.Equal("test-config", await nextSession.GetConfigTextAsync(Profile).ConfigureAwait(false));
        Assert.Equal(list, await ConfigRouting.SelectedListAsync(nextSession, Profile).ConfigureAwait(false));

        await RememberAsync(nextSession, Profile, Fresh).ConfigureAwait(false);
        await RoutingCacheRepair.ApplyAsync(nextSession, Profile).ConfigureAwait(false);
        Assert.Equal([Fresh], (await nextSession.GetDomainResolutionAsync(Profile, Domain).ConfigureAwait(false))!.Ips);
        Assert.Equal(Fresh, Assert.Single(await nextSession.ListRememberedRoutesAsync(Profile).ConfigureAwait(false)).Address);
    }

    [Fact]
    public async Task RepairDoesNotClearAnotherUsersCache()
    {
        var otherPath = _path + ".other";
        var other = new SqliteStateStore(otherPath);
        try
        {
            await other.InitializeAsync().ConfigureAwait(false);
            await other.SaveConfigAsync(Profile, "other-config").ConfigureAwait(false);
            await RememberAsync(other, Profile, Stale).ConfigureAwait(false);
            await _store.SaveConfigAsync(Profile, "test-config").ConfigureAwait(false);

            await RoutingCacheRepair.RequestAsync(_store).ConfigureAwait(false);
            await RoutingCacheRepair.ApplyAsync(other, Profile).ConfigureAwait(false);

            Assert.Equal([Stale], (await other.GetDomainResolutionAsync(Profile, Domain).ConfigureAwait(false))!.Ips);
            Assert.Equal(Stale, Assert.Single(await other.ListRememberedRoutesAsync(Profile).ConfigureAwait(false)).Address);
        }
        finally
        {
            other.ClearPool();
            foreach (var path in new[] { otherPath, otherPath + "-wal", otherPath + "-shm" })
            {
                File.Delete(path);
            }
        }
    }

    [Fact]
    public async Task GeneralSettingsRequestsCacheRepairFromTheAgent()
    {
        using var agent = new RepairAgent();
        var general = new MainWindowViewModel(agent, new UiPreferences { AcceptedTerms = LegalTexts.Version }).General;

        await general.RepairNetworkCommand.ExecuteAsync(null).ConfigureAwait(false);

        Assert.Empty(Assert.Single(agent.Commands, command => command.Op == IpcContract.OpRepairNetwork).Args);
        Assert.Equal(Loc.Instance.Get("General_RoutingRepairRequested"), general.NetworkRepairStatus);
    }

    private sealed class RepairAgent : IAgentConnection
    {
        public List<IpcCommand> Commands { get; } = [];

        public event Action? Connected { add { } remove { } }
        public event Action? Disconnected { add { } remove { } }
        public event Action<StatusSnapshot>? SnapshotReceived { add { } remove { } }

        public void Start() { }
        public void Dispose() { }

        public Task<IpcAck> SendCommandAsync(IpcCommand command) => SendCommandRawAsync(command);

        public Task<IpcAck> SendCommandRawAsync(IpcCommand command)
        {
            Commands.Add(command);
            return Task.FromResult(new IpcAck(true, IpcMessage.Key("General_RoutingRepairRequested")));
        }
    }

    private static async Task RememberAsync(IStateStore store, string profile, string address)
    {
        await store.SaveDomainResolutionAsync(profile, new DomainResolution(Domain, [address]), 0).ConfigureAwait(false);
        await store.SaveRememberedRoutesAsync(profile, [new RememberedRoute(address, "Proxy", true, false, DateTimeOffset.UtcNow)]).ConfigureAwait(false);
    }
}
